-- Test 01: Principal Isolation, Transaction-Local Binding, & Utility Hook Security
-- Setup phase (runs as postgres / admin)

INSERT INTO ambit.principals (id, principal_type, display_name) VALUES
    ('user:maya', 'user', 'Maya Worker'),
    ('user:alex', 'user', 'Alex Manager'),
    ('user:eve',  'user', 'Eve Outsider');

DROP ROLE IF EXISTS direct_maya;
DROP ROLE IF EXISTS delegate_api;
DROP ROLE IF EXISTS unregistered_bob;

CREATE ROLE direct_maya LOGIN PASSWORD 'test';
CREATE ROLE delegate_api LOGIN PASSWORD 'test';
CREATE ROLE unregistered_bob LOGIN PASSWORD 'test';

INSERT INTO ambit.db_roles (pg_role, mode, principal_id) VALUES
    ('direct_maya',  'direct',   'user:maya'),
    ('delegate_api', 'delegate', NULL);

-- Admin default principal & impersonation tx reset tests
DO $$
DECLARE
    v_p text;
BEGIN
    v_p := ambit.current_principal();
    IF v_p <> '__admin__' THEN
        RAISE EXCEPTION 'Expected __admin__, got %', v_p;
    END IF;
END $$;

-- Admin impersonation inside transaction resets on COMMIT
BEGIN;
SELECT ambit.set_principal('user:maya');
DO $$
BEGIN
    IF ambit.current_principal() <> 'user:maya' THEN
        RAISE EXCEPTION 'Expected user:maya inside tx, got %', ambit.current_principal();
    END IF;
END $$;
COMMIT;

DO $$
BEGIN
    IF ambit.current_principal() <> '__admin__' THEN
        RAISE EXCEPTION 'Expected __admin__ after COMMIT, got %', ambit.current_principal();
    END IF;
END $$;

-- Admin impersonation inside transaction resets on ROLLBACK
BEGIN;
SELECT ambit.set_principal('user:alex');
DO $$
BEGIN
    IF ambit.current_principal() <> 'user:alex' THEN
        RAISE EXCEPTION 'Expected user:alex inside tx, got %', ambit.current_principal();
    END IF;
END $$;
ROLLBACK;

DO $$
BEGIN
    IF ambit.current_principal() <> '__admin__' THEN
        RAISE EXCEPTION 'Expected __admin__ after ROLLBACK, got %', ambit.current_principal();
    END IF;
END $$;

-- Verify set_config cannot forge principal
SELECT set_config('app.principal', 'user:alex', false);
DO $$
BEGIN
    IF ambit.current_principal() <> '__admin__' THEN
        RAISE EXCEPTION 'set_config forged principal: %', ambit.current_principal();
    END IF;
END $$;

SELECT '01_setup_ok' AS status;
