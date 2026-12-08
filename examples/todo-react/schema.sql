-- AmbitDB Multi-Tenant To-Do Schema (pg_ambit 0.4.0 / extension 1.1)
-- Runs verbatim on Hosted AmbitDB Cloud AND self-hosted AmbitDB + stock PostgREST.
-- Zero backend code, zero custom triggers, zero manual GRANTs.

CREATE EXTENSION IF NOT EXISTS pg_ambit;

-- 1. Hierarchy: tenant -> todo_list -> todo_item
SELECT ambit.define_resource_type('tenant');
SELECT ambit.define_resource_type('todo_list', ARRAY['tenant']);
SELECT ambit.define_resource_type('todo_item', ARRAY['todo_list']);

-- 2. Roles & Permissions
SELECT ambit.define_role('tenant_admin', ARRAY[
    'tenant.read',
    'list.create', 'list.read', 'list.update', 'list.delete', 'list.share',
    'item.create', 'item.read', 'item.update', 'item.complete', 'item.delete'
], 'Tenant Admin');

SELECT ambit.define_role('tenant_member', ARRAY['tenant.read', 'list.create'], 'Tenant Member');

SELECT ambit.define_role('list_owner', ARRAY[
    'list.read', 'list.update', 'list.delete', 'list.share',
    'item.create', 'item.read', 'item.update', 'item.complete', 'item.delete'
], 'List Owner');

SELECT ambit.define_role('list_editor', ARRAY[
    'list.read', 'item.create', 'item.read', 'item.update', 'item.complete', 'item.delete'
], 'List Editor');

SELECT ambit.define_role('list_viewer', ARRAY['list.read', 'item.read'], 'List Viewer');

-- 3. Tables
CREATE TABLE IF NOT EXISTS public.tenants (
    id          bigserial PRIMARY KEY,
    resource_id text NOT NULL UNIQUE REFERENCES ambit.resources(id),
    name        text NOT NULL CHECK (length(trim(name)) > 0)
);

-- Tenant teammate directory (enables sharing by name/email instead of opaque subject IDs)
CREATE TABLE IF NOT EXISTS public.tenant_members (
    id           bigserial PRIMARY KEY,
    tenant_id    bigint NOT NULL REFERENCES public.tenants(id) ON DELETE CASCADE,
    resource_id  text NOT NULL REFERENCES ambit.resources(id),
    user_id      text NOT NULL,
    email        text NOT NULL,
    display_name text NOT NULL,
    UNIQUE (tenant_id, user_id),
    UNIQUE (tenant_id, email)
);

CREATE TABLE IF NOT EXISTS public.todo_lists (
    id          bigserial PRIMARY KEY,
    tenant_id   bigint NOT NULL REFERENCES public.tenants(id),
    resource_id text NOT NULL UNIQUE REFERENCES ambit.resources(id),
    title       text NOT NULL CHECK (length(trim(title)) > 0),
    created_by  text NOT NULL DEFAULT ambit.current_principal(),
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS public.todo_items (
    id           bigserial PRIMARY KEY,
    list_id      bigint NOT NULL REFERENCES public.todo_lists(id) ON DELETE CASCADE,
    resource_id  text NOT NULL UNIQUE REFERENCES ambit.resources(id),
    title        text NOT NULL CHECK (length(trim(title)) > 0),
    completed    boolean NOT NULL DEFAULT false,
    completed_by text NULL,
    completed_at timestamptz NULL,
    created_by   text NOT NULL DEFAULT ambit.current_principal(),
    created_at   timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS tenant_members_tenant_idx ON public.tenant_members (tenant_id, display_name);
CREATE INDEX IF NOT EXISTS todo_lists_tenant_idx     ON public.todo_lists (tenant_id, id);
CREATE INDEX IF NOT EXISTS todo_items_list_idx       ON public.todo_items (list_id, id);

-- 4. Table & Column Policies (FORCE RLS + write triggers + automatic delegate/sequence grants)
SELECT ambit.protect_table('public.tenants'::regclass,        'tenant', 'tenant.read', p_owns_resource => false);
SELECT ambit.protect_table('public.tenant_members'::regclass, 'tenant', 'tenant.read', p_owns_resource => false);

SELECT ambit.protect_table(
    p_table                     => 'public.todo_lists'::regclass,
    p_resource_type             => 'todo_list',
    p_select_permission         => 'list.read',
    p_insert_permission         => 'list.create',
    p_delete_permission         => 'list.delete',
    p_update_default_permission => 'list.update',
    p_owns_resource             => true,
    p_parent_column             => 'tenant_id',
    p_parent_table              => 'public.tenants'::regclass,
    p_creator_role              => 'list_owner',
    p_created_by_column         => 'created_by'
);
SELECT ambit.set_immutable_columns('public.todo_lists'::regclass, ARRAY['id', 'tenant_id', 'created_at']);

SELECT ambit.protect_table(
    p_table                     => 'public.todo_items'::regclass,
    p_resource_type             => 'todo_item',
    p_select_permission         => 'item.read',
    p_insert_permission         => 'item.create',
    p_delete_permission         => 'item.delete',
    p_update_default_permission => 'item.update',
    p_owns_resource             => true,
    p_parent_column             => 'list_id',
    p_parent_table              => 'public.todo_lists'::regclass,
    p_created_by_column         => 'created_by'
);
SELECT ambit.set_immutable_columns('public.todo_items'::regclass, ARRAY['id', 'list_id', 'created_at']);
SELECT ambit.set_action_only_columns(
    'public.todo_items'::regclass,
    ARRAY['completed', 'completed_by', 'completed_at'],
    ARRAY['item.complete', 'item.reopen']
);

-- 5. Actions (ambit.run)
SELECT ambit.register_action(
    'item.complete', 'item.complete', $$
        UPDATE public.todo_items
        SET completed = true, completed_by = ambit.current_principal(), completed_at = now()
        WHERE resource_id = ($1->>'resource_id') AND completed = false
        RETURNING jsonb_build_object('id', id, 'resource_id', resource_id, 'completed', completed, 'completed_by', completed_by, 'completed_at', completed_at)
    $$
);

SELECT ambit.register_action(
    'item.reopen', 'item.complete', $$
        UPDATE public.todo_items
        SET completed = false, completed_by = NULL, completed_at = NULL
        WHERE resource_id = ($1->>'resource_id') AND completed = true
        RETURNING jsonb_build_object('id', id, 'resource_id', resource_id, 'completed', completed)
    $$
);

-- Share by teammate email OR principal_id; pg_ambit enforces same-tenant boundary in C!
SELECT ambit.register_action(
    'list.share', 'list.share', $$
        SELECT ambit.action_grant(
            $1->>'resource_id',
            COALESCE(
                NULLIF($1->>'principal_id', ''),
                (
                    SELECT tm.user_id
                    FROM public.tenant_members tm
                    JOIN public.todo_lists l ON l.tenant_id = tm.tenant_id
                    WHERE l.resource_id = ($1->>'resource_id')
                      AND lower(tm.email) = lower($1->>'email')
                    LIMIT 1
                )
            ),
            $1->>'role_key',
            p_require_same_ancestor_type => 'tenant'
        )
    $$,
    p_allowed_grant_roles => ARRAY['list_editor', 'list_viewer']
);

SELECT ambit.register_action(
    'list.unshare', 'list.share', $$
        SELECT ambit.action_revoke($1->>'resource_id', $1->>'principal_id', NULLIF($1->>'role_key', ''))
    $$
);

SELECT ambit.register_action(
    'list.members', 'list.read', $$
        SELECT ambit.action_list_grants($1->>'resource_id')
    $$
);

-- 6. Expose generic PostgREST RPCs (public.run_action + public.can_batch) to delegate roles
SELECT ambit.enable_postgrest('public');
