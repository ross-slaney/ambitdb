-- AmbitDB Multi-Org To-Do Schema (AmbitDB v0.6.0 / pg_ambit 1.3 — Track 2B Stock PostgREST + OIDC)
-- Runs verbatim on Hosted AmbitDB Cloud AND self-hosted AmbitDB + stock PostgREST.
-- Zero backend code, zero shadow tenants/orgs tables, zero tenant_id/org_id columns,
-- and zero manual create_sort_index calls (normal B-tree indexes auto-mirror into AmbitSubtreeIndexScan).

CREATE EXTENSION IF NOT EXISTS pg_ambit;

-- 1. Resource Type Tree: org -> list -> item
--    `org` lives ONLY in ambit.resources (no shadow public.orgs or public.tenants table).
SELECT ambit.define_resource_type('org');
SELECT ambit.define_resource_type('list', ARRAY['org']);
SELECT ambit.define_resource_type('item', ARRAY['list']);

-- 2. Roles & Permissions
SELECT ambit.define_role('org_admin', ARRAY[
    'org.read',
    'list.create', 'list.read', 'list.update', 'list.delete', 'list.share',
    'item.create', 'item.read', 'item.update', 'item.complete', 'item.delete'
], 'Organization Admin');

SELECT ambit.define_role('org_member', ARRAY['org.read', 'list.create'], 'Organization Member');

SELECT ambit.define_role('list_owner', ARRAY[
    'list.read', 'list.update', 'list.delete', 'list.share',
    'item.create', 'item.read', 'item.update', 'item.complete', 'item.delete'
], 'List Owner');

SELECT ambit.define_role('list_editor', ARRAY[
    'list.read', 'item.create', 'item.read', 'item.update', 'item.complete', 'item.delete'
], 'List Editor');

SELECT ambit.define_role('list_viewer', ARRAY['list.read', 'item.read'], 'List Viewer');

-- 3. Domain Tables (only resource_id + genuine domain FKs; no org_id or tenant_id)
CREATE TABLE IF NOT EXISTS public.lists (
    id          bigserial PRIMARY KEY,
    resource_id text NOT NULL UNIQUE REFERENCES ambit.resources(id),
    title       text NOT NULL CHECK (length(trim(title)) > 0),
    created_by  text NOT NULL DEFAULT ambit.current_principal(),
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS public.items (
    id           bigserial PRIMARY KEY,
    list_id      bigint NOT NULL REFERENCES public.lists(id) ON DELETE CASCADE,
    resource_id  text NOT NULL UNIQUE REFERENCES ambit.resources(id),
    title        text NOT NULL CHECK (length(trim(title)) > 0),
    completed    boolean NOT NULL DEFAULT false,
    completed_by text NULL,
    completed_at timestamptz NULL,
    created_by   text NOT NULL DEFAULT ambit.current_principal(),
    created_at   timestamptz NOT NULL DEFAULT now()
);

-- Optional teammate directory for email-based sharing (attached directly to org:* via resource_id).
CREATE TABLE IF NOT EXISTS public.org_directory (
    id           bigserial PRIMARY KEY,
    resource_id  text NOT NULL REFERENCES ambit.resources(id),
    user_id      text NOT NULL,
    email        text NOT NULL,
    display_name text NOT NULL,
    UNIQUE (resource_id, user_id),
    UNIQUE (resource_id, email)
);

-- Standard PostgreSQL B-tree indexes — automatically mirrored into single-copy
-- Subtree-Aware Sort+Bloom (ambit_ckey_ops) GiST indexes by ambit.protect_table(...)
-- so sorted ORDER BY ... LIMIT P queries execute via Custom Scan (AmbitSubtreeIndexScan) in ~1 ms.
CREATE INDEX IF NOT EXISTS lists_created_idx     ON public.lists (created_at, id);
CREATE INDEX IF NOT EXISTS items_list_idx        ON public.items (list_id, id);
CREATE INDEX IF NOT EXISTS items_created_idx     ON public.items (created_at, id);
CREATE INDEX IF NOT EXISTS org_directory_res_idx ON public.org_directory (resource_id, display_name);

-- 4. Table & Column Policies (FORCE RLS + write triggers + automatic B-tree index mirroring & delegate grants)
SELECT ambit.protect_table(
    p_table             => 'public.org_directory'::regclass,
    p_resource_type     => 'org',
    p_select_permission => 'org.read',
    p_owns_resource     => false
);

SELECT ambit.protect_table(
    p_table                     => 'public.lists'::regclass,
    p_resource_type             => 'list',
    p_select_permission         => 'list.read',
    p_insert_permission         => 'list.create',
    p_delete_permission         => 'list.delete',
    p_update_default_permission => 'list.update',
    p_owns_resource             => true,
    p_created_by_column         => 'created_by'
);
SELECT ambit.set_immutable_columns('public.lists'::regclass, ARRAY['id', 'created_at']);

SELECT ambit.protect_table(
    p_table                     => 'public.items'::regclass,
    p_resource_type             => 'item',
    p_select_permission         => 'item.read',
    p_insert_permission         => 'item.create',
    p_delete_permission         => 'item.delete',
    p_update_default_permission => 'item.update',
    p_owns_resource             => true,
    p_parent_column             => 'list_id',
    p_parent_table              => 'public.lists'::regclass,
    p_created_by_column         => 'created_by'
);
SELECT ambit.set_immutable_columns('public.items'::regclass, ARRAY['id', 'list_id', 'created_at']);
SELECT ambit.set_action_only_columns(
    'public.items'::regclass,
    ARRAY['completed', 'completed_by', 'completed_at'],
    ARRAY['item.complete', 'item.reopen']
);

-- 5. Resource-Tree Read Helpers (single source of truth in ambit.resources)
--    Read-only view of the caller's accessible org nodes for the UI switcher.
CREATE OR REPLACE VIEW public.orgs AS
SELECT r.id AS resource_id, r.name
FROM ambit.resources r
WHERE ambit.current_principal() IS NOT NULL
  AND r.resource_type = 'org'
  AND r.is_active
  AND ambit.accessible(r.id, 'org.read');

GRANT SELECT ON public.orgs TO PUBLIC;

--    Resolve a readable list's owning org ancestor via Euler intervals (works at any tree depth).
CREATE OR REPLACE FUNCTION public.org_of_list(p_list_resource_id text)
RETURNS text
LANGUAGE sql
STABLE
SECURITY DEFINER
SET search_path = pg_catalog, ambit
AS $$
    SELECT a.id
    FROM ambit.resources r
    JOIN ambit.resources a
      ON a.resource_type = 'org'
     AND r.tin BETWEEN a.tin AND a.tout
    WHERE ambit.current_principal() IS NOT NULL
      AND r.id = p_list_resource_id
      AND r.resource_type = 'list'
      AND ambit.accessible(r.id, 'list.read')
      AND ambit.accessible(a.id, 'org.read')
    ORDER BY a.tin DESC
    LIMIT 1;
$$;

--    PostgREST computed column on public.lists: GET /lists?select=*,org_resource_id
CREATE OR REPLACE FUNCTION public.org_resource_id(l public.lists)
RETURNS text
LANGUAGE sql
STABLE
SECURITY INVOKER
SET search_path = pg_catalog, public
AS $$
    SELECT public.org_of_list(l.resource_id);
$$;

-- 6. Registered Actions (ambit.run)
--    Atomically attach a new list node under an org in ambit.resources, grant list_owner, and insert the row.
SELECT ambit.register_action(
    'list.create', 'list.create', $$
        WITH
          new_id AS MATERIALIZED (
              SELECT 'list:' || pg_catalog.gen_random_uuid()::text AS rid
          ),
          created_res AS MATERIALIZED (
              SELECT ambit.action_create_resource(
                  new_id.rid,
                  'list',
                  $1->>'resource_id',
                  COALESCE(NULLIF(trim($1->>'title'), ''), 'Untitled')
              ) AS res,
              new_id.rid
              FROM new_id
          ),
          owner_grant AS MATERIALIZED (
              SELECT ambit.action_grant(
                  created_res.rid,
                  ambit.current_principal(),
                  'list_owner'
              ) AS gr,
              created_res.rid
              FROM created_res
          ),
          inserted AS (
              INSERT INTO public.lists (resource_id, title)
              SELECT owner_grant.rid, $1->>'title'
              FROM owner_grant
              RETURNING id, resource_id, title, created_by, created_at
          )
        SELECT pg_catalog.jsonb_build_object(
            'id', id,
            'resource_id', resource_id,
            'org_resource_id', $1->>'resource_id',
            'title', title,
            'created_by', created_by,
            'created_at', created_at
        )
        FROM inserted
    $$,
    p_allowed_grant_roles => ARRAY['list_owner']
);

SELECT ambit.register_action(
    'item.complete', 'item.complete', $$
        UPDATE public.items
        SET completed = true, completed_by = ambit.current_principal(), completed_at = now()
        WHERE resource_id = ($1->>'resource_id') AND completed = false
        RETURNING jsonb_build_object('id', id, 'resource_id', resource_id, 'completed', completed, 'completed_by', completed_by, 'completed_at', completed_at)
    $$
);

SELECT ambit.register_action(
    'item.reopen', 'item.complete', $$
        UPDATE public.items
        SET completed = false, completed_by = NULL, completed_at = NULL
        WHERE resource_id = ($1->>'resource_id') AND completed = true
        RETURNING jsonb_build_object('id', id, 'resource_id', resource_id, 'completed', completed)
    $$
);

-- Share by teammate email OR principal_id; pg_ambit enforces same-org ancestor boundary in C.
SELECT ambit.register_action(
    'list.share', 'list.share', $$
        SELECT ambit.action_grant(
            $1->>'resource_id',
            COALESCE(
                NULLIF($1->>'principal_id', ''),
                (
                    SELECT d.user_id
                    FROM public.org_directory d
                    WHERE d.resource_id = public.org_of_list($1->>'resource_id')
                      AND lower(d.email) = lower($1->>'email')
                    LIMIT 1
                )
            ),
            $1->>'role_key',
            p_require_same_ancestor_type => 'org'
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

-- 7. Expose generic PostgREST RPCs (public.run_action + public.can_batch) to delegate roles
SELECT ambit.enable_postgrest('public');
