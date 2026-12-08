-- Local self-hosted seed (separate from schema.sql so schema.sql runs verbatim
-- on Hosted AmbitDB Cloud where PostgREST delegate roles and principals are managed automatically).

-- Non-superuser delegate role used by stock PostgREST
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'postgrest_api') THEN
        CREATE ROLE postgrest_api LOGIN PASSWORD 'pgrst-local-dev'
            NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT;
    END IF;
END $$;

INSERT INTO ambit.db_roles (pg_role, mode, principal_id, allowed_scope_resource_id)
VALUES ('postgrest_api', 'delegate', NULL, NULL)
ON CONFLICT (pg_role) DO UPDATE
SET mode = EXCLUDED.mode,
    principal_id = EXCLUDED.principal_id,
    allowed_scope_resource_id = EXCLUDED.allowed_scope_resource_id;

GRANT USAGE ON SCHEMA public TO postgrest_api;
GRANT SELECT ON public.workspaces TO postgrest_api;
GRANT SELECT, INSERT, UPDATE, DELETE ON public.todo_lists, public.todo_items TO postgrest_api;
GRANT USAGE, SELECT ON SEQUENCE public.todo_lists_id_seq, public.todo_items_id_seq TO postgrest_api;
GRANT EXECUTE ON FUNCTION public.run_action(text, jsonb) TO postgrest_api;
GRANT EXECUTE ON FUNCTION public.list_capabilities(text[]) TO postgrest_api;

-- Demo principals (matching sub claims issued by dev-oidc/)
INSERT INTO ambit.principals (id, principal_type, display_name) VALUES
    ('user:alice', 'user', 'Alice'),
    ('user:bob',   'user', 'Bob'),
    ('user:carol', 'user', 'Carol')
ON CONFLICT (id) DO UPDATE
SET display_name = EXCLUDED.display_name;

-- Grant todo_user on root workspace app:todos (idempotent)
INSERT INTO ambit.grants (subject_id, role_id, resource_id)
SELECT p.id, 'todo_user', 'app:todos'
FROM (VALUES ('user:alice'), ('user:bob'), ('user:carol')) AS p(id)
WHERE NOT EXISTS (
    SELECT 1 FROM ambit.grants g
    WHERE g.subject_id = p.id
      AND g.role_id = 'todo_user'
      AND g.resource_id = 'app:todos'
);

-- Seed starter lists for Alice and Carol (Bob starts with 0 visible lists!)
DO $$
DECLARE
    v_alice_list_id bigint;
    v_carol_list_id bigint;
BEGIN
    IF NOT EXISTS (SELECT 1 FROM ambit.resources WHERE id = 'todo_list:alice_starter') THEN
        PERFORM ambit.create_resource('todo_list:alice_starter', 'app:todos', 'todo_list', 'Alice Launch Checklist');
        INSERT INTO ambit.grants (subject_id, role_id, resource_id)
        VALUES ('user:alice', 'list_owner', 'todo_list:alice_starter');

        INSERT INTO public.todo_lists (workspace_id, resource_id, title, created_by)
        VALUES (1, 'todo_list:alice_starter', 'Launch Checklist', 'user:alice')
        RETURNING id INTO v_alice_list_id;

        PERFORM ambit.create_resource('todo_item:alice_1', 'todo_list:alice_starter', 'todo_item', 'Verify pg_ambit');
        PERFORM ambit.create_resource('todo_item:alice_2', 'todo_list:alice_starter', 'todo_item', 'Share list with Bob');

        INSERT INTO public.todo_items (resource_id, list_id, list_resource_id, title, created_by)
        VALUES
            ('todo_item:alice_1', v_alice_list_id, 'todo_list:alice_starter', 'Verify pg_ambit row & column security', 'user:alice'),
            ('todo_item:alice_2', v_alice_list_id, 'todo_list:alice_starter', 'Share this list with Bob as viewer or editor', 'user:alice');
    END IF;

    IF NOT EXISTS (SELECT 1 FROM ambit.resources WHERE id = 'todo_list:carol_private') THEN
        PERFORM ambit.create_resource('todo_list:carol_private', 'app:todos', 'todo_list', 'Carol Private Notes');
        INSERT INTO ambit.grants (subject_id, role_id, resource_id)
        VALUES ('user:carol', 'list_owner', 'todo_list:carol_private');

        INSERT INTO public.todo_lists (workspace_id, resource_id, title, created_by)
        VALUES (1, 'todo_list:carol_private', 'Q4 Board Prep (Private)', 'user:carol')
        RETURNING id INTO v_carol_list_id;

        PERFORM ambit.create_resource('todo_item:carol_1', 'todo_list:carol_private', 'todo_item', 'Board deck');

        INSERT INTO public.todo_items (resource_id, list_id, list_resource_id, title, created_by)
        VALUES
            ('todo_item:carol_1', v_carol_list_id, 'todo_list:carol_private', 'Finalize confidential Q4 metrics', 'user:carol');
    END IF;
END $$;
