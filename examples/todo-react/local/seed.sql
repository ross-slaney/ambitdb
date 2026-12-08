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
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM ambit.resources WHERE id = 'org:acme') THEN
        PERFORM ambit.create_resource('org:acme', NULL, 'org', 'Acme Corp');
    END IF;
    IF NOT EXISTS (SELECT 1 FROM ambit.resources WHERE id = 'org:globex') THEN
        PERFORM ambit.create_resource('org:globex', NULL, 'org', 'Globex Corp');
    END IF;
END $$;

-- Demo principals (matching sub claims from local/dev-oidc/)
INSERT INTO ambit.principals (id, principal_type, display_name) VALUES
    ('user:alice',   'user', 'Alice Chen'),
    ('user:bob',     'user', 'Bob Ortiz'),
    ('user:carol',   'user', 'Carol Patel'),
    ('user:mallory', 'user', 'Mallory Vance')
ON CONFLICT (id) DO UPDATE SET display_name = EXCLUDED.display_name;

INSERT INTO ambit.grants (subject_id, role_id, resource_id)
SELECT v.subject_id, v.role_id, v.resource_id
FROM (VALUES
    ('user:alice',   'org_admin',  'org:acme'),
    ('user:bob',     'org_member', 'org:acme'),
    ('user:carol',   'org_member', 'org:acme'),
    ('user:mallory', 'org_admin',  'org:globex')
) AS v(subject_id, role_id, resource_id)
WHERE NOT EXISTS (
    SELECT 1 FROM ambit.grants g
    WHERE g.subject_id = v.subject_id AND g.role_id = v.role_id AND g.resource_id = v.resource_id
);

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
        INSERT INTO ambit.grants (subject_id, role_id, resource_id)
        VALUES ('user:alice', 'list_owner', 'list:acme_launch');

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
        INSERT INTO ambit.grants (subject_id, role_id, resource_id)
        VALUES ('user:mallory', 'list_owner', 'list:globex_secret');

        INSERT INTO public.lists (resource_id, title, created_by)
        VALUES ('list:globex_secret', 'Globex Acquisition Plan (Confidential)', 'user:mallory')
        RETURNING id INTO v_list_id;

        PERFORM ambit.create_resource('item:globex_1', 'list:globex_secret', 'item', 'Confidential term sheet');
        INSERT INTO public.items (list_id, resource_id, title, created_by) VALUES
            (v_list_id, 'item:globex_1', 'Finalize confidential term sheet', 'user:mallory');
    END IF;
END $$;
