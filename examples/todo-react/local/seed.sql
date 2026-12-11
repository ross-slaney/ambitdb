-- Local self-hosted seed (separate from schema.sql so schema.sql runs verbatim on AmbitDB Cloud).
-- Registers the PostgREST delegate login, two isolated orgs in ambit.resources (Acme Corp & Globex Corp),
-- teammate directory entries, and starter lists/items.

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'postgrest_api') THEN
        CREATE ROLE postgrest_api LOGIN PASSWORD 'pgrst-local-dev'
            NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT;
    END IF;
END $$;

-- Automatically grants table DML, owned sequence privileges, and PostgREST RPC execute rights
SELECT ambit.register_db_role('postgrest_api', 'delegate');

-- Two isolated orgs live directly in ambit.resources (no shadow orgs/tenants table)
SELECT ambit.ensure_resource('org:acme',   'org', NULL, 'Acme Corp');
SELECT ambit.ensure_resource('org:globex', 'org', NULL, 'Globex Corp');

-- Demo principals (matching sub claims from local/dev-oidc/) + role grants
SELECT ambit.upsert_principal('user:alice',   'user', 'Alice Chen',    true);
SELECT ambit.upsert_principal('user:bob',     'user', 'Bob Ortiz',     true);
SELECT ambit.upsert_principal('user:carol',   'user', 'Carol Patel',   true);
SELECT ambit.upsert_principal('user:mallory', 'user', 'Mallory Vance', true);

SELECT ambit.grant_role('user:alice',   'org_admin',  'org:acme');
SELECT ambit.grant_role('user:bob',     'org_member', 'org:acme');
SELECT ambit.grant_role('user:carol',   'org_member', 'org:acme');
SELECT ambit.grant_role('user:mallory', 'org_admin',  'org:globex');

-- Teammate directory entries attached directly to org:* via resource_id
INSERT INTO public.org_directory (resource_id, user_id, email, display_name) VALUES
    ('org:acme',   'user:alice',   'alice@acme.local',     'Alice Chen'),
    ('org:acme',   'user:bob',     'bob@acme.local',       'Bob Ortiz'),
    ('org:acme',   'user:carol',   'carol@acme.local',     'Carol Patel'),
    ('org:globex', 'user:mallory', 'mallory@globex.local', 'Mallory Vance')
ON CONFLICT (resource_id, user_id) DO NOTHING;

-- Starter lists and items
DO $$
DECLARE
    v_list_id bigint;
BEGIN
    IF NOT EXISTS (SELECT 1 FROM ambit.resources WHERE id = 'list:acme_launch') THEN
        PERFORM ambit.create_resource('list:acme_launch', 'org:acme', 'list', 'Acme Q4 Launch');
        PERFORM ambit.grant_role('user:alice', 'list_owner', 'list:acme_launch');

        INSERT INTO public.lists (resource_id, title, created_by)
        VALUES ('list:acme_launch', 'Acme Q4 Launch', 'user:alice')
        RETURNING id INTO v_list_id;

        PERFORM ambit.create_resource('item:acme_1', 'list:acme_launch', 'item', 'Verify resource-tree RLS');
        PERFORM ambit.create_resource('item:acme_2', 'list:acme_launch', 'item', 'Share list with Bob');
        INSERT INTO public.items (list_id, resource_id, title, created_by) VALUES
            (v_list_id, 'item:acme_1', 'Verify resource-tree RLS (zero tenant_id columns)', 'user:alice'),
            (v_list_id, 'item:acme_2', 'Share this list with Bob (bob@acme.local)', 'user:alice');
    END IF;

    IF NOT EXISTS (SELECT 1 FROM ambit.resources WHERE id = 'list:globex_secret') THEN
        PERFORM ambit.create_resource('list:globex_secret', 'org:globex', 'list', 'Globex Acquisition Plan');
        PERFORM ambit.grant_role('user:mallory', 'list_owner', 'list:globex_secret');

        INSERT INTO public.lists (resource_id, title, created_by)
        VALUES ('list:globex_secret', 'Globex Acquisition Plan (Confidential)', 'user:mallory')
        RETURNING id INTO v_list_id;

        PERFORM ambit.create_resource('item:globex_1', 'list:globex_secret', 'item', 'Confidential term sheet');
        INSERT INTO public.items (list_id, resource_id, title, created_by) VALUES
            (v_list_id, 'item:globex_1', 'Finalize confidential term sheet', 'user:mallory');
    END IF;
END $$;

ANALYZE public.org_directory;
ANALYZE public.lists;
ANALYZE public.items;
ANALYZE ambit.resources;
ANALYZE ambit.grants;
