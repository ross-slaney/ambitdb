-- pg_ambit 1.3 extension installation script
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

CREATE TABLE ambit_sys.indexed_tables (
    table_regclass  regclass PRIMARY KEY,
    resource_column text     NOT NULL DEFAULT 'resource_id',
    resource_type   text     NULL,
    owns_resource   boolean  NOT NULL DEFAULT false,
    parent_column   text     NULL,
    parent_table    regclass NULL,
    creator_role    text     NULL
);

CREATE TABLE ambit_sys.ckey_indexes (
    index_name        text       PRIMARY KEY,
    index_oid         oid        NOT NULL,
    table_regclass    regclass   NOT NULL,
    source_btree_oid  oid        NULL,
    source_btree_name text       NULL,
    key_column        text       NOT NULL,
    resource_column   text       NOT NULL,
    col_attnums       smallint[] NOT NULL,
    col_collations    oid[]      NOT NULL,
    col_descs         boolean[]  NOT NULL,
    col_nulls_first   boolean[]  NOT NULL
);

CREATE INDEX ambit_ckey_indexes_tbl_idx ON ambit_sys.ckey_indexes (table_regclass);

-- ============================================================================
-- Authorization Catalog Tables (ambit)
-- ============================================================================
CREATE TABLE ambit.db_roles (
    pg_role                   text    PRIMARY KEY,
    mode                      text    NOT NULL CHECK (mode IN ('admin', 'direct', 'delegate')),
    principal_id              text    NULL,
    allowed_scope_resource_id text    NULL,
    read_only                 boolean NOT NULL DEFAULT false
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
    id             text        PRIMARY KEY,
    principal_type text        NOT NULL CHECK (principal_type IN ('user', 'group', 'service', 'service_account', 'agent')),
    display_name   text        NOT NULL DEFAULT '',
    is_active      boolean     NOT NULL DEFAULT true,
    expires_at     timestamptz NULL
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

-- Track 1 Stateless Visibility & Permission Functions
CREATE FUNCTION ambit.visible(
    p_resource_id  text,
    p_principal_id text,
    p_permission   text
)
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_visible'
LANGUAGE C STABLE LEAKPROOF;

CREATE FUNCTION ambit.visible(
    p_resource_id   text,
    p_principal_ids text[],
    p_permission    text
)
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_visible_any'
LANGUAGE C STABLE LEAKPROOF;

CREATE FUNCTION ambit.allows(
    p_principal_id text,
    p_permission   text,
    p_resource_id  text
)
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_allows'
LANGUAGE C STABLE;

CREATE FUNCTION ambit.allows_batch(
    p_principal_id text,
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
    PERFORM ambit.allows(p_principal_id, NULL, NULL);

    RETURN QUERY
    SELECT p AS permission,
           r AS resource_id,
           ambit.allows(p_principal_id, p, r) AS allowed
    FROM pg_catalog.unnest(COALESCE(p_permissions, '{}'::text[])) AS p
    CROSS JOIN pg_catalog.unnest(COALESCE(p_resource_ids, '{}'::text[])) AS r;
END;
$$;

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

CREATE FUNCTION ambit_sys.maint_indexed_table()
RETURNS trigger
AS 'MODULE_PATHNAME', 'ambit_maint_indexed_table'
LANGUAGE C;

CREATE FUNCTION ambit_sys.maint_indexed_delete_after()
RETURNS trigger
AS 'MODULE_PATHNAME', 'ambit_maint_indexed_delete_after'
LANGUAGE C;

CREATE FUNCTION ambit_sys.maint_ckeys_trigger()
RETURNS trigger
AS 'MODULE_PATHNAME', 'ambit_maint_ckeys_trigger'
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

CREATE FUNCTION ambit_sys.set_refreshing_keys(p_val boolean)
RETURNS void
AS 'MODULE_PATHNAME', 'ambit_set_refreshing_keys_sql'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit_sys.is_in_index_sync()
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_is_in_index_sync_sql'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit_sys.set_in_index_sync(p_val boolean)
RETURNS void
AS 'MODULE_PATHNAME', 'ambit_set_in_index_sync_sql'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit_sys.require_admin(p_func_name text)
RETURNS void
AS 'MODULE_PATHNAME', 'ambit_require_admin_sql'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit_sys.invalidate_caches()
RETURNS void
AS 'MODULE_PATHNAME', 'ambit_invalidate_caches_sql'
LANGUAGE C VOLATILE;

CREATE FUNCTION ambit_sys.is_supported_ckey_type(p_typid oid)
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_is_supported_ckey_type_sql'
LANGUAGE C STABLE;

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
-- Automatic Indexed RLS: Lightweight bigint _ambit_tin GiST (ambit_tin_ops)
-- ============================================================================
CREATE TYPE ambit.ambit_tin_box;

CREATE FUNCTION ambit_sys.tin_box_in(cstring)
RETURNS ambit.ambit_tin_box
AS 'MODULE_PATHNAME', 'ambit_tin_box_in'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.tin_box_out(ambit.ambit_tin_box)
RETURNS cstring
AS 'MODULE_PATHNAME', 'ambit_tin_box_out'
LANGUAGE C IMMUTABLE STRICT;

CREATE TYPE ambit.ambit_tin_box (
    INPUT          = ambit_sys.tin_box_in,
    OUTPUT         = ambit_sys.tin_box_out,
    INTERNALLENGTH = 16,
    ALIGNMENT      = double
);

CREATE FUNCTION ambit_sys.tin_matches_query(bigint, ambit.ambit_query)
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_tin_matches_query'
LANGUAGE C IMMUTABLE STRICT LEAKPROOF;

CREATE FUNCTION ambit_sys.tin_matches_restrict(internal, oid, internal, integer)
RETURNS double precision
AS 'MODULE_PATHNAME', 'ambit_tin_matches_restrict'
LANGUAGE C STABLE STRICT;

CREATE OPERATOR public.<@ (
    LEFTARG  = bigint,
    RIGHTARG = ambit.ambit_query,
    FUNCTION = ambit_sys.tin_matches_query,
    RESTRICT = ambit_sys.tin_matches_restrict,
    JOIN     = contjoinsel
);

CREATE FUNCTION ambit_sys.tin_gist_consistent(internal, ambit.ambit_query, smallint, oid, internal)
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_tin_gist_consistent'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.tin_gist_union(internal, internal)
RETURNS ambit.ambit_tin_box
AS 'MODULE_PATHNAME', 'ambit_tin_gist_union'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.tin_gist_compress(internal)
RETURNS internal
AS 'MODULE_PATHNAME', 'ambit_tin_gist_compress'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.tin_gist_penalty(internal, internal, internal)
RETURNS internal
AS 'MODULE_PATHNAME', 'ambit_tin_gist_penalty'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.tin_gist_picksplit(internal, internal)
RETURNS internal
AS 'MODULE_PATHNAME', 'ambit_tin_gist_picksplit'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.tin_gist_same(ambit.ambit_tin_box, ambit.ambit_tin_box, internal)
RETURNS internal
AS 'MODULE_PATHNAME', 'ambit_tin_gist_same'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.tin_gist_sortsupport(internal)
RETURNS void
AS 'MODULE_PATHNAME', 'ambit_tin_gist_sortsupport'
LANGUAGE C IMMUTABLE STRICT;

CREATE OPERATOR CLASS ambit.ambit_tin_ops
    FOR TYPE bigint USING gist AS
    STORAGE ambit.ambit_tin_box,
    OPERATOR 1 public.<@ (bigint, ambit.ambit_query),
    FUNCTION 1 ambit_sys.tin_gist_consistent(internal, ambit.ambit_query, smallint, oid, internal),
    FUNCTION 2 ambit_sys.tin_gist_union(internal, internal),
    FUNCTION 3 ambit_sys.tin_gist_compress(internal),
    FUNCTION 5 ambit_sys.tin_gist_penalty(internal, internal, internal),
    FUNCTION 6 ambit_sys.tin_gist_picksplit(internal, internal),
    FUNCTION 7 ambit_sys.tin_gist_same(ambit.ambit_tin_box, ambit.ambit_tin_box, internal),
    FUNCTION 11 ambit_sys.tin_gist_sortsupport(internal);

-- ============================================================================
-- Composite Subtree-Aware Sort+Bloom GiST Type & Opclass (ambit_ckey_ops)
-- ============================================================================
CREATE TYPE ambit.ambit_ckey;

CREATE FUNCTION ambit_sys.ambit_ckey_in(cstring)
RETURNS ambit.ambit_ckey
AS 'MODULE_PATHNAME', 'ambit_ckey_in'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.ambit_ckey_out(ambit.ambit_ckey)
RETURNS cstring
AS 'MODULE_PATHNAME', 'ambit_ckey_out'
LANGUAGE C IMMUTABLE STRICT;

CREATE TYPE ambit.ambit_ckey (
    INPUT          = ambit_sys.ambit_ckey_in,
    OUTPUT         = ambit_sys.ambit_ckey_out,
    INTERNALLENGTH = VARIABLE,
    ALIGNMENT      = double,
    STORAGE        = extended
);

CREATE FUNCTION ambit_sys.build_row_ckey(
    p_row             anyelement,
    p_col_attnums     smallint[],
    p_col_collations  oid[],
    p_col_descs       boolean[],
    p_col_nulls_first boolean[],
    p_tin             bigint,
    p_anc_tins        bigint[]
)
RETURNS ambit.ambit_ckey
AS 'MODULE_PATHNAME', 'ambit_build_row_ckey'
LANGUAGE C STABLE;

CREATE FUNCTION ambit_sys.ckey_matches_query(ambit.ambit_ckey, ambit.ambit_query)
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_ckey_matches_query'
LANGUAGE C IMMUTABLE STRICT LEAKPROOF;

CREATE OPERATOR public.@> (
    LEFTARG  = ambit.ambit_ckey,
    RIGHTARG = ambit.ambit_query,
    FUNCTION = ambit_sys.ckey_matches_query
);

CREATE FUNCTION ambit_sys.ckey_gist_consistent(internal, ambit.ambit_query, smallint, oid, internal)
RETURNS boolean
AS 'MODULE_PATHNAME', 'ambit_ckey_gist_consistent'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.ckey_gist_union(internal, internal)
RETURNS ambit.ambit_ckey
AS 'MODULE_PATHNAME', 'ambit_ckey_gist_union'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.ckey_gist_compress(internal)
RETURNS internal
AS 'MODULE_PATHNAME', 'ambit_ckey_gist_compress'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.ckey_gist_decompress(internal)
RETURNS internal
AS 'MODULE_PATHNAME', 'ambit_ckey_gist_decompress'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.ckey_gist_penalty(internal, internal, internal)
RETURNS internal
AS 'MODULE_PATHNAME', 'ambit_ckey_gist_penalty'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.ckey_gist_picksplit(internal, internal)
RETURNS internal
AS 'MODULE_PATHNAME', 'ambit_ckey_gist_picksplit'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.ckey_gist_same(ambit.ambit_ckey, ambit.ambit_ckey, internal)
RETURNS internal
AS 'MODULE_PATHNAME', 'ambit_ckey_gist_same'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit_sys.ckey_gist_sortsupport(internal)
RETURNS void
AS 'MODULE_PATHNAME', 'ambit_ckey_gist_sortsupport'
LANGUAGE C IMMUTABLE STRICT;

CREATE OPERATOR CLASS ambit.ambit_ckey_ops
    DEFAULT FOR TYPE ambit.ambit_ckey USING gist AS
    OPERATOR 1 public.@> (ambit.ambit_ckey, ambit.ambit_query),
    FUNCTION 1 ambit_sys.ckey_gist_consistent(internal, ambit.ambit_query, smallint, oid, internal),
    FUNCTION 2 ambit_sys.ckey_gist_union(internal, internal),
    FUNCTION 3 ambit_sys.ckey_gist_compress(internal),
    FUNCTION 4 ambit_sys.ckey_gist_decompress(internal),
    FUNCTION 5 ambit_sys.ckey_gist_penalty(internal, internal, internal),
    FUNCTION 6 ambit_sys.ckey_gist_picksplit(internal, internal),
    FUNCTION 7 ambit_sys.ckey_gist_same(ambit.ambit_ckey, ambit.ambit_ckey, internal),
    FUNCTION 11 ambit_sys.ckey_gist_sortsupport(internal);

-- ============================================================================
-- Generalized Sort & Tie-Key Encoders (numeric, timestamptz, date, bool, text, uuid)
-- ============================================================================
CREATE FUNCTION ambit.to_sort_val(double precision)
RETURNS double precision
LANGUAGE sql IMMUTABLE STRICT
AS $$ SELECT $1; $$;

CREATE FUNCTION ambit.to_sort_val(real)
RETURNS double precision
LANGUAGE sql IMMUTABLE STRICT
AS $$ SELECT $1::double precision; $$;

CREATE FUNCTION ambit.to_sort_val(numeric)
RETURNS double precision
LANGUAGE sql IMMUTABLE STRICT
AS $$ SELECT $1::double precision; $$;

CREATE FUNCTION ambit.to_sort_val(bigint)
RETURNS double precision
LANGUAGE sql IMMUTABLE STRICT
AS $$ SELECT $1::double precision; $$;

CREATE FUNCTION ambit.to_sort_val(integer)
RETURNS double precision
LANGUAGE sql IMMUTABLE STRICT
AS $$ SELECT $1::double precision; $$;

CREATE FUNCTION ambit.to_sort_val(smallint)
RETURNS double precision
LANGUAGE sql IMMUTABLE STRICT
AS $$ SELECT $1::double precision; $$;

CREATE FUNCTION ambit.to_sort_val(timestamptz)
RETURNS double precision
LANGUAGE sql IMMUTABLE STRICT
AS $$ SELECT pg_catalog.extract('epoch'::text, $1)::double precision; $$;

CREATE FUNCTION ambit.to_sort_val(timestamp without time zone)
RETURNS double precision
LANGUAGE sql IMMUTABLE STRICT
AS $$ SELECT pg_catalog.extract('epoch'::text, $1)::double precision; $$;

CREATE FUNCTION ambit.to_sort_val(date)
RETURNS double precision
LANGUAGE sql IMMUTABLE STRICT
AS $$ SELECT ($1 - DATE '1970-01-01')::double precision; $$;

CREATE FUNCTION ambit.to_sort_val(boolean)
RETURNS double precision
LANGUAGE sql IMMUTABLE STRICT
AS $$ SELECT CASE WHEN $1 THEN 1.0::double precision ELSE 0.0::double precision END; $$;

CREATE FUNCTION ambit.to_sort_val(text)
RETURNS double precision
AS 'MODULE_PATHNAME', 'ambit_text_sort_val'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit.to_tie_val(bigint)
RETURNS bigint
LANGUAGE sql IMMUTABLE STRICT
AS $$ SELECT $1; $$;

CREATE FUNCTION ambit.to_tie_val(integer)
RETURNS bigint
LANGUAGE sql IMMUTABLE STRICT
AS $$ SELECT $1::bigint; $$;

CREATE FUNCTION ambit.to_tie_val(smallint)
RETURNS bigint
LANGUAGE sql IMMUTABLE STRICT
AS $$ SELECT $1::bigint; $$;

CREATE FUNCTION ambit.to_tie_val(text)
RETURNS bigint
AS 'MODULE_PATHNAME', 'ambit_text_tie_key'
LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION ambit.to_tie_val(uuid)
RETURNS bigint
LANGUAGE sql IMMUTABLE STRICT
AS $$ SELECT ambit.to_tie_val($1::text); $$;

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
    v_rec     record;
    v_seq     record;
BEGIN
    PERFORM ambit_sys.require_admin('ambit.grant_delegate_access');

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

    FOR v_rec IN
        SELECT pr.rolname AS role_name,
               COALESCE(dr.read_only, false) AS is_read_only
        FROM pg_catalog.pg_roles pr
        LEFT JOIN ambit.db_roles dr ON dr.pg_role = pr.rolname
        WHERE (p_role IS NOT NULL AND pr.rolname = p_role)
           OR (p_role IS NULL AND (
               dr.mode = 'delegate'
               OR (dr.mode = 'direct' AND dr.pg_role LIKE 'ambit_p_%')
           ))
    LOOP
        EXECUTE pg_catalog.format('GRANT USAGE ON SCHEMA %I TO %I', v_schema, v_rec.role_name);

        IF v_rec.is_read_only THEN
            EXECUTE pg_catalog.format('REVOKE INSERT, UPDATE, DELETE ON %I.%I FROM %I', v_schema, v_relname, v_rec.role_name);
            EXECUTE pg_catalog.format('GRANT SELECT ON %I.%I TO %I', v_schema, v_relname, v_rec.role_name);
        ELSE
            EXECUTE pg_catalog.format('GRANT SELECT, INSERT, UPDATE, DELETE ON %I.%I TO %I', v_schema, v_relname, v_rec.role_name);
        END IF;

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
            IF v_rec.is_read_only THEN
                EXECUTE pg_catalog.format(
                    'REVOKE USAGE, SELECT, UPDATE ON SEQUENCE %I.%I FROM %I',
                    v_seq.seq_schema, v_seq.seq_name, v_rec.role_name
                );
            ELSE
                IF v_seq.seq_schema <> v_schema THEN
                    EXECUTE pg_catalog.format('GRANT USAGE ON SCHEMA %I TO %I', v_seq.seq_schema, v_rec.role_name);
                END IF;
                EXECUTE pg_catalog.format(
                    'GRANT USAGE, SELECT ON SEQUENCE %I.%I TO %I',
                    v_seq.seq_schema, v_seq.seq_name, v_rec.role_name
                );
            END IF;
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
    v_rec    record;
    v_schema name;
BEGIN
    PERFORM ambit_sys.require_admin('ambit.sync_delegate_grants');

    FOR v_tbl IN
        SELECT tp.table_regclass
        FROM ambit.table_policies tp
        JOIN pg_catalog.pg_class c ON c.oid = tp.table_regclass
    LOOP
        PERFORM ambit.grant_delegate_access(v_tbl, p_role);
    END LOOP;

    FOR v_rec IN
        SELECT pr.rolname AS role_name,
               COALESCE(dr.read_only, false) AS is_read_only
        FROM pg_catalog.pg_roles pr
        LEFT JOIN ambit.db_roles dr ON dr.pg_role = pr.rolname
        WHERE (p_role IS NOT NULL AND pr.rolname = p_role)
           OR (p_role IS NULL AND (
               dr.mode = 'delegate'
               OR (dr.mode = 'direct' AND dr.pg_role LIKE 'ambit_p_%')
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
                EXECUTE pg_catalog.format('GRANT USAGE ON SCHEMA %I TO %I', v_schema, v_rec.role_name);
                IF v_rec.is_read_only THEN
                    EXECUTE pg_catalog.format('REVOKE EXECUTE ON FUNCTION %I.run_action(text, jsonb) FROM %I', v_schema, v_rec.role_name);
                ELSE
                    EXECUTE pg_catalog.format('GRANT EXECUTE ON FUNCTION %I.run_action(text, jsonb) TO %I', v_schema, v_rec.role_name);
                END IF;
            END IF;

            IF pg_catalog.to_regprocedure(pg_catalog.format('%I.can_batch(text[], text[])', v_schema)) IS NOT NULL THEN
                EXECUTE pg_catalog.format('GRANT USAGE ON SCHEMA %I TO %I', v_schema, v_rec.role_name);
                EXECUTE pg_catalog.format('GRANT EXECUTE ON FUNCTION %I.can_batch(text[], text[]) TO %I', v_schema, v_rec.role_name);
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
    v_tbl           text := p_table::text;
    v_item          jsonb;
    v_action_keys   text[];
    v_tin_idx       text := '_ambit_tin_' || p_table::oid::text || '_idx';
    v_had_rls       boolean := false;
    v_had_force_rls boolean := false;
    v_has_rows      boolean := false;
BEGIN
    SELECT c.relrowsecurity, c.relforcerowsecurity
    INTO v_had_rls, v_had_force_rls
    FROM pg_catalog.pg_class c
    WHERE c.oid = p_table;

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

    PERFORM ambit_sys.set_in_index_sync(true);
    BEGIN
        -- Temporarily disable RLS during _ambit_tin & _ambit_ck_* backfill so non-superuser
        -- NOBYPASSRLS table owners backfill every row cleanly; ENABLE + FORCE RLS after sync finishes.
        IF COALESCE(v_had_force_rls, false) THEN
            EXECUTE pg_catalog.format('ALTER TABLE %s NO FORCE ROW LEVEL SECURITY', v_tbl);
        END IF;
        IF COALESCE(v_had_rls, false) THEN
            EXECUTE pg_catalog.format('ALTER TABLE %s DISABLE ROW LEVEL SECURITY', v_tbl);
        END IF;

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
            -- Automatically maintain indexed _ambit_tin column + compact GiST index
            -- so standard SQL / ORM / PostgREST queries get caller-aware indexed RLS
            -- without declaring per-sort-order Ambit indexes.
            EXECUTE pg_catalog.format('ALTER TABLE %s ADD COLUMN IF NOT EXISTS _ambit_tin bigint', v_tbl);
            EXECUTE pg_catalog.format('SELECT EXISTS (SELECT 1 FROM %s LIMIT 1)', v_tbl) INTO v_has_rows;
            IF v_has_rows THEN
                PERFORM ambit_sys.set_refreshing_keys(true);
                EXECUTE pg_catalog.format(
                    'UPDATE %s AS t SET _ambit_tin = r.tin '
                    'FROM ambit.resources r '
                    'WHERE r.id = t.%I AND t._ambit_tin IS DISTINCT FROM r.tin',
                    v_tbl, p_resource_column
                );
                PERFORM ambit_sys.set_refreshing_keys(false);
            END IF;
            EXECUTE pg_catalog.format(
                'CREATE INDEX IF NOT EXISTS %I ON %s USING gist (_ambit_tin ambit.ambit_tin_ops)',
                v_tin_idx, v_tbl
            );

            EXECUTE pg_catalog.format(
                'CREATE POLICY ambit_select ON %s FOR SELECT USING (_ambit_tin OPERATOR(public.<@) ambit.auth_query(%L))',
                v_tbl, p_select_permission
            );
            EXECUTE pg_catalog.format(
                'CREATE POLICY ambit_insert ON %s FOR INSERT WITH CHECK (true)',
                v_tbl
            );
            EXECUTE pg_catalog.format(
                'CREATE POLICY ambit_update ON %s FOR UPDATE USING (_ambit_tin OPERATOR(public.<@) ambit.auth_query(%L)) WITH CHECK (true)',
                v_tbl, p_select_permission
            );
            EXECUTE pg_catalog.format(
                'CREATE POLICY ambit_delete ON %s FOR DELETE USING (_ambit_tin OPERATOR(public.<@) ambit.auth_query(%L))',
                v_tbl, p_select_permission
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

        PERFORM ambit_sys.set_in_index_sync(false);
    EXCEPTION WHEN OTHERS THEN
        PERFORM ambit_sys.set_refreshing_keys(false);
        PERFORM ambit_sys.set_in_index_sync(false);
        RAISE;
    END;

    IF p_owner_column IS NULL THEN
        PERFORM ambit_sys.sync_table_btree_indexes(p_table);
    END IF;

    -- Enable & Force Row Level Security unconditionally AFTER _ambit_tin and _ambit_ck_* backfill finishes
    PERFORM ambit_sys.set_in_index_sync(true);
    BEGIN
        EXECUTE pg_catalog.format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY', v_tbl);
        EXECUTE pg_catalog.format('ALTER TABLE %s FORCE ROW LEVEL SECURITY', v_tbl);
        PERFORM ambit_sys.set_in_index_sync(false);
    EXCEPTION WHEN OTHERS THEN
        PERFORM ambit_sys.set_in_index_sync(false);
        RAISE;
    END;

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
    v_tbl           text := p_table::text;
    v_schema        text;
    v_res_col       text := 'resource_id';
    v_key_col       text := '_ambit_k_' || p_index_name;
    v_safe_idx      text := pg_catalog.regexp_replace(p_index_name, '[^a-zA-Z0-9_]', '_', 'g');
    v_fn_ident      text := 'maint_key_' || p_table::oid::text || '_' || v_safe_idx;
    v_trig          text := 'z_ambit_key_' || p_index_name;
    v_is_ident      boolean;
    v_had_rls       boolean := false;
    v_had_force_rls boolean := false;
    v_has_rows      boolean := false;
BEGIN
    SELECT n.nspname, c.relrowsecurity, c.relforcerowsecurity
    INTO v_schema, v_had_rls, v_had_force_rls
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

    PERFORM ambit_sys.set_in_index_sync(true);
    BEGIN
        IF COALESCE(v_had_force_rls, false) THEN
            EXECUTE pg_catalog.format('ALTER TABLE %s NO FORCE ROW LEVEL SECURITY', v_tbl);
        END IF;
        IF COALESCE(v_had_rls, false) THEN
            EXECUTE pg_catalog.format('ALTER TABLE %s DISABLE ROW LEVEL SECURITY', v_tbl);
        END IF;

        -- Add internal key column
        EXECUTE pg_catalog.format('ALTER TABLE %s ADD COLUMN IF NOT EXISTS %I ambit.ambit_key', v_tbl, v_key_col);

        -- Bulk populate key column using single recursive CTE + fast zero-SPI pack_key() (skip if 0 rows)
        EXECUTE pg_catalog.format('SELECT EXISTS (SELECT 1 FROM %s LIMIT 1)', v_tbl) INTO v_has_rows;
        IF v_has_rows THEN
            PERFORM ambit_sys.set_refreshing_keys(true);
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
                'SET %I = ambit_sys.pack_key(COALESCE(ambit.to_sort_val(%s), 0.0::double precision), COALESCE(ambit.to_tie_val(tbl.%I), 0::bigint), _ambit_tree._tin, _ambit_tree._anc_tins) '
                'FROM _ambit_tree '
                'WHERE _ambit_tree._res_id = tbl.%I',
                v_tbl, v_key_col, p_sort_expr, p_tie_col, v_res_col
            );
            PERFORM ambit_sys.set_refreshing_keys(false);
        END IF;

        IF COALESCE(v_had_rls, false) THEN
            EXECUTE pg_catalog.format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY', v_tbl);
        END IF;
        IF COALESCE(v_had_force_rls, false) THEN
            EXECUTE pg_catalog.format('ALTER TABLE %s FORCE ROW LEVEL SECURITY', v_tbl);
        END IF;

        PERFORM ambit_sys.set_in_index_sync(false);
    EXCEPTION WHEN OTHERS THEN
        PERFORM ambit_sys.set_refreshing_keys(false);
        PERFORM ambit_sys.set_in_index_sync(false);
        RAISE;
    END;

    -- Create hardened SECURITY DEFINER maintenance trigger (pinned search_path, %I identifier)
    v_is_ident := (p_sort_expr ~ '^[a-z_][a-z0-9_]*$');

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
            '    NEW.%I := ambit.make_key(COALESCE(ambit.to_sort_val(NEW.%I), 0.0::double precision), COALESCE(ambit.to_tie_val(NEW.%I), 0::bigint), NEW.%I); '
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
            '    NEW.%I := ambit.make_key(COALESCE(v_sort, 0.0::double precision), COALESCE(ambit.to_tie_val(NEW.%I), 0::bigint), NEW.%I); '
            '  END IF; '
            '  RETURN NEW; '
            'END; $fn$',
            v_fn_ident, v_res_col,
            pg_catalog.format('SELECT COALESCE(ambit.to_sort_val(%s), 0.0::double precision) FROM (SELECT ($1).*) _r', p_sort_expr),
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
-- Automatic B-Tree Index Mirroring, Track 1 ambit.index_table, & DDL EventTrigger
-- ============================================================================
CREATE FUNCTION ambit_sys.sync_table_btree_indexes(
    p_table regclass
)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_tbl              text;
    v_schema           text;
    v_relname          text;
    v_res_col          text;
    v_pk_attnum        smallint;
    v_pk_coll          oid;
    v_stale            record;
    v_bt               record;
    v_atts             smallint[];
    v_colls            oid[];
    v_descs            boolean[];
    v_nfirst           boolean[];
    v_all_ok           boolean;
    v_last_desc        boolean;
    v_idx_name         text;
    v_key_col          text;
    v_gist_oid         oid;
    v_up_to_date       boolean;
    v_had_rls          boolean := false;
    v_had_force_rls    boolean := false;
    v_rls_disabled     boolean := false;
    v_has_rows_checked boolean := false;
    v_has_rows         boolean := false;
BEGIN
    IF ambit_sys.is_in_index_sync() THEN
        RETURN;
    END IF;

    SELECT n.nspname, c.relname, c.relrowsecurity, c.relforcerowsecurity
    INTO v_schema, v_relname, v_had_rls, v_had_force_rls
    FROM pg_catalog.pg_class c
    JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
    WHERE c.oid = p_table AND c.relkind = 'r';

    IF v_schema IS NULL THEN
        DELETE FROM ambit_sys.ckey_indexes WHERE table_regclass = p_table;
        DELETE FROM ambit_sys.indexed_tables WHERE table_regclass = p_table;
        RETURN;
    END IF;

    v_tbl := p_table::text;

    SELECT tp.resource_column
    INTO v_res_col
    FROM ambit.table_policies tp
    WHERE tp.table_regclass = p_table
      AND tp.owner_column IS NULL;

    IF v_res_col IS NULL THEN
        SELECT it.resource_column
        INTO v_res_col
        FROM ambit_sys.indexed_tables it
        WHERE it.table_regclass = p_table;
    END IF;

    IF v_res_col IS NULL THEN
        RETURN;
    END IF;

    PERFORM ambit_sys.set_in_index_sync(true);
    BEGIN
        -- 1. Drop stale ckey companions whose source B-tree was dropped or altered
        FOR v_stale IN
            SELECT ck.index_name, ck.key_column
            FROM ambit_sys.ckey_indexes ck
            WHERE ck.table_regclass = p_table
              AND (ck.resource_column IS DISTINCT FROM v_res_col
                   OR ck.source_btree_oid IS NULL
                   OR NOT EXISTS (
                       SELECT 1
                       FROM pg_catalog.pg_index i
                       WHERE i.indexrelid = ck.source_btree_oid
                         AND i.indrelid = p_table
                         AND i.indisvalid
                         AND i.indisready
                         AND i.indislive
                   ))
        LOOP
            EXECUTE pg_catalog.format('DROP INDEX IF EXISTS %I.%I', v_schema, v_stale.index_name);
            EXECUTE pg_catalog.format('ALTER TABLE %s DROP COLUMN IF EXISTS %I', v_tbl, v_stale.key_column);
            DELETE FROM ambit_sys.ckey_indexes WHERE index_name = v_stale.index_name;
        END LOOP;

        -- 2. Locate single-column scalar Primary Key (if present) to append as deterministic tie-breaker
        v_pk_attnum := NULL;
        v_pk_coll   := 0::oid;
        SELECT i.indkey[0]::smallint,
               CASE WHEN i.indcollation[0] <> 0 THEN i.indcollation[0] ELSE a.attcollation END
        INTO v_pk_attnum, v_pk_coll
        FROM pg_catalog.pg_index i
        JOIN pg_catalog.pg_class ic ON ic.oid = i.indexrelid
        JOIN pg_catalog.pg_am am ON am.oid = ic.relam AND am.amname = 'btree'
        JOIN pg_catalog.pg_attribute a
          ON a.attrelid = i.indrelid
         AND a.attnum = i.indkey[0]
         AND NOT a.attisdropped
        WHERE i.indrelid = p_table
          AND i.indisprimary
          AND i.indisvalid
          AND i.indisready
          AND i.indislive
          AND i.indnkeyatts = 1
          AND i.indexprs IS NULL
          AND i.indpred IS NULL
          AND ambit_sys.is_supported_ckey_type(a.atttypid)
        LIMIT 1;

        -- 3. Mirror every valid non-expression, non-partial B-tree index on p_table
        FOR v_bt IN
            SELECT i.indexrelid AS btree_oid,
                   ic.relname::text AS btree_name,
                   i.indnkeyatts,
                   i.indkey,
                   i.indcollation,
                   i.indoption,
                   i.indisprimary
            FROM pg_catalog.pg_index i
            JOIN pg_catalog.pg_class ic ON ic.oid = i.indexrelid
            JOIN pg_catalog.pg_am am ON am.oid = ic.relam AND am.amname = 'btree'
            WHERE i.indrelid = p_table
              AND i.indisvalid
              AND i.indisready
              AND i.indislive
              AND i.indnkeyatts >= 1
              AND i.indnkeyatts <= 15
              AND i.indexprs IS NULL
              AND i.indpred IS NULL
              AND ic.relname NOT LIKE '\_ambit\_%' ESCAPE '\'
              AND NOT (
                  NOT i.indisprimary
                  AND i.indnkeyatts = 1
                  AND EXISTS (
                      SELECT 1
                      FROM pg_catalog.pg_attribute ra
                      WHERE ra.attrelid = p_table
                        AND ra.attnum = i.indkey[0]
                        AND ra.attname = v_res_col
                  )
              )
            ORDER BY i.indexrelid
        LOOP
            SELECT pg_catalog.bool_and(
                       v_bt.indkey[s] > 0
                       AND a.attnum IS NOT NULL
                       AND NOT a.attisdropped
                       AND ambit_sys.is_supported_ckey_type(a.atttypid)
                   ),
                   pg_catalog.array_agg(v_bt.indkey[s]::smallint ORDER BY s),
                   pg_catalog.array_agg(
                       (CASE WHEN v_bt.indcollation[s] <> 0 THEN v_bt.indcollation[s] ELSE a.attcollation END)::oid
                       ORDER BY s
                   ),
                   pg_catalog.array_agg(((v_bt.indoption[s] & 1) <> 0) ORDER BY s),
                   pg_catalog.array_agg(((v_bt.indoption[s] & 2) <> 0) ORDER BY s)
            INTO v_all_ok, v_atts, v_colls, v_descs, v_nfirst
            FROM pg_catalog.generate_series(0, v_bt.indnkeyatts - 1) AS s
            LEFT JOIN pg_catalog.pg_attribute a
              ON a.attrelid = p_table
             AND a.attnum = v_bt.indkey[s];

            IF NOT COALESCE(v_all_ok, false) THEN
                CONTINUE;
            END IF;

            IF v_pk_attnum IS NOT NULL
               AND NOT (v_pk_attnum = ANY(v_atts))
               AND pg_catalog.cardinality(v_atts) < 16 THEN
                v_last_desc := v_descs[pg_catalog.cardinality(v_descs)];
                v_atts   := v_atts   || v_pk_attnum;
                v_colls  := v_colls  || v_pk_coll;
                v_descs  := v_descs  || v_last_desc;
                v_nfirst := v_nfirst || v_last_desc;
            END IF;

            v_idx_name := '_ambit_cki_' || v_bt.btree_oid::text;
            v_key_col  := '_ambit_ck_'  || v_bt.btree_oid::text;

            SELECT EXISTS (
                SELECT 1
                FROM ambit_sys.ckey_indexes ck
                JOIN pg_catalog.pg_index gi ON gi.indexrelid = ck.index_oid AND gi.indisvalid AND gi.indisready
                WHERE ck.index_name = v_idx_name
                  AND ck.table_regclass = p_table
                  AND ck.source_btree_oid = v_bt.btree_oid
                  AND ck.resource_column = v_res_col
                  AND ck.col_attnums = v_atts
                  AND ck.col_collations = v_colls
                  AND ck.col_descs = v_descs
                  AND ck.col_nulls_first = v_nfirst
            )
            INTO v_up_to_date;

            IF v_up_to_date THEN
                CONTINUE;
            END IF;

            IF NOT v_rls_disabled THEN
                IF COALESCE(v_had_force_rls, false) THEN
                    EXECUTE pg_catalog.format('ALTER TABLE %s NO FORCE ROW LEVEL SECURITY', v_tbl);
                END IF;
                IF COALESCE(v_had_rls, false) THEN
                    EXECUTE pg_catalog.format('ALTER TABLE %s DISABLE ROW LEVEL SECURITY', v_tbl);
                END IF;
                v_rls_disabled := true;
            END IF;

            IF NOT v_has_rows_checked THEN
                EXECUTE pg_catalog.format('SELECT EXISTS (SELECT 1 FROM %s LIMIT 1)', v_tbl) INTO v_has_rows;
                v_has_rows_checked := true;
            END IF;

            EXECUTE pg_catalog.format('ALTER TABLE %s ADD COLUMN IF NOT EXISTS %I ambit.ambit_ckey', v_tbl, v_key_col);

            IF v_has_rows THEN
                PERFORM ambit_sys.set_refreshing_keys(true);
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
                    'SET %I = ambit_sys.build_row_ckey(tbl, $1, $2, $3, $4, _ambit_tree._tin, _ambit_tree._anc_tins) '
                    'FROM _ambit_tree '
                    'WHERE _ambit_tree._res_id = tbl.%I',
                    v_tbl, v_key_col, v_res_col
                ) USING v_atts, v_colls, v_descs, v_nfirst;
                PERFORM ambit_sys.set_refreshing_keys(false);
            END IF;

            EXECUTE pg_catalog.format('DROP INDEX IF EXISTS %I.%I', v_schema, v_idx_name);
            EXECUTE pg_catalog.format(
                'CREATE INDEX %I ON %s USING gist (%I ambit.ambit_ckey_ops)',
                v_idx_name, v_tbl, v_key_col
            );

            v_gist_oid := pg_catalog.to_regclass(pg_catalog.format('%I.%I', v_schema, v_idx_name))::oid;

            INSERT INTO ambit_sys.ckey_indexes (
                index_name, index_oid, table_regclass, source_btree_oid, source_btree_name,
                key_column, resource_column, col_attnums, col_collations, col_descs, col_nulls_first
            ) VALUES (
                v_idx_name, v_gist_oid, p_table, v_bt.btree_oid, v_bt.btree_name,
                v_key_col, v_res_col, v_atts, v_colls, v_descs, v_nfirst
            )
            ON CONFLICT (index_name) DO UPDATE
            SET index_oid         = EXCLUDED.index_oid,
                table_regclass    = EXCLUDED.table_regclass,
                source_btree_oid  = EXCLUDED.source_btree_oid,
                source_btree_name = EXCLUDED.source_btree_name,
                key_column        = EXCLUDED.key_column,
                resource_column   = EXCLUDED.resource_column,
                col_attnums       = EXCLUDED.col_attnums,
                col_collations    = EXCLUDED.col_collations,
                col_descs         = EXCLUDED.col_descs,
                col_nulls_first   = EXCLUDED.col_nulls_first;
        END LOOP;

        -- 4. Ensure single C ckey maintenance trigger is attached
        IF NOT EXISTS (
            SELECT 1 FROM pg_catalog.pg_trigger
            WHERE tgrelid = p_table AND tgname = 'z_ambit_maint_ckeys' AND NOT tgisinternal
        ) THEN
            EXECUTE pg_catalog.format(
                'CREATE TRIGGER z_ambit_maint_ckeys BEFORE INSERT OR UPDATE ON %s FOR EACH ROW EXECUTE FUNCTION ambit_sys.maint_ckeys_trigger()',
                v_tbl
            );
        END IF;

        IF v_rls_disabled THEN
            IF COALESCE(v_had_rls, false) THEN
                EXECUTE pg_catalog.format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY', v_tbl);
            END IF;
            IF COALESCE(v_had_force_rls, false) THEN
                EXECUTE pg_catalog.format('ALTER TABLE %s FORCE ROW LEVEL SECURITY', v_tbl);
            END IF;
            v_rls_disabled := false;
        END IF;

        PERFORM ambit_sys.set_in_index_sync(false);
        PERFORM ambit_sys.invalidate_caches();
    EXCEPTION WHEN OTHERS THEN
        PERFORM ambit_sys.set_refreshing_keys(false);
        PERFORM ambit_sys.set_in_index_sync(false);
        RAISE;
    END;
END;
$$;

CREATE FUNCTION ambit.index_table(
    p_table           regclass,
    p_resource_column text     DEFAULT 'resource_id',
    p_resource_type   text     DEFAULT NULL,
    p_owns_resource   boolean  DEFAULT false,
    p_parent_column   text     DEFAULT NULL,
    p_parent_table    regclass DEFAULT NULL,
    p_creator_role    text     DEFAULT NULL
)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_tbl           text := p_table::text;
    v_tin_idx       text := '_ambit_tin_' || p_table::oid::text || '_idx';
    v_res_col       text := COALESCE(NULLIF(p_resource_column, ''), 'resource_id');
    v_had_rls       boolean := false;
    v_had_force_rls boolean := false;
    v_has_rows      boolean := false;
BEGIN
    PERFORM ambit_sys.require_admin('ambit.index_table');

    SELECT c.relrowsecurity, c.relforcerowsecurity
    INTO v_had_rls, v_had_force_rls
    FROM pg_catalog.pg_class c
    WHERE c.oid = p_table;

    IF p_resource_type IS NOT NULL AND p_resource_type <> '' THEN
        INSERT INTO ambit.resource_types (id, allowed_parents)
        VALUES (p_resource_type, '{}'::text[])
        ON CONFLICT (id) DO NOTHING;
    END IF;

    INSERT INTO ambit_sys.indexed_tables (
        table_regclass, resource_column, resource_type, owns_resource,
        parent_column, parent_table, creator_role
    ) VALUES (
        p_table, v_res_col, NULLIF(p_resource_type, ''), COALESCE(p_owns_resource, false),
        NULLIF(p_parent_column, ''), p_parent_table, NULLIF(p_creator_role, '')
    )
    ON CONFLICT (table_regclass) DO UPDATE
    SET resource_column = EXCLUDED.resource_column,
        resource_type   = EXCLUDED.resource_type,
        owns_resource   = EXCLUDED.owns_resource,
        parent_column   = EXCLUDED.parent_column,
        parent_table    = EXCLUDED.parent_table,
        creator_role    = EXCLUDED.creator_role;

    PERFORM ambit_sys.set_in_index_sync(true);
    BEGIN
        IF COALESCE(v_had_force_rls, false) THEN
            EXECUTE pg_catalog.format('ALTER TABLE %s NO FORCE ROW LEVEL SECURITY', v_tbl);
        END IF;
        IF COALESCE(v_had_rls, false) THEN
            EXECUTE pg_catalog.format('ALTER TABLE %s DISABLE ROW LEVEL SECURITY', v_tbl);
        END IF;

        EXECUTE pg_catalog.format('ALTER TABLE %s ADD COLUMN IF NOT EXISTS _ambit_tin bigint', v_tbl);

        EXECUTE pg_catalog.format('SELECT EXISTS (SELECT 1 FROM %s LIMIT 1)', v_tbl) INTO v_has_rows;
        IF v_has_rows THEN
            PERFORM ambit_sys.set_refreshing_keys(true);
            EXECUTE pg_catalog.format(
                'UPDATE %s AS t SET _ambit_tin = r.tin '
                'FROM ambit.resources r '
                'WHERE r.id = t.%I AND t._ambit_tin IS DISTINCT FROM r.tin',
                v_tbl, v_res_col
            );
            PERFORM ambit_sys.set_refreshing_keys(false);
        END IF;

        EXECUTE pg_catalog.format(
            'CREATE INDEX IF NOT EXISTS %I ON %s USING gist (_ambit_tin ambit.ambit_tin_ops)',
            v_tin_idx, v_tbl
        );

        EXECUTE pg_catalog.format('DROP TRIGGER IF EXISTS b_ambit_maint_indexed ON %s', v_tbl);
        EXECUTE pg_catalog.format(
            'CREATE TRIGGER b_ambit_maint_indexed BEFORE INSERT OR UPDATE ON %s FOR EACH ROW EXECUTE FUNCTION ambit_sys.maint_indexed_table()',
            v_tbl
        );

        EXECUTE pg_catalog.format('DROP TRIGGER IF EXISTS z_ambit_indexed_cleanup_delete ON %s', v_tbl);
        IF COALESCE(p_owns_resource, false) THEN
            EXECUTE pg_catalog.format(
                'CREATE TRIGGER z_ambit_indexed_cleanup_delete AFTER DELETE ON %s FOR EACH ROW EXECUTE FUNCTION ambit_sys.maint_indexed_delete_after()',
                v_tbl
            );
        END IF;

        IF COALESCE(v_had_rls, false) THEN
            EXECUTE pg_catalog.format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY', v_tbl);
        END IF;
        IF COALESCE(v_had_force_rls, false) THEN
            EXECUTE pg_catalog.format('ALTER TABLE %s FORCE ROW LEVEL SECURITY', v_tbl);
        END IF;

        PERFORM ambit_sys.set_in_index_sync(false);
    EXCEPTION WHEN OTHERS THEN
        PERFORM ambit_sys.set_refreshing_keys(false);
        PERFORM ambit_sys.set_in_index_sync(false);
        RAISE;
    END;

    PERFORM ambit_sys.sync_table_btree_indexes(p_table);
END;
$$;

CREATE FUNCTION ambit_sys.on_ddl_sync_indexes()
RETURNS event_trigger
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_cmd  record;
    v_t    oid;
    v_tbls oid[] := '{}'::oid[];
BEGIN
    IF ambit_sys.is_in_index_sync() THEN
        RETURN;
    END IF;

    IF pg_catalog.to_regclass('ambit_sys.ckey_indexes') IS NULL THEN
        RETURN;
    END IF;

    IF NOT pg_catalog.has_table_privilege('ambit_sys.ckey_indexes', 'SELECT, INSERT, UPDATE, DELETE') THEN
        RETURN;
    END IF;

    -- Clean up catalog entries for dropped tables
    DELETE FROM ambit_sys.ckey_indexes ck
    WHERE NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class c WHERE c.oid = ck.table_regclass);

    DELETE FROM ambit_sys.indexed_tables it
    WHERE NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class c WHERE c.oid = it.table_regclass);

    -- Collect tables impacted by CREATE INDEX or ALTER TABLE
    FOR v_cmd IN
        SELECT * FROM pg_catalog.pg_event_trigger_ddl_commands()
    LOOP
        IF v_cmd.classid = 'pg_catalog.pg_class'::regclass THEN
            v_t := NULL;
            IF v_cmd.object_type = 'index' THEN
                SELECT i.indrelid INTO v_t
                FROM pg_catalog.pg_index i
                WHERE i.indexrelid = v_cmd.objid;
            ELSIF v_cmd.object_type = 'table' THEN
                v_t := v_cmd.objid;
            END IF;

            IF v_t IS NOT NULL AND NOT (v_t = ANY(v_tbls)) THEN
                IF EXISTS (SELECT 1 FROM ambit_sys.indexed_tables it WHERE it.table_regclass = v_t)
                   OR EXISTS (SELECT 1 FROM ambit.table_policies tp WHERE tp.table_regclass = v_t AND tp.owner_column IS NULL) THEN
                    v_tbls := v_tbls || v_t;
                END IF;
            END IF;
        END IF;
    END LOOP;

    -- Collect tables whose mirrored source B-tree index was just dropped
    FOR v_t IN
        SELECT DISTINCT ck.table_regclass::oid
        FROM ambit_sys.ckey_indexes ck
        WHERE ck.source_btree_oid IS NOT NULL
          AND NOT EXISTS (
              SELECT 1 FROM pg_catalog.pg_index i
              WHERE i.indexrelid = ck.source_btree_oid
                AND i.indisvalid
                AND i.indislive
          )
    LOOP
        IF v_t IS NOT NULL AND NOT (v_t = ANY(v_tbls)) THEN
            v_tbls := v_tbls || v_t;
        END IF;
    END LOOP;

    FOREACH v_t IN ARRAY v_tbls
    LOOP
        PERFORM ambit_sys.sync_table_btree_indexes(v_t::regclass);
    END LOOP;
END;
$$;

CREATE EVENT TRIGGER ambit_ddl_sync_indexes
    ON ddl_command_end
    WHEN TAG IN ('CREATE INDEX', 'DROP INDEX', 'ALTER TABLE', 'DROP TABLE')
    EXECUTE FUNCTION ambit_sys.on_ddl_sync_indexes();

-- ============================================================================
-- Track 1 Stateless Catalog Mutators (Admin-Only)
-- ============================================================================
CREATE FUNCTION ambit.upsert_principal(
    p_id             text,
    p_principal_type text        DEFAULT 'user',
    p_display_name   text        DEFAULT '',
    p_is_active      boolean     DEFAULT true,
    p_expires_at     timestamptz DEFAULT NULL
)
RETURNS text
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
BEGIN
    PERFORM ambit_sys.require_admin('ambit.upsert_principal');

    IF p_id IS NULL OR p_id = '' THEN
        RAISE EXCEPTION 'ambit.upsert_principal(): p_id cannot be NULL or empty'
            USING ERRCODE = '22023';
    END IF;

    INSERT INTO ambit.principals (id, principal_type, display_name, is_active, expires_at)
    VALUES (
        p_id,
        COALESCE(NULLIF(p_principal_type, ''), 'user'),
        COALESCE(p_display_name, ''),
        COALESCE(p_is_active, true),
        p_expires_at
    )
    ON CONFLICT (id) DO UPDATE
    SET principal_type = EXCLUDED.principal_type,
        display_name   = EXCLUDED.display_name,
        is_active      = EXCLUDED.is_active,
        expires_at     = EXCLUDED.expires_at;

    PERFORM ambit_sys.invalidate_caches();
    RETURN p_id;
END;
$$;

CREATE FUNCTION ambit.add_group_member(
    p_group_id  text,
    p_member_id text
)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
BEGIN
    PERFORM ambit_sys.require_admin('ambit.add_group_member');

    IF p_group_id IS NULL OR p_group_id = '' OR p_member_id IS NULL OR p_member_id = '' THEN
        RAISE EXCEPTION 'ambit.add_group_member(): p_group_id and p_member_id cannot be NULL or empty'
            USING ERRCODE = '22023';
    END IF;

    IF p_group_id = p_member_id THEN
        RAISE EXCEPTION 'ambit.add_group_member(): group "%" cannot be a member of itself', p_group_id
            USING ERRCODE = '23514';
    END IF;

    INSERT INTO ambit.principals (id, principal_type, display_name, is_active)
    VALUES (p_group_id, 'group', p_group_id, true)
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO ambit.principals (id, principal_type, display_name, is_active)
    VALUES (p_member_id, 'user', p_member_id, true)
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO ambit.group_members (group_id, member_id)
    VALUES (p_group_id, p_member_id)
    ON CONFLICT (group_id, member_id) DO NOTHING;

    PERFORM ambit_sys.invalidate_caches();
END;
$$;

CREATE FUNCTION ambit.remove_group_member(
    p_group_id  text,
    p_member_id text
)
RETURNS integer
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_cnt integer := 0;
BEGIN
    PERFORM ambit_sys.require_admin('ambit.remove_group_member');

    DELETE FROM ambit.group_members
    WHERE group_id = p_group_id AND member_id = p_member_id;
    GET DIAGNOSTICS v_cnt = ROW_COUNT;

    IF v_cnt > 0 THEN
        PERFORM ambit_sys.invalidate_caches();
    END IF;

    RETURN v_cnt;
END;
$$;

CREATE FUNCTION ambit.grant_role(
    p_subject_id  text,
    p_role_key    text,
    p_resource_id text,
    p_valid_from  timestamptz DEFAULT NULL,
    p_valid_until timestamptz DEFAULT NULL
)
RETURNS text
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_id text;
BEGIN
    PERFORM ambit_sys.require_admin('ambit.grant_role');

    IF p_subject_id IS NULL OR p_subject_id = ''
       OR p_role_key IS NULL OR p_role_key = ''
       OR p_resource_id IS NULL OR p_resource_id = '' THEN
        RAISE EXCEPTION 'ambit.grant_role(): p_subject_id, p_role_key, and p_resource_id cannot be NULL or empty'
            USING ERRCODE = '22023';
    END IF;

    INSERT INTO ambit.principals (id, principal_type, display_name, is_active)
    VALUES (p_subject_id, 'user', p_subject_id, true)
    ON CONFLICT (id) DO NOTHING;

    SELECT g.id
    INTO v_id
    FROM ambit.grants g
    WHERE g.subject_id = p_subject_id
      AND g.role_id = p_role_key
      AND g.resource_id = p_resource_id
    ORDER BY g.id
    LIMIT 1
    FOR UPDATE;

    IF v_id IS NOT NULL THEN
        UPDATE ambit.grants
        SET valid_from  = p_valid_from,
            valid_until = p_valid_until
        WHERE id = v_id;

        DELETE FROM ambit.grants
        WHERE subject_id = p_subject_id
          AND role_id = p_role_key
          AND resource_id = p_resource_id
          AND id <> v_id;
    ELSE
        INSERT INTO ambit.grants (subject_id, role_id, resource_id, valid_from, valid_until)
        VALUES (p_subject_id, p_role_key, p_resource_id, p_valid_from, p_valid_until)
        RETURNING id INTO v_id;
    END IF;

    PERFORM ambit_sys.invalidate_caches();
    RETURN v_id;
END;
$$;

CREATE FUNCTION ambit.revoke_role(
    p_subject_id  text,
    p_role_key    text,
    p_resource_id text
)
RETURNS integer
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_cnt integer := 0;
BEGIN
    PERFORM ambit_sys.require_admin('ambit.revoke_role');

    DELETE FROM ambit.grants
    WHERE subject_id = p_subject_id
      AND role_id = p_role_key
      AND resource_id = p_resource_id;
    GET DIAGNOSTICS v_cnt = ROW_COUNT;

    IF v_cnt > 0 THEN
        PERFORM ambit_sys.invalidate_caches();
    END IF;

    RETURN v_cnt;
END;
$$;

CREATE FUNCTION ambit.revoke_grants(
    p_subject_ids  text[] DEFAULT NULL,
    p_role_keys    text[] DEFAULT NULL,
    p_resource_ids text[] DEFAULT NULL
)
RETURNS integer
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_cnt integer := 0;
BEGIN
    PERFORM ambit_sys.require_admin('ambit.revoke_grants');

    IF p_subject_ids IS NULL AND p_role_keys IS NULL AND p_resource_ids IS NULL THEN
        RAISE EXCEPTION 'ambit.revoke_grants(): at least one filter (p_subject_ids, p_role_keys, or p_resource_ids) must be non-NULL'
            USING ERRCODE = '22023';
    END IF;

    DELETE FROM ambit.grants g
    WHERE (p_subject_ids  IS NULL OR g.subject_id  = ANY(p_subject_ids))
      AND (p_role_keys    IS NULL OR g.role_id     = ANY(p_role_keys))
      AND (p_resource_ids IS NULL OR g.resource_id = ANY(p_resource_ids));
    GET DIAGNOSTICS v_cnt = ROW_COUNT;

    IF v_cnt > 0 THEN
        PERFORM ambit_sys.invalidate_caches();
    END IF;

    RETURN v_cnt;
END;
$$;

CREATE FUNCTION ambit.ensure_resource(
    p_id            text,
    p_resource_type text,
    p_parent_id     text    DEFAULT NULL,
    p_name          text    DEFAULT '',
    p_is_active     boolean DEFAULT true
)
RETURNS text
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
BEGIN
    PERFORM ambit_sys.require_admin('ambit.ensure_resource');

    IF p_id IS NULL OR p_id = '' OR p_resource_type IS NULL OR p_resource_type = '' THEN
        RAISE EXCEPTION 'ambit.ensure_resource(): p_id and p_resource_type cannot be NULL or empty'
            USING ERRCODE = '22023';
    END IF;

    INSERT INTO ambit.resource_types (id, allowed_parents)
    VALUES (p_resource_type, '{}'::text[])
    ON CONFLICT (id) DO NOTHING;

    IF NOT EXISTS (SELECT 1 FROM ambit.resources r WHERE r.id = p_id) THEN
        PERFORM ambit.create_resource(p_id, p_parent_id, p_resource_type, COALESCE(p_name, ''));
        IF NOT COALESCE(p_is_active, true) THEN
            UPDATE ambit.resources SET is_active = false WHERE id = p_id;
        END IF;
    ELSE
        UPDATE ambit.resources r
        SET parent_id = p_parent_id,
            name      = COALESCE(p_name, r.name),
            is_active = COALESCE(p_is_active, r.is_active)
        WHERE r.id = p_id
          AND (r.parent_id IS DISTINCT FROM p_parent_id
               OR r.name IS DISTINCT FROM COALESCE(p_name, r.name)
               OR r.is_active IS DISTINCT FROM COALESCE(p_is_active, r.is_active));
    END IF;

    PERFORM ambit_sys.invalidate_caches();
    RETURN p_id;
END;
$$;

CREATE FUNCTION ambit.set_resource_active(
    p_id        text,
    p_is_active boolean
)
RETURNS integer
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_cnt integer := 0;
BEGIN
    PERFORM ambit_sys.require_admin('ambit.set_resource_active');

    UPDATE ambit.resources
    SET is_active = COALESCE(p_is_active, true)
    WHERE id = p_id;
    GET DIAGNOSTICS v_cnt = ROW_COUNT;

    IF v_cnt > 0 THEN
        PERFORM ambit_sys.invalidate_caches();
    END IF;

    RETURN v_cnt;
END;
$$;

CREATE FUNCTION ambit.move_resource(
    p_id            text,
    p_new_parent_id text
)
RETURNS integer
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_cnt integer := 0;
BEGIN
    PERFORM ambit_sys.require_admin('ambit.move_resource');

    UPDATE ambit.resources
    SET parent_id = p_new_parent_id
    WHERE id = p_id;
    GET DIAGNOSTICS v_cnt = ROW_COUNT;

    IF v_cnt > 0 THEN
        PERFORM ambit_sys.invalidate_caches();
    END IF;

    RETURN v_cnt;
END;
$$;

CREATE FUNCTION ambit.delete_resource(
    p_id text
)
RETURNS integer
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_rid text;
    v_cnt integer := 0;
BEGIN
    PERFORM ambit_sys.require_admin('ambit.delete_resource');

    FOR v_rid IN
        SELECT r.id
        FROM ambit.resources src
        JOIN ambit.resources r
          ON r.tin >= src.tin
         AND r.tout <= src.tout
        WHERE src.id = p_id
        ORDER BY r.tin DESC
    LOOP
        DELETE FROM ambit.resources WHERE id = v_rid;
        v_cnt := v_cnt + 1;
    END LOOP;

    IF v_cnt > 0 THEN
        UPDATE ambit_sys.state SET tree_version = tree_version + 1;
        PERFORM ambit_sys.invalidate_caches();
    END IF;

    RETURN v_cnt;
END;
$$;

CREATE FUNCTION ambit.delete_role(
    p_role_id text
)
RETURNS integer
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_cnt integer := 0;
BEGIN
    PERFORM ambit_sys.require_admin('ambit.delete_role');

    DELETE FROM ambit.roles WHERE id = p_role_id;
    GET DIAGNOSTICS v_cnt = ROW_COUNT;

    IF v_cnt > 0 THEN
        UPDATE ambit_sys.state SET policy_version = policy_version + 1;
        PERFORM ambit_sys.invalidate_caches();
    END IF;

    RETURN v_cnt;
END;
$$;

-- ============================================================================
-- Track 2 Per-Principal Postgres Connection Strings & Caller-Scoped Helpers
-- ============================================================================
CREATE FUNCTION ambit_sys.provision_principal_pg_role(
    p_principal_id text,
    p_role         text,
    p_password     text
)
RETURNS void
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_slug     text;
    v_expected text;
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_catalog.pg_roles r
        WHERE r.rolname = SESSION_USER
          AND (
              r.rolsuper
              OR EXISTS (
                  SELECT 1 FROM pg_catalog.pg_database d
                  WHERE d.datname = pg_catalog.current_database()
                    AND d.datdba = r.oid
              )
              OR EXISTS (
                  SELECT 1 FROM ambit.db_roles dr
                  WHERE dr.pg_role = SESSION_USER
                    AND dr.mode = 'admin'
              )
          )
    ) THEN
        RAISE EXCEPTION 'ambit: principal role management requires admin privileges'
            USING ERRCODE = '42501';
    END IF;

    v_slug := pg_catalog.lower(pg_catalog.regexp_replace(p_principal_id, '[^a-zA-Z0-9]+', '_', 'g'));
    v_slug := pg_catalog.btrim(v_slug, '_');
    IF v_slug = '' THEN
        v_slug := 'p';
    END IF;
    v_slug := pg_catalog.substr(v_slug, 1, 42);
    v_expected := 'ambit_p_' || v_slug || '_' || pg_catalog.substr(pg_catalog.md5(pg_catalog.current_database() || ':' || p_principal_id), 1, 8);

    IF p_role IS DISTINCT FROM v_expected THEN
        RAISE EXCEPTION 'ambit: invalid principal role name "%"', p_role
            USING ERRCODE = '42501';
    END IF;

    IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles r WHERE r.rolname = v_expected) THEN
        EXECUTE pg_catalog.format(
            'ALTER ROLE %I WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS PASSWORD %L',
            v_expected, p_password
        );
    ELSE
        EXECUTE pg_catalog.format(
            'CREATE ROLE %I WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS PASSWORD %L',
            v_expected, p_password
        );
    END IF;

    EXECUTE pg_catalog.format('GRANT CONNECT ON DATABASE %I TO %I', pg_catalog.current_database(), v_expected);
END;
$$;

CREATE FUNCTION ambit_sys.drop_principal_pg_role(
    p_principal_id text,
    p_role         text
)
RETURNS void
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_slug     text;
    v_expected text;
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_catalog.pg_roles r
        WHERE r.rolname = SESSION_USER
          AND (
              r.rolsuper
              OR EXISTS (
                  SELECT 1 FROM pg_catalog.pg_database d
                  WHERE d.datname = pg_catalog.current_database()
                    AND d.datdba = r.oid
              )
              OR EXISTS (
                  SELECT 1 FROM ambit.db_roles dr
                  WHERE dr.pg_role = SESSION_USER
                    AND dr.mode = 'admin'
              )
          )
    ) THEN
        RAISE EXCEPTION 'ambit: principal role management requires admin privileges'
            USING ERRCODE = '42501';
    END IF;

    v_slug := pg_catalog.lower(pg_catalog.regexp_replace(p_principal_id, '[^a-zA-Z0-9]+', '_', 'g'));
    v_slug := pg_catalog.btrim(v_slug, '_');
    IF v_slug = '' THEN
        v_slug := 'p';
    END IF;
    v_slug := pg_catalog.substr(v_slug, 1, 42);
    v_expected := 'ambit_p_' || v_slug || '_' || pg_catalog.substr(pg_catalog.md5(pg_catalog.current_database() || ':' || p_principal_id), 1, 8);

    IF p_role IS DISTINCT FROM v_expected THEN
        RAISE EXCEPTION 'ambit: invalid principal role name "%"', p_role
            USING ERRCODE = '42501';
    END IF;

    IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles r WHERE r.rolname = v_expected) THEN
        EXECUTE pg_catalog.format('REVOKE ALL PRIVILEGES ON DATABASE %I FROM %I', pg_catalog.current_database(), v_expected);
        EXECUTE pg_catalog.format('REASSIGN OWNED BY %I TO CURRENT_USER', v_expected);
        EXECUTE pg_catalog.format('DROP OWNED BY %I', v_expected);
        EXECUTE pg_catalog.format('DROP ROLE IF EXISTS %I', v_expected);
    END IF;
END;
$$;

CREATE FUNCTION ambit.create_principal_login(
    p_principal_id      text,
    p_password          text    DEFAULT NULL,
    p_scope_resource_id text    DEFAULT NULL,
    p_read_only         boolean DEFAULT false
)
RETURNS TABLE (
    pg_role           text,
    password          text,
    principal_id      text,
    scope_resource_id text
)
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
#variable_conflict use_column
DECLARE
    v_slug text;
    v_role text;
    v_pass text;
    v_ro   boolean := COALESCE(p_read_only, false);
BEGIN
    PERFORM ambit_sys.require_admin('ambit.create_principal_login');

    IF p_principal_id IS NULL OR p_principal_id = '' THEN
        RAISE EXCEPTION 'ambit.create_principal_login(): p_principal_id cannot be NULL or empty'
            USING ERRCODE = '22023';
    END IF;

    INSERT INTO ambit.principals (id, principal_type, display_name, is_active)
    VALUES (p_principal_id, 'user', p_principal_id, true)
    ON CONFLICT (id) DO NOTHING;

    v_slug := pg_catalog.lower(pg_catalog.regexp_replace(p_principal_id, '[^a-zA-Z0-9]+', '_', 'g'));
    v_slug := pg_catalog.btrim(v_slug, '_');
    IF v_slug = '' THEN
        v_slug := 'p';
    END IF;
    v_slug := pg_catalog.substr(v_slug, 1, 42);
    v_role := 'ambit_p_' || v_slug || '_' || pg_catalog.substr(pg_catalog.md5(pg_catalog.current_database() || ':' || p_principal_id), 1, 8);

    v_pass := COALESCE(
        p_password,
        pg_catalog.md5(pg_catalog.random()::text || pg_catalog.clock_timestamp()::text || p_principal_id)
        || pg_catalog.substr(pg_catalog.md5(pg_catalog.gen_random_uuid()::text), 1, 16)
    );

    PERFORM ambit_sys.provision_principal_pg_role(p_principal_id, v_role, v_pass);

    INSERT INTO ambit.db_roles (pg_role, mode, principal_id, allowed_scope_resource_id, read_only)
    VALUES (v_role, 'direct', p_principal_id, p_scope_resource_id, v_ro)
    ON CONFLICT (pg_role) DO UPDATE
    SET mode                      = EXCLUDED.mode,
        principal_id              = EXCLUDED.principal_id,
        allowed_scope_resource_id = EXCLUDED.allowed_scope_resource_id,
        read_only                 = EXCLUDED.read_only;

    PERFORM ambit.sync_delegate_grants(v_role::name);
    PERFORM ambit_sys.invalidate_caches();

    RETURN QUERY SELECT v_role, v_pass, p_principal_id, p_scope_resource_id;
END;
$$;

CREATE FUNCTION ambit.revoke_principal_login(
    p_principal_id text
)
RETURNS integer
LANGUAGE plpgsql
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
DECLARE
    v_role    text;
    v_dropped integer := 0;
BEGIN
    PERFORM ambit_sys.require_admin('ambit.revoke_principal_login');

    IF p_principal_id IS NULL OR p_principal_id = '' THEN
        RETURN 0;
    END IF;

    FOR v_role IN
        SELECT dr.pg_role
        FROM ambit.db_roles dr
        WHERE dr.mode = 'direct'
          AND dr.principal_id = p_principal_id
    LOOP
        DELETE FROM ambit.db_roles dr WHERE dr.pg_role = v_role;

        IF v_role LIKE 'ambit_p_%' AND EXISTS (SELECT 1 FROM pg_catalog.pg_roles r WHERE r.rolname = v_role) THEN
            PERFORM ambit_sys.drop_principal_pg_role(p_principal_id, v_role);
        END IF;

        v_dropped := v_dropped + 1;
    END LOOP;

    PERFORM ambit_sys.invalidate_caches();
    RETURN v_dropped;
END;
$$;

CREATE FUNCTION ambit.my_grants()
RETURNS TABLE (
    id          text,
    subject_id  text,
    role_id     text,
    resource_id text,
    valid_from  timestamptz,
    valid_until timestamptz
)
LANGUAGE plpgsql
STABLE
SECURITY DEFINER
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
#variable_conflict use_column
DECLARE
    v_principal text;
BEGIN
    v_principal := ambit.current_principal();

    RETURN QUERY
    WITH RECURSIVE eff_subjects(sid) AS (
        SELECT p.id
        FROM ambit.principals p
        WHERE p.id = v_principal
          AND p.is_active
          AND (p.expires_at IS NULL OR p.expires_at > pg_catalog.now())
        UNION
        SELECT gm.group_id
        FROM ambit.group_members gm
        JOIN eff_subjects es ON es.sid = gm.member_id
        JOIN ambit.principals gp
          ON gp.id = gm.group_id
         AND gp.is_active
         AND (gp.expires_at IS NULL OR gp.expires_at > pg_catalog.now())
    )
    SELECT g.id, g.subject_id, g.role_id, g.resource_id, g.valid_from, g.valid_until
    FROM ambit.grants g
    JOIN eff_subjects es ON es.sid = g.subject_id
    ORDER BY g.resource_id, g.role_id, g.subject_id, g.id;
END;
$$;

CREATE FUNCTION ambit.my_groups()
RETURNS TABLE (
    group_id text
)
LANGUAGE plpgsql
STABLE
SECURITY DEFINER
SET search_path = pg_catalog, ambit, ambit_sys
AS $$
#variable_conflict use_column
DECLARE
    v_principal text;
BEGIN
    v_principal := ambit.current_principal();

    RETURN QUERY
    WITH RECURSIVE eff_groups(gid) AS (
        SELECT gm.group_id
        FROM ambit.principals self_p
        JOIN ambit.group_members gm ON gm.member_id = self_p.id
        JOIN ambit.principals gp
          ON gp.id = gm.group_id
         AND gp.is_active
         AND (gp.expires_at IS NULL OR gp.expires_at > pg_catalog.now())
        WHERE self_p.id = v_principal
          AND self_p.is_active
          AND (self_p.expires_at IS NULL OR self_p.expires_at > pg_catalog.now())
        UNION
        SELECT gm2.group_id
        FROM ambit.group_members gm2
        JOIN eff_groups eg ON eg.gid = gm2.member_id
        JOIN ambit.principals gp2
          ON gp2.id = gm2.group_id
         AND gp2.is_active
         AND (gp2.expires_at IS NULL OR gp2.expires_at > pg_catalog.now())
    )
    SELECT eg.gid AS group_id
    FROM eff_groups eg
    ORDER BY eg.gid;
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
GRANT USAGE ON TYPE ambit.ambit_tin_box TO PUBLIC;
GRANT USAGE ON TYPE ambit.ambit_ckey TO PUBLIC;

-- Minimal safe runtime API in ambit
GRANT EXECUTE ON FUNCTION ambit.to_sort_val(double precision) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.to_sort_val(real) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.to_sort_val(numeric) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.to_sort_val(bigint) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.to_sort_val(integer) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.to_sort_val(smallint) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.to_sort_val(timestamptz) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.to_sort_val(timestamp without time zone) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.to_sort_val(date) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.to_sort_val(boolean) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.to_sort_val(text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.to_tie_val(bigint) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.to_tie_val(integer) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.to_tie_val(smallint) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.to_tie_val(text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.to_tie_val(uuid) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.set_principal(text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.current_principal() TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.is_owner(text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.postgrest_pre_request() TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.accessible(text, text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.visible(text, text, text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.visible(text, text[], text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.allows(text, text, text) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.allows_batch(text, text[], text[]) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.my_grants() TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit.my_groups() TO PUBLIC;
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
GRANT EXECUTE ON FUNCTION ambit_sys.tin_box_in(cstring) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.tin_box_out(ambit.ambit_tin_box) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.ambit_ckey_in(cstring) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.ambit_ckey_out(ambit.ambit_ckey) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.key_matches_query(ambit.ambit_key, ambit.ambit_query) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.key_distance_query(ambit.ambit_key, ambit.ambit_query) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.tin_matches_query(bigint, ambit.ambit_query) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.ckey_matches_query(ambit.ambit_ckey, ambit.ambit_query) TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.enforce_insert() TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.enforce_update() TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.enforce_delete() TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.enforce_delete_after() TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.maint_indexed_table() TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.maint_indexed_delete_after() TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.maint_ckeys_trigger() TO PUBLIC;
GRANT EXECUTE ON FUNCTION ambit_sys.is_in_index_sync() TO PUBLIC;
