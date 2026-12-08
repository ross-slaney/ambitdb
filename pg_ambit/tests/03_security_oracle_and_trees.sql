-- Test 03: Security Soundness Oracle (depth-6 tree, nested/cyclic/inactive groups,
-- expiry windows, deactivated ancestors, subtree moves, GiST vs brute-force oracle)

CREATE SCHEMA oracle;

INSERT INTO ambit.resource_types (id, allowed_parents) VALUES
    ('root',    '{}'),
    ('div',     ARRAY['root']),
    ('chain',   ARRAY['div']),
    ('region',  ARRAY['chain']),
    ('store',   ARRAY['region']),
    ('product', ARRAY['store']);

-- Build a 6-level tree (~1,300 resources):
-- 1 root -> 3 divs -> 9 chains -> 27 regions -> 81 stores -> 1,215 products (15 per store)
INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
VALUES ('root:1', NULL, 'root', 'Root', true, 0, 0);

INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
SELECT 'div:' || d, 'root:1', 'div', 'Div ' || d, true, 0, 0
FROM generate_series(1, 3) d;

INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
SELECT 'chain:' || c, 'div:' || (((c - 1) / 3) + 1), 'chain', 'Chain ' || c, true, 0, 0
FROM generate_series(1, 9) c;

INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
SELECT 'region:' || r, 'chain:' || (((r - 1) / 3) + 1), 'region', 'Region ' || r, true, 0, 0
FROM generate_series(1, 27) r;

INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
SELECT 'store:' || s, 'region:' || (((s - 1) / 3) + 1), 'store', 'Store ' || s, true, 0, 0
FROM generate_series(1, 81) s;

INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
SELECT 'product:' || p, 'store:' || (((p - 1) / 15) + 1), 'product', 'Prod ' || p, true, 0, 0
FROM generate_series(1, 1215) p;

SELECT ambit.rebuild_euler_tree();

-- Verify Euler tree invariants on all nodes
DO $$
DECLARE
    v_bad int;
BEGIN
    SELECT count(*) INTO v_bad
    FROM ambit.resources c
    JOIN ambit.resources p ON p.id = c.parent_id
    WHERE NOT (p.tin < c.tin AND c.tin < c.tout AND c.tout < p.tout);
    IF v_bad <> 0 THEN
        RAISE EXCEPTION 'Euler invariant violated on % edges!', v_bad;
    END IF;
END $$;

-- Products table
CREATE TABLE oracle.products (
    id          bigint PRIMARY KEY,
    resource_id text NOT NULL UNIQUE REFERENCES ambit.resources(id),
    price       double precision NOT NULL,
    sku         text NOT NULL
);

INSERT INTO oracle.products (id, resource_id, price, sku)
SELECT
    p,
    'product:' || p,
    -- deterministic pseudo-random price with intentional ties!
    ((p * 7919) % 200)::double precision + (((p * 37) % 10)::double precision / 10.0),
    'SKU-' || p
FROM generate_series(1, 1215) p;

-- Permissions & roles
INSERT INTO ambit.permissions (id, resource_type) VALUES
    ('products.read', 'product'),
    ('products.audit', 'product');

INSERT INTO ambit.roles (id, name) VALUES
    ('reader', 'Reader'),
    ('auditor', 'Auditor');

INSERT INTO ambit.role_permissions (role_id, permission_id) VALUES
    ('reader',  'products.read'),
    ('auditor', 'products.read'),
    ('auditor', 'products.audit');

-- Principals: users + nested groups + cyclic groups + deactivated user + deactivated group
INSERT INTO ambit.principals (id, principal_type, display_name, is_active) VALUES
    ('user:root_mgr',   'user',  'Root Mgr',      true),
    ('user:div_mgr',    'user',  'Div Mgr',       true),
    ('user:multi',      'user',  'Multi Grant',   true),
    ('user:cyclic',     'user',  'Cyclic Member', true),
    ('user:expiry',     'user',  'Expiry User',   true),
    ('user:inactive',   'user',  'Inactive User', false),
    ('user:dead_grp',   'user',  'Dead Grp User', true),
    ('user:leaf_only',  'user',  'Direct Leaves', true),
    ('user:none',       'user',  'No Grants',     true),
    ('group:g1',        'group', 'Group 1',       true),
    ('group:g2',        'group', 'Group 2',       true),
    ('group:cyc_a',     'group', 'Cycle A',       true),
    ('group:cyc_b',     'group', 'Cycle B',       true),
    ('group:dead',      'group', 'Dead Group',    false);

INSERT INTO ambit.group_members (group_id, member_id) VALUES
    ('group:g1',    'user:multi'),
    ('group:g2',    'group:g1'),       -- transitive: user:multi -> g1 -> g2
    ('group:cyc_a', 'user:cyclic'),
    ('group:cyc_b', 'group:cyc_a'),
    ('group:cyc_a', 'group:cyc_b'),    -- cycle!
    ('group:dead',  'user:dead_grp'),
    ('group:g2',    'group:dead');     -- dead group inside active group: must NOT propagate!

INSERT INTO ambit.grants (subject_id, role_id, resource_id, valid_from, valid_until) VALUES
    ('user:root_mgr', 'reader',  'root:1',     NULL, NULL),
    ('user:div_mgr',  'auditor', 'div:2',      NULL, NULL),
    ('group:g2',      'reader',  'region:5',   NULL, NULL),
    ('user:multi',    'reader',  'store:70',   NULL, NULL),
    ('user:multi',    'reader',  'product:12', NULL, NULL),
    ('group:cyc_b',   'reader',  'chain:3',    NULL, NULL),
    -- Expiry windows
    ('user:expiry',   'reader',  'store:1',    now() - interval '1 hour', now() + interval '1 hour'), -- active
    ('user:expiry',   'reader',  'store:2',    now() - interval '2 hour', now() - interval '1 minute'), -- expired!
    ('user:expiry',   'reader',  'store:3',    now() + interval '1 hour', now() + interval '2 hour'), -- future!
    -- Inactive user grant (must be denied!)
    ('user:inactive', 'reader',  'root:1',     NULL, NULL),
    -- Dead group direct grant (must be denied!)
    ('group:dead',    'reader',  'store:10',   NULL, NULL),
    -- Direct product leaf grants
    ('user:leaf_only','reader',  'product:5',    NULL, NULL),
    ('user:leaf_only','reader',  'product:250',  NULL, NULL),
    ('user:leaf_only','reader',  'product:777',  NULL, NULL),
    ('user:leaf_only','reader',  'product:1200', NULL, NULL);

-- Deactivate a mid-tree region, a store, and an individual product!
UPDATE ambit.resources SET is_active = false WHERE id IN ('region:11', 'store:1', 'product:250');
-- Note: store:1 is user:expiry's only valid grant, wait - let's also give user:expiry store:4 active so we test both active & deactivated!
INSERT INTO ambit.grants (subject_id, role_id, resource_id, valid_from, valid_until)
VALUES ('user:expiry', 'reader', 'store:4', now() - interval '5 minute', now() + interval '5 minute');

-- Protect table & build GiST sort index
SELECT ambit.protect_table(
    p_table             => 'oracle.products'::regclass,
    p_resource_type     => 'product',
    p_select_permission => 'products.read',
    p_resource_column   => 'resource_id'
);

SELECT ambit.create_sort_index('oracle.products'::regclass, 'idx_oracle_price', 'price', 'id');

-- Delegate role for querying under each principal
DROP ROLE IF EXISTS oracle_delegate;
CREATE ROLE oracle_delegate LOGIN PASSWORD 'test';
INSERT INTO ambit.db_roles (pg_role, mode, principal_id) VALUES ('oracle_delegate', 'delegate', NULL);
GRANT USAGE ON SCHEMA oracle TO oracle_delegate;
GRANT SELECT ON oracle.products TO oracle_delegate;

-- Brute-force reference oracle function (runs as admin, purely recursive SQL, zero Euler/GiST!)
CREATE OR REPLACE FUNCTION oracle.brute_force_ids(
    p_principal  text,
    p_permission text,
    p_cursor_val double precision DEFAULT NULL,
    p_cursor_id  bigint DEFAULT NULL,
    p_desc       boolean DEFAULT false,
    p_limit      int DEFAULT 20
) RETURNS bigint[]
LANGUAGE sql
AS $$
WITH RECURSIVE
eff_subjects(id) AS (
    SELECT p.id FROM ambit.principals p WHERE p.id = p_principal AND p.is_active
    UNION
    SELECT gm.group_id
    FROM ambit.group_members gm
    JOIN eff_subjects es ON es.id = gm.member_id
    JOIN ambit.principals gp ON gp.id = gm.group_id AND gp.is_active
),
active_resources(id, parent_id) AS (
    SELECT r.id, r.parent_id FROM ambit.resources r WHERE r.parent_id IS NULL AND r.is_active
    UNION ALL
    SELECT r.id, r.parent_id
    FROM ambit.resources r
    JOIN active_resources ar ON ar.id = r.parent_id
    WHERE r.is_active
),
granted_roots(id) AS (
    SELECT DISTINCT g.resource_id
    FROM ambit.grants g
    JOIN eff_subjects es ON es.id = g.subject_id
    JOIN ambit.role_permissions rp ON rp.role_id = g.role_id AND rp.permission_id = p_permission
    WHERE (g.valid_from IS NULL OR g.valid_from <= now())
      AND (g.valid_until IS NULL OR g.valid_until > now())
),
allowed_resources(id) AS (
    SELECT gr.id FROM granted_roots gr JOIN active_resources ar ON ar.id = gr.id
    UNION
    SELECT ar.id FROM active_resources ar JOIN allowed_resources al ON al.id = ar.parent_id
),
filtered AS (
    SELECT p.id, p.price
    FROM oracle.products p
    JOIN allowed_resources al ON al.id = p.resource_id
    WHERE (
        p_cursor_val IS NULL
        OR (NOT p_desc AND (p.price > p_cursor_val OR (p.price = p_cursor_val AND p.id > p_cursor_id)))
        OR (p_desc     AND (p.price < p_cursor_val OR (p.price = p_cursor_val AND p.id < p_cursor_id)))
    )
    ORDER BY
        CASE WHEN NOT p_desc THEN p.price ELSE -p.price END ASC,
        CASE WHEN NOT p_desc THEN p.id    ELSE -p.id    END ASC
    LIMIT p_limit
)
SELECT COALESCE(array_agg(id), '{}'::bigint[]) FROM filtered;
$$;

-- Run 120+ oracle comparison checks (including ASC, DESC, multi-page keyset cursors,
-- deactivated ancestors, subtree moves, and reactivation!)
CREATE OR REPLACE FUNCTION oracle.verify_all_principals(p_phase text) RETURNS void
LANGUAGE plpgsql
AS $$
DECLARE
    v_principals text[] := ARRAY[
        'user:root_mgr', 'user:div_mgr', 'user:multi', 'user:cyclic',
        'user:expiry', 'user:inactive', 'user:dead_grp', 'user:leaf_only', 'user:none'
    ];
    v_p         text;
    v_desc      boolean;
    v_page      int;
    v_cval      double precision;
    v_cid       bigint;
    v_oracle    bigint[];
    v_gist      bigint[];
    v_rls       bigint[];
    v_checked   int := 0;
    v_is_super  boolean;
BEGIN
    FOREACH v_p IN ARRAY v_principals LOOP
        FOREACH v_desc IN ARRAY ARRAY[false, true] LOOP
            v_cval := NULL;
            v_cid  := NULL;
            FOR v_page IN 1..3 LOOP
                v_oracle := oracle.brute_force_ids(v_p, 'products.read', v_cval, v_cid, v_desc, 20);

                -- Execute both GiST and plain RLS queries as non-superuser oracle_delegate
                -- so real FORCE ROW LEVEL SECURITY is exercised!
                SET LOCAL ROLE oracle_delegate;

                SELECT rolsuper INTO v_is_super FROM pg_catalog.pg_roles WHERE rolname = current_user;
                IF current_user <> 'oracle_delegate' OR v_is_super THEN
                    RAISE EXCEPTION 'Oracle check must run as non-superuser oracle_delegate, got % (super=%)',
                        current_user, v_is_super;
                END IF;

                PERFORM ambit.set_principal(v_p);

                -- Query via GiST index under real FORCE ROW LEVEL SECURITY
                SELECT COALESCE(array_agg(id), '{}'::bigint[]) INTO v_gist
                FROM (
                    SELECT p.id
                    FROM oracle.products p
                    WHERE p._ambit_k_idx_oracle_price @> ambit.auth_query('products.read', v_cval, v_cid, v_desc)
                    ORDER BY
                        p._ambit_k_idx_oracle_price <-> ambit.auth_query('products.read', v_cval, v_cid, v_desc),
                        CASE WHEN NOT v_desc THEN p.id ELSE -p.id END ASC
                    LIMIT 20
                ) s;

                -- Query via plain FORCE ROW LEVEL SECURITY (no manual ambit.accessible() filter!)
                SELECT COALESCE(array_agg(id), '{}'::bigint[]) INTO v_rls
                FROM (
                    SELECT p.id
                    FROM oracle.products p
                    WHERE (
                          v_cval IS NULL
                          OR (NOT v_desc AND (p.price > v_cval OR (p.price = v_cval AND p.id > v_cid)))
                          OR (v_desc     AND (p.price < v_cval OR (p.price = v_cval AND p.id < v_cid)))
                      )
                    ORDER BY
                        CASE WHEN NOT v_desc THEN p.price ELSE -p.price END ASC,
                        CASE WHEN NOT v_desc THEN p.id    ELSE -p.id    END ASC
                    LIMIT 20
                ) s;

                RESET ROLE;

                IF v_gist IS DISTINCT FROM v_oracle THEN
                    RAISE EXCEPTION '[%] GiST mismatch for % (desc=%, page=%): gist=% oracle=%',
                        p_phase, v_p, v_desc, v_page, v_gist, v_oracle;
                END IF;

                IF v_rls IS DISTINCT FROM v_oracle THEN
                    RAISE EXCEPTION '[%] RLS mismatch for % (desc=%, page=%): rls=% oracle=%',
                        p_phase, v_p, v_desc, v_page, v_rls, v_oracle;
                END IF;

                v_checked := v_checked + 1;

                EXIT WHEN cardinality(v_oracle) < 20;
                SELECT price, id INTO v_cval, v_cid
                FROM oracle.products
                WHERE id = v_oracle[cardinality(v_oracle)];
            END LOOP;
        END LOOP;
    END LOOP;
    RAISE NOTICE '[%] Verified % paginated queries as non-superuser oracle_delegate with 100%% exact oracle match!', p_phase, v_checked;
END $$;

-- Phase 1: Initial tree with deactivated nodes, cycles, expiry windows
BEGIN;
SELECT oracle.verify_all_principals('phase1_initial');
COMMIT;

-- Phase 2: Subtree move! Move store:70 (15 products) from region:24 into region:11 (which is INACTIVE!)
-- and move store:10 from region:4 into region:5 (where group:g2 / user:multi has access!)
UPDATE ambit.resources SET parent_id = 'region:11' WHERE id = 'store:70';
UPDATE ambit.resources SET parent_id = 'region:5'  WHERE id = 'store:10';

BEGIN;
SELECT oracle.verify_all_principals('phase2_after_subtree_moves');
COMMIT;

-- Phase 3: Reactivate region:11 and store:1, deactivate chain:3!
UPDATE ambit.resources SET is_active = true  WHERE id IN ('region:11', 'store:1');
UPDATE ambit.resources SET is_active = false WHERE id = 'chain:3';

BEGIN;
SELECT oracle.verify_all_principals('phase3_after_toggle_active');
COMMIT;

SELECT '03_oracle_100pct_pass' AS status;
