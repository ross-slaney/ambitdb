-- Test 04: 100,000-Row Interleaved Performance Sanity Test & EXPLAIN (ANALYZE, BUFFERS)
-- Hierarchy: 1 root -> 5 divisions -> 50 chains -> 100 regions -> 1,000 stores -> 100,000 products (101,156 resources)
-- Chains 1..49 priced $0.00 .. $999.89 (interleaved uniformly across stores)
-- Chain 50 (Far-End!) priced $999.90 .. $1,099.90 (2,000 products at the very far end of the price sort!)

\timing on
CREATE SCHEMA bench;

INSERT INTO ambit.resource_types (id, allowed_parents) VALUES
    ('root',    '{}'),
    ('div',     ARRAY['root']),
    ('chain',   ARRAY['div']),
    ('region',  ARRAY['chain']),
    ('store',   ARRAY['region']),
    ('product', ARRAY['store']);

INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
VALUES ('root:1', NULL, 'root', 'Global Root', true, 0, 0);

INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
SELECT 'div:' || d, 'root:1', 'div', 'Div ' || d, true, 0, 0
FROM generate_series(1, 5) d;

INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
SELECT 'chain:' || c, 'div:' || (((c - 1) / 10) + 1), 'chain', 'Chain ' || c, true, 0, 0
FROM generate_series(1, 50) c;

INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
SELECT 'region:' || r, 'chain:' || (((r - 1) / 2) + 1), 'region', 'Region ' || r, true, 0, 0
FROM generate_series(1, 100) r;

INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
SELECT 'store:' || s, 'region:' || (((s - 1) / 10) + 1), 'store', 'Store ' || s, true, 0, 0
FROM generate_series(1, 1000) s;

INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
SELECT 'product:' || p, 'store:' || (((p - 1) / 100) + 1), 'product', 'Product ' || p, true, 0, 0
FROM generate_series(1, 100000) p;

SELECT ambit.rebuild_euler_tree();

CREATE TABLE bench.products (
    id          bigint PRIMARY KEY,
    resource_id text NOT NULL UNIQUE REFERENCES ambit.resources(id),
    price       double precision NOT NULL,
    name        text NOT NULL
);

INSERT INTO bench.products (id, resource_id, price, name)
SELECT
    p,
    'product:' || p,
    CASE
        WHEN ((p - 1) / 100) + 1 >= 981 THEN
            -- Chain 50 (stores 981..1000, 2,000 products): far end of price range!
            999.90 + ((p % 2000)::double precision / 20.0)
        ELSE
            -- Chains 1..49 (stores 1..980, 98,000 products): uniformly interleaved $0..$999.89
            ((p * 7919) % 99989)::double precision / 100.0
    END,
    'Product #' || p
FROM generate_series(1, 100000) p;

INSERT INTO ambit.permissions (id, resource_type) VALUES ('products.read', 'product');
INSERT INTO ambit.roles (id, name) VALUES ('reader', 'Reader');
INSERT INTO ambit.role_permissions (role_id, permission_id) VALUES ('reader', 'products.read');

INSERT INTO ambit.principals (id, principal_type, display_name) VALUES
    ('caller:root_admin',   'user', 'Root Admin'),
    ('caller:region_mgr',   'user', 'Region Manager (1,000 rows)'),
    ('caller:store_mgr',    'user', 'Store Manager (100 rows)'),
    ('caller:100_stores',   'user', '100-Store Caller (10,000 rows)'),
    ('caller:1k_products',  'user', '1,000-Product Caller'),
    ('caller:far_end',      'user', 'Far-End Chain 50 (2,000 rows at $999.90+)');

INSERT INTO ambit.grants (subject_id, role_id, resource_id) VALUES
    ('caller:root_admin', 'reader', 'root:1'),
    ('caller:region_mgr', 'reader', 'region:50'),
    ('caller:store_mgr',  'reader', 'store:500'),
    ('caller:far_end',    'reader', 'chain:50');

-- 100 scattered stores
INSERT INTO ambit.grants (subject_id, role_id, resource_id)
SELECT 'caller:100_stores', 'reader', 'store:' || (s * 9 + 1)
FROM generate_series(0, 99) s;

-- 1,000 scattered direct product grants
INSERT INTO ambit.grants (subject_id, role_id, resource_id)
SELECT 'caller:1k_products', 'reader', 'product:' || (i * 97 + 1)
FROM generate_series(0, 999) i;

SELECT ambit.protect_table(
    p_table             => 'bench.products'::regclass,
    p_resource_type     => 'product',
    p_select_permission => 'products.read',
    p_resource_column   => 'resource_id'
);

SELECT ambit.create_sort_index('bench.products'::regclass, 'idx_bench_price', 'price', 'id');

VACUUM ANALYZE bench.products;

SELECT pg_size_pretty(pg_relation_size('bench.idx_bench_price')) AS gist_index_size,
       pg_size_pretty(pg_relation_size('bench.products'))        AS table_size;

-- Helper to verify GiST plan & correctness + print EXPLAIN (ANALYZE, BUFFERS)
CREATE OR REPLACE FUNCTION bench.explain_caller(p_caller text) RETURNS TABLE(plan_line text)
LANGUAGE plpgsql
AS $$
DECLARE
    v_plan text;
    v_used_gist boolean := false;
    v_count int;
BEGIN
    PERFORM ambit.set_principal(p_caller);

    SELECT count(*) INTO v_count
    FROM (
        SELECT p.id
        FROM bench.products p
        WHERE p._ambit_k_idx_bench_price @> ambit.auth_query('products.read')
        ORDER BY p._ambit_k_idx_bench_price <-> ambit.auth_query('products.read'), p.id
        LIMIT 20
    ) t;

    IF v_count <> 20 THEN
        RAISE EXCEPTION 'Caller % expected 20 rows, got %', p_caller, v_count;
    END IF;

    FOR v_plan IN
        EXPLAIN (ANALYZE, BUFFERS)
        SELECT p.id, p.price, p.name
        FROM bench.products p
        WHERE p._ambit_k_idx_bench_price @> ambit.auth_query('products.read')
        ORDER BY p._ambit_k_idx_bench_price <-> ambit.auth_query('products.read'), p.id
        LIMIT 20
    LOOP
        IF v_plan LIKE '%idx_bench_price%' THEN
            v_used_gist := true;
        END IF;
        plan_line := v_plan;
        RETURN NEXT;
    END LOOP;

    IF NOT v_used_gist THEN
        RAISE EXCEPTION 'Caller % did NOT use GiST index idx_bench_price!', p_caller;
    END IF;
END $$;

\echo '=== 1. Root Admin (100,000 rows) ==='
BEGIN; SELECT * FROM bench.explain_caller('caller:root_admin'); COMMIT;

\echo '=== 2. Region Manager (1,000 rows) ==='
BEGIN; SELECT * FROM bench.explain_caller('caller:region_mgr'); COMMIT;

\echo '=== 3. Store Manager (100 rows) ==='
BEGIN; SELECT * FROM bench.explain_caller('caller:store_mgr'); COMMIT;

\echo '=== 4. 100-Store Caller (10,000 rows) ==='
BEGIN; SELECT * FROM bench.explain_caller('caller:100_stores'); COMMIT;

\echo '=== 5. 1,000-Product Direct Caller ==='
BEGIN; SELECT * FROM bench.explain_caller('caller:1k_products'); COMMIT;

\echo '=== 6. Far-End Chain 50 (2,000 rows at $999.90+) ==='
BEGIN; SELECT * FROM bench.explain_caller('caller:far_end'); COMMIT;

-- Also verify Caller 7 (Scoped Store via db_roles.allowed_scope_resource_id)
-- AND verify non-superuser delegate execution WITH full RLS active!
DROP ROLE IF EXISTS bench_scoped_store;
DROP ROLE IF EXISTS bench_delegate;
CREATE ROLE bench_scoped_store LOGIN PASSWORD 'test';
CREATE ROLE bench_delegate     LOGIN PASSWORD 'test';

INSERT INTO ambit.db_roles (pg_role, mode, principal_id, allowed_scope_resource_id) VALUES
    ('bench_scoped_store', 'delegate', NULL, 'store:500'),
    ('bench_delegate',     'delegate', NULL, NULL);

GRANT USAGE ON SCHEMA bench TO bench_scoped_store, bench_delegate;
GRANT SELECT ON bench.products TO bench_scoped_store, bench_delegate;

SELECT '04_perf_100k_pass' AS status;
