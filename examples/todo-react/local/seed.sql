-- Local self-hosted seed (separate from schema.sql so schema.sql runs verbatim on AmbitDB Cloud).
-- Creates the PostgREST delegate login (automatically granted DML + sequence + RPC access by pg_ambit 0.4.0!),
-- two isolated tenants (Acme Corp & Globex Corp), teammate directory rows, and starter lists.

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'postgrest_api') THEN
        CREATE ROLE postgrest_api LOGIN PASSWORD 'pgrst-local-dev'
            NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT;
    END IF;
END $$;

-- One line registers the delegate role and grants table/sequence/RPC privileges automatically!
SELECT ambit.register_db_role('postgrest_api', 'delegate');

-- Two isolated tenants in the same database
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM ambit.resources WHERE id = 'tenant:acme') THEN
        PERFORM ambit.create_resource('tenant:acme', NULL, 'tenant', 'Acme Corp');
    END IF;
    IF NOT EXISTS (SELECT 1 FROM ambit.resources WHERE id = 'tenant:globex') THEN
        PERFORM ambit.create_resource('tenant:globex', NULL, 'tenant', 'Globex Corp');
    END IF;
END $$;

INSERT INTO public.tenants (resource_id, name) VALUES
    ('tenant:acme',   'Acme Corp'),
    ('tenant:globex', 'Globex Corp')
ON CONFLICT (resource_id) DO NOTHING;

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
    ('user:alice',   'tenant_admin',  'tenant:acme'),
    ('user:bob',     'tenant_member', 'tenant:acme'),
    ('user:carol',   'tenant_member', 'tenant:acme'),
    ('user:mallory', 'tenant_admin',  'tenant:globex')
) AS v(subject_id, role_id, resource_id)
WHERE NOT EXISTS (
    SELECT 1 FROM ambit.grants g
    WHERE g.subject_id = v.subject_id AND g.role_id = v.role_id AND g.resource_id = v.resource_id
);

-- Seed tenant teammate directory + starter lists
DO $$
DECLARE
    v_acme_id   bigint;
    v_globex_id bigint;
    v_list_id   bigint;
BEGIN
    SELECT id INTO v_acme_id   FROM public.tenants WHERE resource_id = 'tenant:acme';
    SELECT id INTO v_globex_id FROM public.tenants WHERE resource_id = 'tenant:globex';

    INSERT INTO public.tenant_members (tenant_id, resource_id, user_id, email, display_name) VALUES
        (v_acme_id,   'tenant:acme',   'user:alice',   'alice@acme.local',     'Alice Chen'),
        (v_acme_id,   'tenant:acme',   'user:bob',     'bob@acme.local',       'Bob Ortiz'),
        (v_acme_id,   'tenant:acme',   'user:carol',   'carol@acme.local',     'Carol Patel'),
        (v_globex_id, 'tenant:globex', 'user:mallory', 'mallory@globex.local', 'Mallory Vance')
    ON CONFLICT (tenant_id, user_id) DO NOTHING;

    IF NOT EXISTS (SELECT 1 FROM ambit.resources WHERE id = 'todo_list:acme_launch') THEN
        PERFORM ambit.create_resource('todo_list:acme_launch', 'tenant:acme', 'todo_list', 'Acme Q4 Launch');
        INSERT INTO ambit.grants (subject_id, role_id, resource_id)
        VALUES ('user:alice', 'list_owner', 'todo_list:acme_launch');

        INSERT INTO public.todo_lists (tenant_id, resource_id, title, created_by)
        VALUES (v_acme_id, 'todo_list:acme_launch', 'Acme Q4 Launch', 'user:alice')
        RETURNING id INTO v_list_id;

        PERFORM ambit.create_resource('todo_item:acme_1', 'todo_list:acme_launch', 'todo_item', 'Verify multi-tenant RLS');
        PERFORM ambit.create_resource('todo_item:acme_2', 'todo_list:acme_launch', 'todo_item', 'Share list with Bob');
        INSERT INTO public.todo_items (list_id, resource_id, title, created_by) VALUES
            (v_list_id, 'todo_item:acme_1', 'Verify multi-tenant RLS', 'user:alice'),
            (v_list_id, 'todo_item:acme_2', 'Share this list with Bob (bob@acme.local)', 'user:alice');
    END IF;

    IF NOT EXISTS (SELECT 1 FROM ambit.resources WHERE id = 'todo_list:globex_secret') THEN
        PERFORM ambit.create_resource('todo_list:globex_secret', 'tenant:globex', 'todo_list', 'Globex Acquisition Plan');
        INSERT INTO ambit.grants (subject_id, role_id, resource_id)
        VALUES ('user:mallory', 'list_owner', 'todo_list:globex_secret');

        INSERT INTO public.todo_lists (tenant_id, resource_id, title, created_by)
        VALUES (v_globex_id, 'todo_list:globex_secret', 'Globex Acquisition Plan (Confidential)', 'user:mallory')
        RETURNING id INTO v_list_id;

        PERFORM ambit.create_resource('todo_item:globex_1', 'todo_list:globex_secret', 'todo_item', 'Confidential term sheet');
        INSERT INTO public.todo_items (list_id, resource_id, title, created_by) VALUES
            (v_list_id, 'todo_item:globex_1', 'Finalize confidential term sheet', 'user:mallory');
    END IF;
END $$;
