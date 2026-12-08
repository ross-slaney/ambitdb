-- pg_ambit 1.2 extension installation script
-- Schemas: ambit (public API & catalog) and ambit_sys (internal engine state)

CREATE SCHEMA ambit;
CREATE SCHEMA ambit_sys;

-- ============================================================================
-- Internal Engine State (ambit_sys)
-- ============================================================================
CREATE TABLE ambit_sys.state (
    id             integer PRIMARY KEY DEFAULT 1 CHECK (id = 1),
    tree_version   bigint  NOT NULL DEFAULT 1,
    policy_version bigint  NOT NULL DEFAULT 1
);
INSERT INTO ambit_sys.state (id, tree_version, policy_version) VALUES (1, 1, 1);

CREATE TABLE ambit_sys.sort_indexes (
    index_name      text     PRIMARY KEY,
    table_regclass  regclass NOT NULL,
    key_column      text     NOT NULL,
    resource_column text     NOT NULL,
    sort_expr       text     NOT NULL,
    tie_column      text     NOT NULL
);

CREATE TABLE ambit_sys.postgrest_schemas (
    schema_name name PRIMARY KEY
);

-- ============================================================================
-- Authorization Catalog Tables (ambit)
-- ============================================================================
CREATE TABLE ambit.db_roles (
    pg_role                   text PRIMARY KEY,
    mode                      text NOT NULL CHECK (mode IN ('admin', 'direct', 'delegate')),
    principal_id              text NULL,
    allowed_scope_resource_id text NULL
);

INSERT INTO ambit.db_roles (pg_role, mode, principal_id, allowed_scope_resource_id)
VALUES ('postgres', 'admin', NULL, NULL)
ON CONFLICT (pg_role) DO NOTHING;

CREATE TABLE ambit.resource_types (
    id              text   PRIMARY KEY,
    allowed_parents text[] NOT NULL DEFAULT '{}'
);

CREATE TABLE ambit.resources (
    id            text    PRIMARY KEY,
    parent_id     text    NULL REFERENCES ambit.resources(id),
    resource_type text    NOT NULL REFERENCES ambit.resource_types(id),
    name          text    NOT NULL DEFAULT '',
    is_active     boolean NOT NULL DEFAULT true,
    tin           bigint  NOT NULL,
    tout          bigint  NOT NULL
);

CREATE INDEX ambit_resources_parent_idx ON ambit.resources (parent_id, tout DESC);
CREATE INDEX ambit_resources_tin_tout_idx ON ambit.resources (tin, tout);
CREATE INDEX ambit_resources_inactive_tin_idx ON ambit.resources (tin, tout) WHERE NOT is_active;

CREATE TABLE ambit.principals (
    id             text    PRIMARY KEY,
    principal_type text    NOT NULL CHECK (principal_type IN ('user', 'group', 'service_account', 'agent')),
    display_name   text    NOT NULL DEFAULT '',
    is_active      boolean NOT NULL DEFAULT true
);

CREATE TABLE ambit.group_members (
    group_id  text NOT NULL REFERENCES ambit.principals(id) ON DELETE CASCADE,
    member_id text NOT NULL REFERENCES ambit.principals(id) ON DELETE CASCADE,
    PRIMARY KEY (group_id, member_id)
);

CREATE INDEX ambit_group_members_member_idx ON ambit.group_members (member_id, group_id);

CREATE TABLE ambit.roles (
    id   text PRIMARY KEY,
    name text NOT NULL DEFAULT ''
);

CREATE TABLE ambit.permissions (
    id            text PRIMARY KEY,
    resource_type text NULL
);

CREATE TABLE ambit.role_permissions (
    role_id       text NOT NULL REFERENCES ambit.roles(id) ON DELETE CASCADE,
    permission_id text NOT NULL REFERENCES ambit.permissions(id) ON DELETE CASCADE,
    PRIMARY KEY (role_id, permission_id)
);

CREATE INDEX ambit_role_permissions_perm_idx ON ambit.role_permissions (permission_id, role_id);

CREATE TABLE ambit.grants (
    id          text        PRIMARY KEY DEFAULT gen_random_uuid()::text,
    subject_id  text        NOT NULL REFERENCES ambit.principals(id) ON DELETE CASCADE,
    role_id     text        NOT NULL REFERENCES ambit.roles(id) ON DELETE CASCADE,
    resource_id text        NOT NULL REFERENCES ambit.resources(id) ON DELETE CASCADE,
    valid_from  timestamptz NULL,
    valid_until timestamptz NULL
);

CREATE INDEX ambit_grants_subject_idx ON ambit.grants (subject_id, role_id, resource_id);
CREATE INDEX ambit_grants_resource_idx ON ambit.grants (resource_id, subject_id, role_id);

CREATE TABLE ambit.table_policies (
    table_regclass            regclass PRIMARY KEY,
    resource_column           text     NOT NULL DEFAULT 'resource_id',
    resource_type             text     NOT NULL,
    owns_resource             boolean  NOT NULL DEFAULT true,
    parent_column             text     NULL,
    parent_table              regclass NULL,
    select_permission         text     NOT NULL,
    insert_permission         text     NULL,
    delete_permission         text     NULL,
    update_default_permission text     NULL,
    creator_role_key          text     NULL,
    owner_column              text     NULL,
    created_by_column         text     NULL
);

CREATE TABLE ambit.column_policies (
    table_regclass    regclass NOT NULL,
    column_name       text     NOT NULL,
    update_permission text     NULL,
    mode              text     NOT NULL DEFAULT 'permission'
                               CHECK (mode IN ('permission', 'immutable', 'action_only')),
    action_key        text     NULL,
    action_keys       text[]   NULL,
    PRIMARY KEY (table_regclass, column_name)
);

CREATE TABLE ambit.actions (
    action_key          text    PRIMARY KEY,
    required_permission text    NOT NULL,
    handler_sql         text    NOT NULL,
    allowed_grant_roles text[]  NULL,
    allow_catalog_ops   boolean NOT NULL DEFAULT false
);

-- ============================================================================
-- Tamper-Proof Principal & Permission C Functions
-- ============================================================================
CREATE FUNCTION ambit.set_principal(p_principal_id text)
RETURNS void
AS 'MODULE_PATHNAME', 'ambit_set_principal'
LANGUAGE C VOLATILE STRICT;

CREATE FUNCTION ambit.current_principal()
RETURNS text
AS 'MODULE_PATHNAME', 'ambit_current_principal'
LANGUAGE C STABLE;

CREATE FUNCTION ambit.is_owner(p_owner_principal text)
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_is_owner'
LANGUAGE C STABLE;

CREATE FUNCTION ambit.postgrest_pre_request()
RETURNS void
LANGUAGE plpgsql
SECURITY INVOKER
SET search_path = pg_catalog, ambit
AS $$
DECLARE
    v_claims_raw text;
    v_sub        text;
BEGIN
    v_claims_raw := pg_catalog.current_setting('request.jwt.claims', true);
    IF v_claims_raw IS NULL OR v_claims_raw = '' THEN
        RETURN;
    END IF;
    v_sub := (v_claims_raw::jsonb) ->> 'sub';
    IF v_sub IS NOT NULL AND v_sub <> '' THEN
        PERFORM ambit.set_principal(v_sub);
    END IF;
END;
$$;

CREATE FUNCTION ambit.create_resource(
    p_id            text,
    p_parent_id     text,
    p_resource_type text,
    p_name          text DEFAULT ''
)
RETURNS text
AS 'MODULE_PATHNAME', 'ambit_create_resource'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit.rebuild_euler_tree()
RETURNS void
AS 'MODULE_PATHNAME', 'ambit_rebuild_euler_tree'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit.can(
    p_principal_id  text,
    p_permission_id text,
    p_resource_id   text
)
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_can'
LANGUAGE C STABLE;

CREATE FUNCTION ambit.can(
    p_permission_key text,
    p_resource_id    text
)
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_can_self'
LANGUAGE C STABLE;

CREATE FUNCTION ambit.can_batch(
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

CREATE FUNCTION ambit.accessible(
    p_resource_id   text,
    p_permission_id text
)
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_accessible'
LANGUAGE C STABLE;

CREATE FUNCTION ambit.run(
    p_action_key text,
    p_payload    jsonb DEFAULT '{}'::jsonb
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_run'
LANGUAGE C VOLATILE;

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

CREATE FUNCTION ambit.action_revoke(
    p_resource_id      text,
    p_target_principal text,
    p_role_key         text DEFAULT NULL
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_revoke'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit.action_list_grants(
    p_resource_id text
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_list_grants'
LANGUAGE C STABLE;

CREATE FUNCTION ambit.action_create_resource(
    p_resource_id   text,
    p_resource_type text,
    p_parent_id     text,
    p_display_name  text DEFAULT NULL
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_create_resource'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit.action_move_resource(
    p_resource_id   text,
    p_new_parent_id text
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_move_resource'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit.action_set_resource_active(
    p_resource_id text,
    p_is_active   boolean
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_set_resource_active'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit.action_update_resource_name(
    p_resource_id text,
    p_name        text
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_update_resource_name'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit.action_upsert_principal(
    p_principal_id text,
    p_kind         text,
    p_display_name text    DEFAULT NULL,
    p_is_active    boolean DEFAULT true
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_upsert_principal'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit.action_add_group_member(
    p_group_id  text,
    p_member_id text
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_add_group_member'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit.action_remove_group_member(
    p_group_id  text,
    p_member_id text
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_remove_group_member'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit.action_upsert_role(
    p_role_key        text,
    p_permission_keys text[],
    p_display_name    text DEFAULT NULL
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_upsert_role'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit.action_delete_role(
    p_role_key text
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_delete_role'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit.action_query_grants(
    p_resource_ids text[] DEFAULT NULL,
    p_subject_ids  text[] DEFAULT NULL,
    p_role_keys    text[] DEFAULT NULL
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_query_grants'
LANGUAGE C STABLE;

CREATE FUNCTION ambit.action_list_group_members(
    p_group_ids  text[] DEFAULT NULL,
    p_member_ids text[] DEFAULT NULL
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_list_group_members'
LANGUAGE C STABLE;

CREATE FUNCTION ambit.action_list_principals(
    p_principal_ids text[] DEFAULT NULL,
    p_kind          text   DEFAULT NULL
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_list_principals'
LANGUAGE C STABLE;

CREATE FUNCTION ambit.action_list_roles(
    p_role_keys text[] DEFAULT NULL
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_list_roles'
LANGUAGE C STABLE;

CREATE FUNCTION ambit.action_list_resources(
    p_resource_ids  text[] DEFAULT NULL,
    p_parent_id     text   DEFAULT NULL,
    p_resource_type text   DEFAULT NULL
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_list_resources'
LANGUAGE C STABLE;

CREATE FUNCTION ambit.action_get_subtree_resource_ids(
    p_root_resource_id text
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_get_subtree_resource_ids'
LANGUAGE C STABLE;

CREATE FUNCTION ambit.action_revoke_grants(
    p_resource_ids text[] DEFAULT NULL,
    p_subject_ids  text[] DEFAULT NULL,
    p_role_keys    text[] DEFAULT NULL
)
RETURNS jsonb
AS 'MODULE_PATHNAME', 'ambit_action_revoke_grants'
LANGUAGE C VOLATILE;

-- ============================================================================
-- Resource Tree Maintenance Trigger
-- ============================================================================
CREATE FUNCTION ambit_sys.resources_after_trigger()
RETURNS trigger
AS 'MODULE_PATHNAME', 'ambit_resources_trigger'
LANGUAGE C;

CREATE TRIGGER ambit_resources_maintain_tree
    AFTER UPDATE OF parent_id, is_active ON ambit.resources
    FOR EACH ROW
    EXECUTE FUNCTION ambit_sys.resources_after_trigger();

-- ============================================================================
-- Row, Verb, and Column Policy Enforcement Trigger Functions
-- ============================================================================
CREATE FUNCTION ambit_sys.enforce_insert()
RETURNS trigger
AS 'MODULE_PATHNAME', 'ambit_enforce_insert'
LANGUAGE C;

CREATE FUNCTION ambit_sys.enforce_update()
RETURNS trigger
AS 'MODULE_PATHNAME', 'ambit_enforce_update'
LANGUAGE C;

CREATE FUNCTION ambit_sys.enforce_delete()
RETURNS trigger
AS 'MODULE_PATHNAME', 'ambit_enforce_delete'
LANGUAGE C;

CREATE FUNCTION ambit_sys.enforce_delete_after()
RETURNS trigger
AS 'MODULE_PATHNAME', 'ambit_enforce_delete_after'
LANGUAGE C;

-- ============================================================================
-- Subtree-Aware GiST Types, Operators & Operator Class (ambit_key_ops)
-- ============================================================================
CREATE TYPE ambit.ambit_key;
CREATE TYPE ambit.ambit_query;

CREATE FUNCTION ambit_sys.ambit_key_in(cstring)
RETURNS ambit.ambit_key
AS 'MODULE_PATHNAME', 'ambit_key_in'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.ambit_key_out(ambit.ambit_key)
RETURNS cstring
AS 'MODULE_PATHNAME', 'ambit_key_out'
LANGUAGE C IMMUTABLE STRICT;

CREATE TYPE ambit.ambit_key (
    INPUT          = ambit_sys.ambit_key_in,
    OUTPUT         = ambit_sys.ambit_key_out,
    INTERNALLENGTH = VARIABLE,
    ALIGNMENT      = double,
    STORAGE        = extended
);

CREATE FUNCTION ambit_sys.ambit_query_in(cstring)
RETURNS ambit.ambit_query
AS 'MODULE_PATHNAME', 'ambit_query_in'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.ambit_query_out(ambit.ambit_query)
RETURNS cstring
AS 'MODULE_PATHNAME', 'ambit_query_out'
LANGUAGE C IMMUTABLE STRICT;

CREATE TYPE ambit.ambit_query (
    INPUT          = ambit_sys.ambit_query_in,
    OUTPUT         = ambit_sys.ambit_query_out,
    INTERNALLENGTH = VARIABLE,
    ALIGNMENT      = double,
    STORAGE        = extended
);

CREATE FUNCTION ambit.make_key(
    p_sort_val    double precision,
    p_tie_key     bigint,
    p_resource_id text
)
RETURNS ambit.ambit_key
AS 'MODULE_PATHNAME', 'ambit_make_key'
LANGUAGE C STABLE STRICT;

CREATE FUNCTION ambit_sys.pack_key(
    p_sort_val double precision,
    p_tie_key  bigint,
    p_tin      bigint,
    p_anc_tins bigint[]
)
RETURNS ambit.ambit_key
AS 'MODULE_PATHNAME', 'ambit_pack_key'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.is_refreshing_keys()
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_is_refreshing_keys_sql'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit.auth_query(
    p_permission text,
    p_cursor_val double precision DEFAULT NULL,
    p_cursor_id  bigint           DEFAULT NULL,
    p_descending boolean          DEFAULT false
)
RETURNS ambit.ambit_query
AS 'MODULE_PATHNAME', 'ambit_auth_query'
LANGUAGE C STABLE;

CREATE FUNCTION ambit_sys.key_matches_query(ambit.ambit_key, ambit.ambit_query)
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_key_matches_query'
LANGUAGE C IMMUTABLE STRICT LEAKPROOF;

CREATE FUNCTION ambit_sys.key_distance_query(ambit.ambit_key, ambit.ambit_query)
RETURNS double precision
AS 'MODULE_PATHNAME', 'ambit_key_distance_query'
LANGUAGE C IMMUTABLE STRICT LEAKPROOF;

CREATE FUNCTION ambit_sys.key_matches_restrict(internal, oid, internal, integer)
RETURNS double precision
AS 'MODULE_PATHNAME', 'ambit_key_matches_restrict'
LANGUAGE C STABLE STRICT;

CREATE OPERATOR public.@> (
    LEFTARG    = ambit.ambit_key,
    RIGHTARG   = ambit.ambit_query,
    FUNCTION   = ambit_sys.key_matches_query,
    RESTRICT   = ambit_sys.key_matches_restrict,
    JOIN       = contjoinsel
);

CREATE OPERATOR public.<-> (
    LEFTARG    = ambit.ambit_key,
    RIGHTARG   = ambit.ambit_query,
    FUNCTION   = ambit_sys.key_distance_query
);

CREATE FUNCTION ambit_sys.gist_consistent(internal, ambit.ambit_query, smallint, oid, internal)
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_gist_consistent'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.gist_union(internal, internal)
RETURNS ambit.ambit_key
AS 'MODULE_PATHNAME', 'ambit_gist_union'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.gist_compress(internal)
RETURNS internal
AS 'MODULE_PATHNAME', 'ambit_gist_compress'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.gist_penalty(internal, internal, internal)
RETURNS internal
AS 'MODULE_PATHNAME', 'ambit_gist_penalty'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.gist_picksplit(internal, internal)
RETURNS internal
AS 'MODULE_PATHNAME', 'ambit_gist_picksplit'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.gist_same(ambit.ambit_key, ambit.ambit_key, internal)
RETURNS internal
AS 'MODULE_PATHNAME', 'ambit_gist_same'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.gist_distance(internal, ambit.ambit_query, smallint, oid, internal)
RETURNS double precision
AS 'MODULE_PATHNAME', 'ambit_gist_distance'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.gist_sortsupport(internal)
RETURNS void
AS 'MODULE_PATHNAME', 'ambit_gist_sortsupport'
LANGUAGE C IMMUTABLE STRICT;

CREATE OPERATOR CLASS ambit.ambit_key_ops
    DEFAULT FOR TYPE ambit.ambit_key USING gist AS
    OPERATOR 1 public.@> (ambit.ambit_key, ambit.ambit_query),
    OPERATOR 2 public.<-> (ambit.ambit_key, ambit.ambit_query) FOR ORDER BY pg_catalog.float_ops,
    FUNCTION 1 ambit_sys.gist_consistent(internal, ambit.ambit_query, smallint, oid, internal),
    FUNCTION 2 ambit_sys.gist_union(internal, internal),
    FUNCTION 3 ambit_sys.gist_compress(internal),
    FUNCTION 5 ambit_sys.gist_penalty(internal, internal, internal),
    FUNCTION 6 ambit_sys.gist_picksplit(internal, internal),
    FUNCTION 7 ambit_sys.gist_same(ambit.ambit_key, ambit.ambit_key, internal),
    FUNCTION 8 ambit_sys.gist_distance(internal, ambit.ambit_query, smallint, oid, internal),
    FUNCTION 11 ambit_sys.gist_sortsupport(internal);

-- ============================================================================
-- Declarative Catalog, Delegate Grants, PostgREST, Table Protection & Sort Index Helpers
-- ============================================================================
CREATE FUNCTION ambit.define_resource_type(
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

CREATE FUNCTION ambit.define_role(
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

CREATE FUNCTION ambit.set_column_policy(
    p_table             regclass,
    p_column_name       text,
    p_mode              text   DEFAULT 'permission',
    p_update_permission text   DEFAULT NULL,
    p_action_key        text   DEFAULT NULL,
    p_action_keys       text[] DEFAULT NULL
)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
BEGIN
    INSERT INTO ambit.column_policies (
        table_regclass, column_name, mode, update_permission, action_key, action_keys
    ) VALUES (
        p_table, p_column_name, p_mode, p_update_permission, p_action_key, p_action_keys
    )
    ON CONFLICT (table_regclass, column_name) DO UPDATE
    SET mode              = EXCLUDED.mode,
        update_permission = EXCLUDED.update_permission,
        action_key        = EXCLUDED.action_key,
        action_keys       = EXCLUDED.action_keys;

    UPDATE ambit_sys.state SET policy_version = policy_version + 1;
END;
$$;

-- Positional 4-arg convenience overload (unnamed params so named calls like p_action_keys => remain unambiguous)
CREATE FUNCTION ambit.set_column_policy(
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

CREATE FUNCTION ambit.set_immutable_columns(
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

CREATE FUNCTION ambit.set_action_only_columns(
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

CREATE FUNCTION ambit.grant_delegate_access(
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

CREATE FUNCTION ambit.sync_delegate_grants(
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

CREATE FUNCTION ambit.register_db_role(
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

CREATE FUNCTION ambit.enable_postgrest(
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

CREATE FUNCTION ambit.register_action(
    p_action_key          text,
    p_required_permission text,
    p_handler_sql         text,
    p_allowed_grant_roles text[]  DEFAULT NULL,
    p_allow_catalog_ops   boolean DEFAULT false
)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
BEGIN
    INSERT INTO ambit.actions (
        action_key, required_permission, handler_sql, allowed_grant_roles, allow_catalog_ops
    ) VALUES (
        p_action_key, p_required_permission, p_handler_sql, p_allowed_grant_roles, COALESCE(p_allow_catalog_ops, false)
    )
    ON CONFLICT (action_key) DO UPDATE
    SET required_permission = EXCLUDED.required_permission,
        handler_sql         = EXCLUDED.handler_sql,
        allowed_grant_roles = EXCLUDED.allowed_grant_roles,
        allow_catalog_ops   = EXCLUDED.allow_catalog_ops;

    UPDATE ambit_sys.state SET policy_version = policy_version + 1;
END;
$$;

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

CREATE FUNCTION ambit.create_sort_index(
    p_table      regclass,
    p_index_name text,
    p_sort_expr  text,
    p_tie_col    text DEFAULT 'id'
)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_tbl      text := p_table::text;
    v_schema   text;
    v_res_col  text := 'resource_id';
    v_key_col  text := '_ambit_k_' || p_index_name;
    v_safe_idx text := pg_catalog.regexp_replace(p_index_name, '[^a-zA-Z0-9_]', '_', 'g');
    v_fn_ident text := 'maint_key_' || p_table::oid::text || '_' || v_safe_idx;
    v_trig     text := 'z_ambit_key_' || p_index_name;
    v_is_ident boolean;
BEGIN
    SELECT n.nspname
    INTO v_schema
    FROM pg_catalog.pg_class c
    JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
    WHERE c.oid = p_table;

    SELECT COALESCE(tp.resource_column, 'resource_id')
    INTO v_res_col
    FROM ambit.table_policies tp
    WHERE tp.table_regclass = p_table;

    IF v_res_col IS NULL THEN
        v_res_col := 'resource_id';
    END IF;

    -- Add internal key column
    EXECUTE pg_catalog.format('ALTER TABLE %s ADD COLUMN IF NOT EXISTS %I ambit.ambit_key', v_tbl, v_key_col);

    -- Bulk populate key column using single recursive CTE + fast zero-SPI pack_key()
    EXECUTE pg_catalog.format(
        'WITH RECURSIVE _ambit_tree(_res_id, _tin, _anc_tins) AS ( '
        '  SELECT r.id, r.tin, ARRAY[r.tin] '
        '  FROM ambit.resources r WHERE r.parent_id IS NULL '
        '  UNION ALL '
        '  SELECT c.id, c.tin, (ARRAY[c.tin] || t._anc_tins)[1:16] '
        '  FROM ambit.resources c '
        '  JOIN _ambit_tree t ON c.parent_id = t._res_id '
        ') '
        'UPDATE %s AS tbl '
        'SET %I = ambit_sys.pack_key((%s)::double precision, (tbl.%I)::bigint, _ambit_tree._tin, _ambit_tree._anc_tins) '
        'FROM _ambit_tree '
        'WHERE _ambit_tree._res_id = tbl.%I',
        v_tbl, v_key_col, p_sort_expr, p_tie_col, v_res_col
    );

    -- Create hardened SECURITY DEFINER maintenance trigger (pinned search_path, %I identifier)
    v_is_ident := (p_sort_expr ~ '^[a-zA-Z_][a-zA-Z0-9_]*$');

    IF v_is_ident THEN
        EXECUTE pg_catalog.format(
            'CREATE OR REPLACE FUNCTION ambit_sys.%I() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$ '
            'BEGIN '
            '  IF ambit_sys.is_refreshing_keys() THEN '
            '    RETURN NEW; '
            '  END IF; '
            '  IF TG_OP = ''UPDATE'' AND NOT (NEW.%I IS DISTINCT FROM OLD.%I OR NEW.%I IS DISTINCT FROM OLD.%I OR NEW.%I IS DISTINCT FROM OLD.%I) THEN '
            '    RETURN NEW; '
            '  END IF; '
            '  IF NEW.%I IS NOT NULL THEN '
            '    NEW.%I := ambit.make_key((NEW.%I)::double precision, (NEW.%I)::bigint, NEW.%I); '
            '  END IF; '
            '  RETURN NEW; '
            'END; $fn$',
            v_fn_ident,
            p_sort_expr, p_sort_expr, p_tie_col, p_tie_col, v_res_col, v_res_col,
            v_res_col, v_key_col, p_sort_expr, p_tie_col, v_res_col
        );
    ELSE
        EXECUTE pg_catalog.format(
            'CREATE OR REPLACE FUNCTION ambit_sys.%I() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$ '
            'DECLARE v_sort double precision; '
            'BEGIN '
            '  IF ambit_sys.is_refreshing_keys() THEN '
            '    RETURN NEW; '
            '  END IF; '
            '  IF NEW.%I IS NOT NULL THEN '
            '    EXECUTE %L INTO v_sort USING NEW; '
            '    NEW.%I := ambit.make_key(v_sort, (NEW.%I)::bigint, NEW.%I); '
            '  END IF; '
            '  RETURN NEW; '
            'END; $fn$',
            v_fn_ident, v_res_col,
            pg_catalog.format('SELECT (%s)::double precision FROM (SELECT ($1).*) _r', p_sort_expr),
            v_key_col, p_tie_col, v_res_col
        );
    END IF;

    EXECUTE pg_catalog.format('REVOKE ALL ON FUNCTION ambit_sys.%I() FROM PUBLIC', v_fn_ident);
    EXECUTE pg_catalog.format('DROP TRIGGER IF EXISTS %I ON %s', v_trig, v_tbl);
    EXECUTE pg_catalog.format(
        'CREATE TRIGGER %I BEFORE INSERT OR UPDATE ON %s FOR EACH ROW EXECUTE FUNCTION ambit_sys.%I()',
        v_trig, v_tbl, v_fn_ident
    );

    -- Build native GiST index (schema-qualified DROP INDEX)
    EXECUTE pg_catalog.format('DROP INDEX IF EXISTS %I.%I', v_schema, p_index_name);
    EXECUTE pg_catalog.format(
        'CREATE INDEX %I ON %s USING gist (%I ambit.ambit_key_ops)',
        p_index_name, v_tbl, v_key_col
    );

    INSERT INTO ambit_sys.sort_indexes (
        index_name, table_regclass, key_column, resource_column, sort_expr, tie_column
    ) VALUES (
        p_index_name, p_table, v_key_col, v_res_col, p_sort_expr, p_tie_col
    )
    ON CONFLICT (index_name) DO UPDATE
    SET table_regclass  = EXCLUDED.table_regclass,
        key_column      = EXCLUDED.key_column,
        resource_column = EXCLUDED.resource_column,
        sort_expr       = EXCLUDED.sort_expr,
        tie_column      = EXCLUDED.tie_column;
END;
$$;

-- ============================================================================
-- Schema & Function Privileges (least privilege for non-admin roles)
-- ============================================================================
REVOKE ALL ON SCHEMA ambit_sys FROM PUBLIC;
GRANT USAGE ON SCHEMA ambit_sys TO PUBLIC;
REVOKE ALL ON ALL TABLES IN SCHEMA ambit_sys FROM PUBLIC;
REVOKE ALL ON ALL FUNCTIONS IN SCHEMA ambit_sys FROM PUBLIC;

REVOKE ALL ON SCHEMA ambit FROM PUBLIC;
GRANT USAGE ON SCHEMA ambit TO PUBLIC;
REVOKE ALL ON ALL TABLES IN SCHEMA ambit FROM PUBLIC;
REVOKE ALL ON ALL FUNCTIONS IN SCHEMA ambit FROM PUBLIC;

GRANT USAGE ON TYPE ambit.ambit_key TO PUBLIC;
GRANT USAGE ON TYPE ambit.ambit_query TO PUBLIC;

-- Minimal safe runtime API in ambit
GRANT EXECUTE ON FUNCTION ambit.set_principal(text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.current_principal() TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.is_owner(text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.postgrest_pre_request() TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.accessible(text, text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.can(text, text, text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.can(text, text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.can_batch(text[], text[]) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.run(text, jsonb) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.auth_query(text, double precision, bigint, boolean) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_grant(text, text, text, timestamptz, timestamptz, text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_revoke(text, text, text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_list_grants(text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_create_resource(text, text, text, text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_move_resource(text, text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_set_resource_active(text, boolean) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_update_resource_name(text, text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_upsert_principal(text, text, text, boolean) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_add_group_member(text, text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_remove_group_member(text, text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_upsert_role(text, text[], text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_delete_role(text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_query_grants(text[], text[], text[]) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_list_group_members(text[], text[]) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_list_principals(text[], text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_list_roles(text[]) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_list_resources(text[], text, text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_get_subtree_resource_ids(text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.action_revoke_grants(text[], text[], text[]) TO PUBLIC;

-- Minimal safe runtime API in ambit_sys
GRANT EXECUTE ON FUNCTION ambit_sys.ambit_key_in(cstring) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.ambit_key_out(ambit.ambit_key) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.ambit_query_in(cstring) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.ambit_query_out(ambit.ambit_query) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.key_matches_query(ambit.ambit_key, ambit.ambit_query) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.key_distance_query(ambit.ambit_key, ambit.ambit_query) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.enforce_insert() TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.enforce_update() TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.enforce_delete() TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.enforce_delete_after() TO PUBLIC;
