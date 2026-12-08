-- pg_ambit 1.0 -> 1.1 extension upgrade script

-- 1. Schema additions
ALTER TABLE ambit.table_policies
    ADD COLUMN IF NOT EXISTS created_by_column text NULL;

CREATE TABLE IF NOT EXISTS ambit_sys.postgrest_schemas (
    schema_name name PRIMARY KEY
);
REVOKE ALL ON TABLE ambit_sys.postgrest_schemas FROM PUBLIC;

-- 2. Pre-installed generic ambit.can_batch (fail-closed)
CREATE OR REPLACE FUNCTION ambit.can_batch(
    p_permissions  text[],
    p_resource_ids text[]
)
RETURNS TABLE (
    permission  text,
    resource_id text,
    allowed     boolean
)
LANGUAGE plpgsql
STABLE
SECURITY INVOKER
SET search_path = pg_catalog, ambit
AS $$
BEGIN
    -- Always validate principal first so empty arrays still fail closed (42501)
    -- and PostgreSQL cannot inline or elide the security check.
    PERFORM ambit.current_principal();

    RETURN QUERY
    SELECT p AS permission,
           r AS resource_id,
           ambit.can(p, r) AS allowed
    FROM pg_catalog.unnest(COALESCE(p_permissions, '{}'::text[])) AS p
    CROSS JOIN pg_catalog.unnest(COALESCE(p_resource_ids, '{}'::text[])) AS r;
END;
$$;

-- 3. Extend ambit.action_grant with optional 6th arg p_require_same_ancestor_type
DROP FUNCTION ambit.action_grant(text, text, text, timestamptz, timestamptz);

CREATE FUNCTION ambit.action_grant(
    p_resource_id                text,
    p_target_principal           text,
    p_role_key                   text,
    p_expires_at                 timestamptz DEFAULT NULL,
    p_valid_from                 timestamptz DEFAULT NULL,
    p_require_same_ancestor_type text        DEFAULT NULL
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_grant'
LANGUAGE C VOLATILE;

-- 4. Declarative catalog & column policy helpers + 4-arg set_column_policy overload
CREATE OR REPLACE FUNCTION ambit.define_resource_type(
    p_id              text,
    p_allowed_parents text[] DEFAULT '{}'::text[]
)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
BEGIN
    INSERT INTO ambit.resource_types (id, allowed_parents)
    VALUES (p_id, COALESCE(p_allowed_parents, '{}'::text[]))
    ON CONFLICT (id) DO UPDATE
    SET allowed_parents = EXCLUDED.allowed_parents;
END;
$$;

CREATE OR REPLACE FUNCTION ambit.define_role(
    p_role_id     text,
    p_permissions text[],
    p_name        text DEFAULT NULL
)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_perms text[];
BEGIN
    SELECT COALESCE(pg_catalog.array_agg(DISTINCT p), '{}'::text[])
    INTO v_perms
    FROM pg_catalog.unnest(COALESCE(p_permissions, '{}'::text[])) AS p
    WHERE p IS NOT NULL AND p <> '';

    IF pg_catalog.cardinality(v_perms) > 0 THEN
        INSERT INTO ambit.permissions (id)
        SELECT p FROM pg_catalog.unnest(v_perms) AS p
        ON CONFLICT (id) DO NOTHING;
    END IF;

    INSERT INTO ambit.roles (id, name)
    VALUES (p_role_id, COALESCE(NULLIF(p_name, ''), p_role_id))
    ON CONFLICT (id) DO UPDATE
    SET name = CASE WHEN p_name IS NOT NULL THEN p_name ELSE ambit.roles.name END;

    DELETE FROM ambit.role_permissions
    WHERE role_id = p_role_id
      AND NOT (permission_id = ANY(v_perms));

    IF pg_catalog.cardinality(v_perms) > 0 THEN
        INSERT INTO ambit.role_permissions (role_id, permission_id)
        SELECT p_role_id, p FROM pg_catalog.unnest(v_perms) AS p
        ON CONFLICT (role_id, permission_id) DO NOTHING;
    END IF;

    UPDATE ambit_sys.state SET policy_version = policy_version + 1;
END;
$$;

CREATE OR REPLACE FUNCTION ambit.set_column_policy(
    regclass,
    text,
    text,
    text[]
)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
BEGIN
    IF $3 IS DISTINCT FROM 'action_only' THEN
        RAISE EXCEPTION 'ambit.set_column_policy(table, column, mode, action_keys[]) requires mode = ''action_only'', got %', COALESCE($3, 'NULL')
            USING ERRCODE = '22023';
    END IF;
    PERFORM ambit.set_column_policy($1, $2, $3, NULL::text, NULL::text, $4);
END;
$$;

CREATE OR REPLACE FUNCTION ambit.set_immutable_columns(
    p_table   regclass,
    p_columns text[]
)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_col text;
BEGIN
    FOREACH v_col IN ARRAY COALESCE(p_columns, '{}'::text[])
    LOOP
        IF v_col IS NOT NULL AND v_col <> '' THEN
            PERFORM ambit.set_column_policy(p_table, v_col, 'immutable');
        END IF;
    END LOOP;
END;
$$;

CREATE OR REPLACE FUNCTION ambit.set_action_only_columns(
    p_table             regclass,
    p_columns           text[],
    p_action_keys       text[],
    p_update_permission text DEFAULT NULL
)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_col text;
BEGIN
    FOREACH v_col IN ARRAY COALESCE(p_columns, '{}'::text[])
    LOOP
        IF v_col IS NOT NULL AND v_col <> '' THEN
            PERFORM ambit.set_column_policy(
                p_table,
                v_col,
                'action_only',
                p_update_permission,
                NULL::text,
                p_action_keys
            );
        END IF;
    END LOOP;
END;
$$;

-- 5. Automatic delegate role grants & PostgREST bootstrap
CREATE OR REPLACE FUNCTION ambit.grant_delegate_access(
    p_table regclass,
    p_role  name DEFAULT NULL
)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_schema  name;
    v_relname name;
    v_role    name;
    v_seq     record;
BEGIN
    SELECT n.nspname, c.relname
    INTO v_schema, v_relname
    FROM pg_catalog.pg_class c
    JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
    WHERE c.oid = p_table;

    IF v_schema IS NULL THEN
        RETURN;
    END IF;

    IF v_schema IN ('ambit', 'ambit_sys', 'pg_catalog', 'information_schema') THEN
        RAISE EXCEPTION 'ambit.grant_delegate_access(): cannot grant delegate access on internal schema "%"', v_schema
            USING ERRCODE = '42501';
    END IF;

    FOR v_role IN
        SELECT pr.rolname
        FROM pg_catalog.pg_roles pr
        WHERE (p_role IS NOT NULL AND pr.rolname = p_role)
           OR (p_role IS NULL AND EXISTS (
               SELECT 1
               FROM ambit.db_roles dr
               WHERE dr.pg_role = pr.rolname
                 AND dr.mode = 'delegate'
           ))
    LOOP
        EXECUTE pg_catalog.format('GRANT USAGE ON SCHEMA %I TO %I', v_schema, v_role);
        EXECUTE pg_catalog.format('GRANT SELECT, INSERT, UPDATE, DELETE ON %I.%I TO %I', v_schema, v_relname, v_role);

        FOR v_seq IN
            SELECT seq_ns.nspname AS seq_schema, seq_cls.relname AS seq_name
            FROM pg_catalog.pg_depend dep
            JOIN pg_catalog.pg_class seq_cls
              ON seq_cls.oid = dep.objid
             AND seq_cls.relkind = 'S'
            JOIN pg_catalog.pg_namespace seq_ns
              ON seq_ns.oid = seq_cls.relnamespace
            WHERE dep.classid = 'pg_catalog.pg_class'::regclass
              AND dep.refclassid = 'pg_catalog.pg_class'::regclass
              AND dep.refobjid = p_table
              AND dep.deptype IN ('a', 'i')
        LOOP
            IF v_seq.seq_schema <> v_schema THEN
                EXECUTE pg_catalog.format('GRANT USAGE ON SCHEMA %I TO %I', v_seq.seq_schema, v_role);
            END IF;
            EXECUTE pg_catalog.format(
                'GRANT USAGE, SELECT ON SEQUENCE %I.%I TO %I',
                v_seq.seq_schema, v_seq.seq_name, v_role
            );
        END LOOP;
    END LOOP;
END;
$$;

CREATE OR REPLACE FUNCTION ambit.sync_delegate_grants(
    p_role name DEFAULT NULL
)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_tbl    regclass;
    v_role   name;
    v_schema name;
BEGIN
    FOR v_tbl IN
        SELECT tp.table_regclass
        FROM ambit.table_policies tp
        JOIN pg_catalog.pg_class c ON c.oid = tp.table_regclass
    LOOP
        PERFORM ambit.grant_delegate_access(v_tbl, p_role);
    END LOOP;

    FOR v_role IN
        SELECT pr.rolname
        FROM pg_catalog.pg_roles pr
        WHERE (p_role IS NOT NULL AND pr.rolname = p_role)
           OR (p_role IS NULL AND EXISTS (
               SELECT 1
               FROM ambit.db_roles dr
               WHERE dr.pg_role = pr.rolname
                 AND dr.mode = 'delegate'
           ))
    LOOP
        FOR v_schema IN
            SELECT s.schema_name
            FROM (
                SELECT ps.schema_name FROM ambit_sys.postgrest_schemas ps
                UNION
                SELECT 'public'::name AS schema_name
            ) s
            JOIN pg_catalog.pg_namespace n ON n.nspname = s.schema_name
        LOOP
            IF pg_catalog.to_regprocedure(pg_catalog.format('%I.run_action(text, jsonb)', v_schema)) IS NOT NULL THEN
                EXECUTE pg_catalog.format('GRANT USAGE ON SCHEMA %I TO %I', v_schema, v_role);
                EXECUTE pg_catalog.format('GRANT EXECUTE ON FUNCTION %I.run_action(text, jsonb) TO %I', v_schema, v_role);
            END IF;

            IF pg_catalog.to_regprocedure(pg_catalog.format('%I.can_batch(text[], text[])', v_schema)) IS NOT NULL THEN
                EXECUTE pg_catalog.format('GRANT USAGE ON SCHEMA %I TO %I', v_schema, v_role);
                EXECUTE pg_catalog.format('GRANT EXECUTE ON FUNCTION %I.can_batch(text[], text[]) TO %I', v_schema, v_role);
            END IF;
        END LOOP;
    END LOOP;
END;
$$;

CREATE OR REPLACE FUNCTION ambit.register_db_role(
    p_pg_role                   name,
    p_mode                      text,
    p_principal_id              text DEFAULT NULL,
    p_allowed_scope_resource_id text DEFAULT NULL
)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
BEGIN
    INSERT INTO ambit.db_roles (pg_role, mode, principal_id, allowed_scope_resource_id)
    VALUES (p_pg_role::text, p_mode, p_principal_id, p_allowed_scope_resource_id)
    ON CONFLICT (pg_role) DO UPDATE
    SET mode                      = EXCLUDED.mode,
        principal_id              = EXCLUDED.principal_id,
        allowed_scope_resource_id = EXCLUDED.allowed_scope_resource_id;

    IF p_mode = 'delegate' THEN
        PERFORM ambit.sync_delegate_grants(p_pg_role);
    END IF;
END;
$$;

CREATE OR REPLACE FUNCTION ambit.enable_postgrest(
    p_schema name DEFAULT 'public'
)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
BEGIN
    IF p_schema IS NULL OR p_schema IN ('ambit', 'ambit_sys', 'pg_catalog', 'information_schema') THEN
        RAISE EXCEPTION 'ambit.enable_postgrest(): cannot install PostgREST wrappers in internal schema "%"', COALESCE(p_schema::text, 'NULL')
            USING ERRCODE = '42501';
    END IF;

    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_namespace WHERE nspname = p_schema) THEN
        RAISE EXCEPTION 'ambit.enable_postgrest(): schema "%" does not exist', p_schema
            USING ERRCODE = '3F000';
    END IF;

    EXECUTE pg_catalog.format(
        'CREATE OR REPLACE FUNCTION %I.run_action(action_key text, payload jsonb DEFAULT ''{}''::jsonb) '
        'RETURNS jsonb '
        'LANGUAGE sql '
        'VOLATILE '
        'SECURITY INVOKER '
        'SET search_path = pg_catalog, ambit, %I '
        'AS $fn$ SELECT ambit.run(action_key, payload); $fn$',
        p_schema, p_schema
    );

    EXECUTE pg_catalog.format(
        'CREATE OR REPLACE FUNCTION %I.can_batch(permissions text[], resource_ids text[]) '
        'RETURNS TABLE (permission text, resource_id text, allowed boolean) '
        'LANGUAGE sql '
        'STABLE '
        'SECURITY INVOKER '
        'SET search_path = pg_catalog, ambit '
        'AS $fn$ SELECT permission, resource_id, allowed FROM ambit.can_batch(permissions, resource_ids); $fn$',
        p_schema
    );

    EXECUTE pg_catalog.format('REVOKE ALL ON FUNCTION %I.run_action(text, jsonb) FROM PUBLIC', p_schema);
    EXECUTE pg_catalog.format('REVOKE ALL ON FUNCTION %I.can_batch(text[], text[]) FROM PUBLIC', p_schema);

    INSERT INTO ambit_sys.postgrest_schemas (schema_name)
    VALUES (p_schema)
    ON CONFLICT (schema_name) DO NOTHING;

    PERFORM ambit.sync_delegate_grants();
END;
$$;

-- 6. Extend ambit.protect_table with p_created_by_column & p_grant_delegates
DROP FUNCTION ambit.protect_table(regclass, text, text, text, text, text, text, boolean, text, regclass, jsonb, text, text);

CREATE FUNCTION ambit.protect_table(
    p_table                     regclass,
    p_resource_type             text,
    p_select_permission         text,
    p_insert_permission         text     DEFAULT NULL,
    p_delete_permission         text     DEFAULT NULL,
    p_update_default_permission text     DEFAULT NULL,
    p_resource_column           text     DEFAULT 'resource_id',
    p_owns_resource             boolean  DEFAULT true,
    p_parent_column             text     DEFAULT NULL,
    p_parent_table              regclass DEFAULT NULL,
    p_column_policies           jsonb    DEFAULT NULL,
    p_creator_role              text     DEFAULT NULL,
    p_owner_column              text     DEFAULT NULL,
    p_created_by_column         text     DEFAULT NULL,
    p_grant_delegates           boolean  DEFAULT true
)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_tbl         text := p_table::text;
    v_item        jsonb;
    v_action_keys text[];
BEGIN
    INSERT INTO ambit.table_policies (
        table_regclass, resource_column, resource_type, owns_resource,
        parent_column, parent_table, select_permission, insert_permission,
        delete_permission, update_default_permission, creator_role_key,
        owner_column, created_by_column
    ) VALUES (
        p_table, p_resource_column, p_resource_type,
        CASE WHEN p_owner_column IS NOT NULL THEN false ELSE p_owns_resource END,
        p_parent_column, p_parent_table, p_select_permission, p_insert_permission,
        p_delete_permission, p_update_default_permission, p_creator_role,
        p_owner_column, NULLIF(p_created_by_column, '')
    )
    ON CONFLICT (table_regclass) DO UPDATE
    SET resource_column           = EXCLUDED.resource_column,
        resource_type             = EXCLUDED.resource_type,
        owns_resource             = EXCLUDED.owns_resource,
        parent_column             = EXCLUDED.parent_column,
        parent_table              = EXCLUDED.parent_table,
        select_permission         = EXCLUDED.select_permission,
        insert_permission         = EXCLUDED.insert_permission,
        delete_permission         = EXCLUDED.delete_permission,
        update_default_permission = EXCLUDED.update_default_permission,
        creator_role_key          = EXCLUDED.creator_role_key,
        owner_column              = EXCLUDED.owner_column,
        created_by_column         = EXCLUDED.created_by_column;

    IF p_column_policies IS NOT NULL THEN
        FOR v_item IN SELECT * FROM pg_catalog.jsonb_array_elements(p_column_policies)
        LOOP
            v_action_keys := NULL;
            IF v_item ? 'action_keys' AND jsonb_typeof(v_item->'action_keys') = 'array' THEN
                SELECT pg_catalog.array_agg(elem)
                INTO v_action_keys
                FROM pg_catalog.jsonb_array_elements_text(v_item->'action_keys') AS elem;
            END IF;

            PERFORM ambit.set_column_policy(
                p_table,
                v_item->>'column_name',
                COALESCE(v_item->>'mode', 'permission'),
                v_item->>'update_permission',
                v_item->>'action_key',
                v_action_keys
            );
        END LOOP;
    END IF;

    -- Enable & Force Row Level Security unconditionally
    EXECUTE pg_catalog.format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY', v_tbl);
    EXECUTE pg_catalog.format('ALTER TABLE %s FORCE ROW LEVEL SECURITY', v_tbl);

    -- Idempotently recreate RLS policies
    EXECUTE pg_catalog.format('DROP POLICY IF EXISTS ambit_select ON %s', v_tbl);
    EXECUTE pg_catalog.format('DROP POLICY IF EXISTS ambit_insert ON %s', v_tbl);
    EXECUTE pg_catalog.format('DROP POLICY IF EXISTS ambit_update ON %s', v_tbl);
    EXECUTE pg_catalog.format('DROP POLICY IF EXISTS ambit_delete ON %s', v_tbl);

    IF p_owner_column IS NOT NULL THEN
        EXECUTE pg_catalog.format(
            'CREATE POLICY ambit_select ON %s FOR SELECT USING (ambit.is_owner(%I))',
            v_tbl, p_owner_column
        );
        EXECUTE pg_catalog.format(
            'CREATE POLICY ambit_insert ON %s FOR INSERT WITH CHECK (ambit.is_owner(%I))',
            v_tbl, p_owner_column
        );
        EXECUTE pg_catalog.format(
            'CREATE POLICY ambit_update ON %s FOR UPDATE USING (ambit.is_owner(%I)) WITH CHECK (ambit.is_owner(%I))',
            v_tbl, p_owner_column, p_owner_column
        );
        EXECUTE pg_catalog.format(
            'CREATE POLICY ambit_delete ON %s FOR DELETE USING (ambit.is_owner(%I))',
            v_tbl, p_owner_column
        );
    ELSE
        EXECUTE pg_catalog.format(
            'CREATE POLICY ambit_select ON %s FOR SELECT USING (ambit.accessible(%I, %L))',
            v_tbl, p_resource_column, p_select_permission
        );
        EXECUTE pg_catalog.format(
            'CREATE POLICY ambit_insert ON %s FOR INSERT WITH CHECK (true)',
            v_tbl
        );
        EXECUTE pg_catalog.format(
            'CREATE POLICY ambit_update ON %s FOR UPDATE USING (ambit.accessible(%I, %L)) WITH CHECK (true)',
            v_tbl, p_resource_column, p_select_permission
        );
        EXECUTE pg_catalog.format(
            'CREATE POLICY ambit_delete ON %s FOR DELETE USING (ambit.accessible(%I, %L))',
            v_tbl, p_resource_column, p_select_permission
        );
    END IF;

    -- Idempotently attach BEFORE triggers (prefixed a_ so they fire before key triggers)
    -- and AFTER DELETE cleanup trigger (prefixed z_ so it fires after RI_ConstraintTrigger cascades)
    EXECUTE pg_catalog.format('DROP TRIGGER IF EXISTS a_ambit_enforce_insert ON %s', v_tbl);
    EXECUTE pg_catalog.format('DROP TRIGGER IF EXISTS a_ambit_enforce_update ON %s', v_tbl);
    EXECUTE pg_catalog.format('DROP TRIGGER IF EXISTS a_ambit_enforce_delete ON %s', v_tbl);
    EXECUTE pg_catalog.format('DROP TRIGGER IF EXISTS z_ambit_cleanup_delete ON %s', v_tbl);

    EXECUTE pg_catalog.format(
        'CREATE TRIGGER a_ambit_enforce_insert BEFORE INSERT ON %s FOR EACH ROW EXECUTE FUNCTION ambit_sys.enforce_insert()',
        v_tbl
    );
    EXECUTE pg_catalog.format(
        'CREATE TRIGGER a_ambit_enforce_update BEFORE UPDATE ON %s FOR EACH ROW EXECUTE FUNCTION ambit_sys.enforce_update()',
        v_tbl
    );
    EXECUTE pg_catalog.format(
        'CREATE TRIGGER a_ambit_enforce_delete BEFORE DELETE ON %s FOR EACH ROW EXECUTE FUNCTION ambit_sys.enforce_delete()',
        v_tbl
    );
    IF p_owner_column IS NULL AND p_owns_resource THEN
        EXECUTE pg_catalog.format(
            'CREATE TRIGGER z_ambit_cleanup_delete AFTER DELETE ON %s FOR EACH ROW EXECUTE FUNCTION ambit_sys.enforce_delete_after()',
            v_tbl
        );
    END IF;

    IF COALESCE(p_grant_delegates, true) THEN
        PERFORM ambit.grant_delegate_access(p_table);
    END IF;

    UPDATE ambit_sys.state SET policy_version = policy_version + 1;
END;
$$;

-- 7. Strict least-privilege function ACLs (explicitly revoke PUBLIC on all new/recreated functions)
REVOKE ALL ON FUNCTION ambit.can_batch(text[], text[]) FROM PUBLIC;
REVOKE ALL ON FUNCTION ambit.action_grant(text, text, text, timestamptz, timestamptz, text) FROM PUBLIC;
REVOKE ALL ON FUNCTION ambit.define_resource_type(text, text[]) FROM PUBLIC;
REVOKE ALL ON FUNCTION ambit.define_role(text, text[], text) FROM PUBLIC;
REVOKE ALL ON FUNCTION ambit.set_column_policy(regclass, text, text, text[]) FROM PUBLIC;
REVOKE ALL ON FUNCTION ambit.set_immutable_columns(regclass, text[]) FROM PUBLIC;
REVOKE ALL ON FUNCTION ambit.set_action_only_columns(regclass, text[], text[], text) FROM PUBLIC;
REVOKE ALL ON FUNCTION ambit.grant_delegate_access(regclass, name) FROM PUBLIC;
REVOKE ALL ON FUNCTION ambit.sync_delegate_grants(name) FROM PUBLIC;
REVOKE ALL ON FUNCTION ambit.register_db_role(name, text, text, text) FROM PUBLIC;
REVOKE ALL ON FUNCTION ambit.enable_postgrest(name) FROM PUBLIC;
REVOKE ALL ON FUNCTION ambit.protect_table(regclass, text, text, text, text, text, text, boolean, text, regclass, jsonb, text, text, text, boolean) FROM PUBLIC;

-- Runtime functions explicitly granted to PUBLIC (both fail closed internally!)
GRANT EXECUTE ON FUNCTION ambit.can_batch(text[], text[]) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_grant(text, text, text, timestamptz, timestamptz, text) TO PUBLIC;
