-- AmbitDB To-Do List Application Schema (100% idempotent)
-- Works verbatim on Hosted AmbitDB Cloud AND self-hosted AmbitDB + stock PostgREST.
-- Zero app backend code: all row, column, verb, and action authorization
-- is enforced inside PostgreSQL by pg_ambit.

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_extension WHERE extname = 'pg_ambit') THEN
        CREATE EXTENSION pg_ambit;
    END IF;
END $$;

-- ============================================================================
-- 1. Resource Types & Root Workspace Resource
-- ============================================================================
INSERT INTO ambit.resource_types (id, allowed_parents) VALUES
    ('workspace', '{}'),
    ('todo_list', ARRAY['workspace']),
    ('todo_item', ARRAY['todo_list'])
ON CONFLICT (id) DO UPDATE
SET allowed_parents = EXCLUDED.allowed_parents;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM ambit.resources WHERE id = 'app:todos') THEN
        PERFORM ambit.create_resource('app:todos', NULL, 'workspace', 'To-Do Workspace');
    END IF;
END $$;

-- ============================================================================
-- 2. Permissions & Roles
-- ============================================================================
INSERT INTO ambit.permissions (id, resource_type) VALUES
    ('workspace.read', 'workspace'),
    ('list.create',    'todo_list'),
    ('list.read',      'todo_list'),
    ('list.update',    'todo_list'),
    ('list.delete',    'todo_list'),
    ('list.share',     'todo_list'),
    ('item.create',    'todo_item'),
    ('item.read',      'todo_item'),
    ('item.update',    'todo_item'),
    ('item.complete',  'todo_item'),
    ('item.delete',    'todo_item')
ON CONFLICT (id) DO UPDATE
SET resource_type = EXCLUDED.resource_type;

INSERT INTO ambit.roles (id, name) VALUES
    ('todo_user',   'To-Do User'),
    ('list_owner',  'List Owner'),
    ('list_editor', 'List Editor'),
    ('list_viewer', 'List Viewer')
ON CONFLICT (id) DO UPDATE
SET name = EXCLUDED.name;

INSERT INTO ambit.role_permissions (role_id, permission_id) VALUES
    -- todo_user (granted on app:todos) can see the workspace and create lists
    ('todo_user',   'workspace.read'),
    ('todo_user',   'list.create'),

    -- list_owner (auto-granted on newly created lists) has full list + item control
    ('list_owner',  'list.read'),
    ('list_owner',  'list.update'),
    ('list_owner',  'list.delete'),
    ('list_owner',  'list.share'),
    ('list_owner',  'item.create'),
    ('list_owner',  'item.read'),
    ('list_owner',  'item.update'),
    ('list_owner',  'item.complete'),
    ('list_owner',  'item.delete'),

    -- list_editor can read the list and manage its items, but NOT rename/delete/share the list
    ('list_editor', 'list.read'),
    ('list_editor', 'item.create'),
    ('list_editor', 'item.read'),
    ('list_editor', 'item.update'),
    ('list_editor', 'item.complete'),
    ('list_editor', 'item.delete'),

    -- list_viewer has read-only access to the list and its items
    ('list_viewer', 'list.read'),
    ('list_viewer', 'item.read')
ON CONFLICT (role_id, permission_id) DO NOTHING;

-- ============================================================================
-- 3. Application Tables
-- ============================================================================
CREATE TABLE IF NOT EXISTS public.workspaces (
    id          bigint PRIMARY KEY,
    resource_id text NOT NULL UNIQUE REFERENCES ambit.resources(id),
    name        text NOT NULL
);

INSERT INTO public.workspaces (id, resource_id, name)
VALUES (1, 'app:todos', 'To-Do Workspace')
ON CONFLICT (id) DO NOTHING;

CREATE TABLE IF NOT EXISTS public.todo_lists (
    id           bigserial PRIMARY KEY,
    workspace_id bigint NOT NULL DEFAULT 1 REFERENCES public.workspaces(id),
    resource_id  text NOT NULL UNIQUE REFERENCES ambit.resources(id),
    title        text NOT NULL CHECK (length(trim(title)) > 0),
    created_by   text NOT NULL DEFAULT ambit.current_principal(),
    created_at   timestamptz NOT NULL DEFAULT now(),
    UNIQUE (id, resource_id)
);

CREATE TABLE IF NOT EXISTS public.todo_items (
    id               bigserial PRIMARY KEY,
    resource_id      text NOT NULL UNIQUE REFERENCES ambit.resources(id),
    list_id          bigint NOT NULL,
    list_resource_id text NOT NULL,
    title            text NOT NULL CHECK (length(trim(title)) > 0),
    completed        boolean NOT NULL DEFAULT false,
    completed_by     text NULL,
    completed_at     timestamptz NULL,
    created_by       text NOT NULL DEFAULT ambit.current_principal(),
    created_at       timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT todo_items_list_fk
        FOREIGN KEY (list_id, list_resource_id)
        REFERENCES public.todo_lists(id, resource_id)
        ON DELETE CASCADE
);

ALTER TABLE public.todo_items
    ADD COLUMN IF NOT EXISTS created_by text NOT NULL DEFAULT ambit.current_principal();

CREATE INDEX IF NOT EXISTS todo_items_list_id_idx ON public.todo_items (list_id, id);

-- Enforce that non-admin callers cannot forge created_by on INSERT
CREATE OR REPLACE FUNCTION public.enforce_todo_lists_insert()
RETURNS trigger
LANGUAGE plpgsql
SECURITY INVOKER
SET search_path = pg_catalog, ambit, public
AS $$
DECLARE
    v_principal text := ambit.current_principal();
BEGIN
    IF v_principal <> '__admin__' THEN
        IF NEW.created_by IS NULL OR NEW.created_by = '' THEN
            NEW.created_by := v_principal;
        ELSIF NEW.created_by <> v_principal THEN
            RAISE EXCEPTION 'created_by must match authenticated principal (%)' , v_principal
                USING ERRCODE = '42501';
        END IF;
    END IF;
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS aa_todo_lists_enforce_created_by ON public.todo_lists;
CREATE TRIGGER aa_todo_lists_enforce_created_by
    BEFORE INSERT ON public.todo_lists
    FOR EACH ROW
    EXECUTE FUNCTION public.enforce_todo_lists_insert();

-- Enforce created_by on todo_items INSERT and resolve list_resource_id via RLS if omitted
CREATE OR REPLACE FUNCTION public.enforce_todo_items_insert()
RETURNS trigger
LANGUAGE plpgsql
SECURITY INVOKER
SET search_path = pg_catalog, ambit, public
AS $$
DECLARE
    v_principal text := ambit.current_principal();
BEGIN
    IF v_principal <> '__admin__' THEN
        IF NEW.created_by IS NULL OR NEW.created_by = '' THEN
            NEW.created_by := v_principal;
        ELSIF NEW.created_by <> v_principal THEN
            RAISE EXCEPTION 'created_by must match authenticated principal (%)' , v_principal
                USING ERRCODE = '42501';
        END IF;
    END IF;

    IF NEW.list_resource_id IS NULL AND NEW.list_id IS NOT NULL THEN
        SELECT l.resource_id
        INTO NEW.list_resource_id
        FROM public.todo_lists l
        WHERE l.id = NEW.list_id;
    END IF;

    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS aa_todo_items_before_insert ON public.todo_items;
CREATE TRIGGER aa_todo_items_before_insert
    BEFORE INSERT ON public.todo_items
    FOR EACH ROW
    EXECUTE FUNCTION public.enforce_todo_items_insert();

-- ============================================================================
-- 4. Table & Column Policies (Row + Verb + Column Enforcement)
-- ============================================================================
SELECT ambit.protect_table(
    p_table             => 'public.workspaces'::regclass,
    p_resource_type     => 'workspace',
    p_select_permission => 'workspace.read',
    p_resource_column   => 'resource_id'
);

SELECT ambit.protect_table(
    p_table                     => 'public.todo_lists'::regclass,
    p_resource_type             => 'todo_list',
    p_select_permission         => 'list.read',
    p_insert_permission         => 'list.create',
    p_delete_permission         => 'list.delete',
    p_update_default_permission => 'list.update',
    p_resource_column           => 'resource_id',
    p_owns_resource             => true,
    p_parent_column             => 'workspace_id',
    p_parent_table              => 'public.workspaces'::regclass,
    p_creator_role              => 'list_owner'
);

SELECT ambit.set_column_policy('public.todo_lists'::regclass, 'id',           'immutable');
SELECT ambit.set_column_policy('public.todo_lists'::regclass, 'workspace_id', 'immutable');
SELECT ambit.set_column_policy('public.todo_lists'::regclass, 'created_by',   'immutable');
SELECT ambit.set_column_policy('public.todo_lists'::regclass, 'created_at',   'immutable');

SELECT ambit.protect_table(
    p_table                     => 'public.todo_items'::regclass,
    p_resource_type             => 'todo_item',
    p_select_permission         => 'item.read',
    p_insert_permission         => 'item.create',
    p_delete_permission         => 'item.delete',
    p_update_default_permission => 'item.update',
    p_resource_column           => 'resource_id',
    p_owns_resource             => true,
    p_parent_column             => 'list_id',
    p_parent_table              => 'public.todo_lists'::regclass
);

SELECT ambit.set_column_policy('public.todo_items'::regclass, 'id',               'immutable');
SELECT ambit.set_column_policy('public.todo_items'::regclass, 'list_id',          'immutable');
SELECT ambit.set_column_policy('public.todo_items'::regclass, 'list_resource_id', 'immutable');
SELECT ambit.set_column_policy('public.todo_items'::regclass, 'created_by',       'immutable');
SELECT ambit.set_column_policy('public.todo_items'::regclass, 'created_at',       'immutable');

SELECT ambit.set_column_policy(
    p_table       => 'public.todo_items'::regclass,
    p_column_name => 'completed',
    p_mode        => 'action_only',
    p_action_keys => ARRAY['item.complete', 'item.reopen']
);
SELECT ambit.set_column_policy(
    p_table       => 'public.todo_items'::regclass,
    p_column_name => 'completed_by',
    p_mode        => 'action_only',
    p_action_keys => ARRAY['item.complete', 'item.reopen']
);
SELECT ambit.set_column_policy(
    p_table       => 'public.todo_items'::regclass,
    p_column_name => 'completed_at',
    p_mode        => 'action_only',
    p_action_keys => ARRAY['item.complete', 'item.reopen']
);

-- ============================================================================
-- 5. Authorized Actions (ambit.run)
-- ============================================================================
SELECT ambit.register_action(
    p_action_key          => 'item.complete',
    p_required_permission => 'item.complete',
    p_handler_sql         => $$
        UPDATE public.todo_items
        SET completed    = true,
            completed_by = ambit.current_principal(),
            completed_at = now()
        WHERE resource_id = ($1->>'resource_id')
          AND completed = false
        RETURNING jsonb_build_object(
            'completed', true,
            'item_id', id,
            'resource_id', resource_id,
            'completed_by', completed_by,
            'completed_at', completed_at
        )
    $$
);

SELECT ambit.register_action(
    p_action_key          => 'item.reopen',
    p_required_permission => 'item.complete',
    p_handler_sql         => $$
        UPDATE public.todo_items
        SET completed    = false,
            completed_by = NULL,
            completed_at = NULL
        WHERE resource_id = ($1->>'resource_id')
          AND completed = true
        RETURNING jsonb_build_object(
            'completed', false,
            'item_id', id,
            'resource_id', resource_id
        )
    $$
);

SELECT ambit.register_action(
    p_action_key          => 'list.share',
    p_required_permission => 'list.share',
    p_handler_sql         => $$
        SELECT ambit.action_grant(
            $1->>'resource_id',
            COALESCE(NULLIF($1->>'principal_id', ''), $1->>'target_principal'),
            $1->>'role_key'
        )
    $$,
    p_allowed_grant_roles => ARRAY['list_editor', 'list_viewer']
);

SELECT ambit.register_action(
    p_action_key          => 'list.unshare',
    p_required_permission => 'list.share',
    p_handler_sql         => $$
        SELECT ambit.action_revoke(
            $1->>'resource_id',
            COALESCE(NULLIF($1->>'principal_id', ''), $1->>'target_principal'),
            NULLIF($1->>'role_key', '')
        )
    $$
);

SELECT ambit.register_action(
    p_action_key          => 'list.members',
    p_required_permission => 'list.read',
    p_handler_sql         => $$
        SELECT ambit.action_list_grants($1->>'resource_id')
    $$
);

-- ============================================================================
-- 6. PostgREST RPC Wrappers (SECURITY INVOKER, zero role hardcoding)
-- ============================================================================
CREATE OR REPLACE FUNCTION public.run_action(
    action_key text,
    payload    jsonb DEFAULT '{}'::jsonb
)
RETURNS jsonb
LANGUAGE sql
SECURITY INVOKER
SET search_path = pg_catalog, ambit, public
AS $$
    SELECT ambit.run(action_key, payload);
$$;

CREATE OR REPLACE FUNCTION public.list_capabilities(resource_ids text[])
RETURNS TABLE (
    resource_id     text,
    can_share       boolean,
    can_delete      boolean,
    can_update_list boolean,
    can_add_items   boolean,
    can_edit_items  boolean
)
LANGUAGE plpgsql
STABLE
SECURITY INVOKER
SET search_path = pg_catalog, ambit, public
AS $$
BEGIN
    -- Always resolve caller principal first so empty resource_ids still fail closed (42501)
    PERFORM ambit.current_principal();

    RETURN QUERY
    SELECT
        r.id AS resource_id,
        ambit.can('list.share',  r.id) AS can_share,
        ambit.can('list.delete', r.id) AS can_delete,
        ambit.can('list.update', r.id) AS can_update_list,
        ambit.can('item.create', r.id) AS can_add_items,
        ambit.can('item.update', r.id) AS can_edit_items
    FROM pg_catalog.unnest(COALESCE(resource_ids, ARRAY[]::text[])) AS r(id)
    WHERE ambit.can('list.read', r.id);
END;
$$;

-- Grant DML & RPC execute to PUBLIC (works on Hosted AmbitDB Cloud AND self-hosted PostgREST).
-- pg_ambit FORCE RLS + BEFORE triggers + ambit.postgrest_pre_request() enforce strict
-- fail-closed per-principal authorization on every request.
GRANT SELECT ON public.workspaces TO PUBLIC;
GRANT SELECT, INSERT, UPDATE, DELETE ON public.todo_lists, public.todo_items TO PUBLIC;
GRANT USAGE, SELECT ON SEQUENCE public.todo_lists_id_seq, public.todo_items_id_seq TO PUBLIC;
GRANT EXECUTE ON FUNCTION public.run_action(text, jsonb) TO PUBLIC;
GRANT EXECUTE ON FUNCTION public.list_capabilities(text[]) TO PUBLIC;
