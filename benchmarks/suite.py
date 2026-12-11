#!/usr/bin/env python3
"""Multi-axis plain-SQL Big-O benchmark suite for AmbitDB v0.6.0 (pg_ambit 1.3).

Evaluates two plain-SQL AmbitDB tracks against Native Unindexed PostgreSQL RLS
across six orthogonal Big-O axes (with zero custom @> / <-> query operators):
  - Track 1 (Stateless Backend Mode):
      ambit.index_table(...) + normal CREATE INDEX + 1 normal DB connection
      + WHERE ambit.visible(resource_id, :principal, 'products.read')
        ORDER BY price ASC, id ASC LIMIT :P
  - Track 2 (Scoped Connections & Protected RLS Mode):
      ambit.protect_table(...) + normal CREATE INDEX + set_principal / create_principal_login
      + SELECT ... ORDER BY price ASC, id ASC LIMIT :P
  - Native Unindexed PostgreSQL RLS Baselines:
      1. native_sql_rls: pure vanilla PostgreSQL FORCE RLS policy (inline SQL EXISTS
         interval + group membership join, zero pg_ambit C functions)
      2. plain_rls: unindexed FORCE RLS calling ambit.accessible(...) over standard B-trees
         (matching snapshots 00_baseline..03_ancestor_bloom)

Axes covered:
  1. Table size N scaling (10k, 100k, 1M)
  2. Hierarchy depth D scaling (D=3, D=6, D=12)
  3. Selectivity & tree position: sparse leaf (1 row), early store (store:1),
     uniform mid-tree store, mid-tree far-end (store:200 & mid_far_store),
     20,000-row far-end tail (chain:50), deactivated subtrees (0-row full & 50% partial),
     scoped per-principal login (create_principal_login), leading equality filter, and broad root (1M)
  4. Grant fan-out k scaling (k=1, 8, 10, 50, 64, 100, 200, 256, 500 stores + 10k leaf grants)
  5. Page size P & keyset cursor depth (P=10, 20, 50, 200, page 5 cursor, deep page 100 cursor)
  6. Write, bulk-insert, subtree-move, index-build, storage, and 8-client concurrent insert throughput

Every Track 1 and Track 2 read query asserts via EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)
that PostgreSQL selected Custom Scan (AmbitSubtreeIndexScan), and every read query asserts
100% exact top-P (id, price) equality against an independent ground-truth Euler query.
"""

from __future__ import annotations

import argparse
import concurrent.futures
import json
import os
import platform
import statistics
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

import psycopg

HOST = os.getenv("BENCH_PG_HOST", "localhost")
PORT = int(os.getenv("BENCH_PG_PORT", "15439"))


def conninfo(user: str, dbname: str, password: str | None = None) -> str:
    auth = f"{user}:{password}" if password else user
    return f"postgresql://{auth}@{HOST}:{PORT}/{dbname}"


def get_host_specs() -> dict[str, Any]:
    cpu = platform.processor() or platform.machine()
    cores = os.cpu_count()
    ram_gb: float | None = None
    try:
        if sys.platform == "darwin":
            cpu = subprocess.check_output(
                ["sysctl", "-n", "machdep.cpu.brand_string"], text=True
            ).strip()
            mem_bytes = int(
                subprocess.check_output(["sysctl", "-n", "hw.memsize"], text=True).strip()
            )
            ram_gb = round(mem_bytes / (1024**3), 1)
    except Exception:
        pass
    return {
        "os": f"{platform.system()} {platform.release()}",
        "arch": platform.machine(),
        "cpu": cpu,
        "cpu_cores": cores,
        "ram_gb": ram_gb,
    }


def extract_plan_stats(plan_node: dict[str, Any]) -> dict[str, Any]:
    hit = plan_node.get("Shared Hit Blocks", 0)
    read = plan_node.get("Shared Read Blocks", 0)
    removed = plan_node.get("Rows Removed by Filter", 0)
    indexes: list[str] = []
    providers: list[str] = []
    if "Index Name" in plan_node:
        indexes.append(plan_node["Index Name"])
    if "AmbitIndex" in plan_node:
        indexes.append(plan_node["AmbitIndex"])
    if "Custom Plan Provider" in plan_node:
        providers.append(plan_node["Custom Plan Provider"])
    for child in plan_node.get("Plans", []):
        c = extract_plan_stats(child)
        removed += c["rows_removed"]
        indexes.extend(c["indexes"])
        providers.extend(c["providers"])
    uniq_providers = sorted(set(providers))
    return {
        "shared_hit": hit,
        "shared_read": read,
        "buffers": hit + read,
        "rows_removed": removed,
        "indexes": sorted(set(indexes)),
        "providers": uniq_providers,
        "uses_ambit_scan": "AmbitSubtreeIndexScan" in uniq_providers,
    }


def build_hierarchy_db(
    dbname: str,
    *,
    n_products: int,
    depth: int,
    products_per_store: int = 100,
) -> dict[str, Any]:
    """Create a fresh DB from ambit_template with a parameterized (N, D) hierarchy."""
    t_total = time.perf_counter()
    with psycopg.connect(conninfo("postgres", "postgres"), autocommit=True) as conn:
        conn.execute(f'DROP DATABASE IF EXISTS "{dbname}" WITH (FORCE)')
        conn.execute(f'CREATE DATABASE "{dbname}" TEMPLATE ambit_template')

    timings: dict[str, float] = {}
    with psycopg.connect(conninfo("postgres", dbname), autocommit=True) as conn:
        pg_version = conn.execute("SHOW server_version").fetchone()[0]
        ext_version = conn.execute(
            "SELECT extversion FROM pg_extension WHERE extname = 'pg_ambit'"
        ).fetchone()[0]

        t0 = time.perf_counter()
        conn.execute("CREATE SCHEMA bench;")
        conn.execute("CREATE SCHEMA bench_native;")

        early_store = 1

        if depth == 3:
            # root (1) -> store (S) -> product (N)
            n_stores = n_products // products_per_store
            tail_store_start = max(1, n_stores - max(2, n_stores // 50) + 1)
            far_store_200 = 200 if n_stores >= 400 else max(4, n_stores // 5)
            mid_store = max(3, n_stores // 2 - 1)
            mid_far_store = max(4, n_stores // 2)
            mid_group_id = None
            tail_grant_id = f"store:{tail_store_start}"
            conn.execute("""
                SELECT ambit.define_resource_type('root', '{}');
                SELECT ambit.define_resource_type('store', ARRAY['root']);
                SELECT ambit.define_resource_type('product', ARRAY['store']);
                INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
                VALUES ('root:1', NULL, 'root', 'Global Root', true, 0, 0),
                       ('root:2', NULL, 'root', 'Archive Root', true, 0, 0);
            """)
            conn.execute(
                """
                INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
                SELECT 'store:' || s, 'root:1', 'store', 'Store ' || s, (s <> 2), 0, 0
                FROM generate_series(1, %s::int) s;
                """,
                (n_stores,),
            )
            deact_parent = None
            deact_zero_id = "store:2"
            move_target_parent = "root:2"
            move_subtree_id = f"store:{max(3, min(10, n_stores))}"
            move_expected_products = products_per_store

        elif depth == 6:
            # root -> div -> chain -> region -> store -> product
            n_stores = n_products // products_per_store
            if n_stores == 100:  # 10k
                n_divs, n_chains, n_regions = 2, 10, 20
            elif n_stores == 1000:  # 100k
                n_divs, n_chains, n_regions = 5, 50, 100
            elif n_stores == 10000:  # 1M (exact Paper 2)
                n_divs, n_chains, n_regions = 5, 50, 500
            else:
                n_divs = max(2, min(5, n_stores // 20))
                n_chains = max(n_divs * 2, min(50, n_stores // 10))
                n_regions = max(n_chains * 2, n_stores // 20)

            chains_per_div = max(1, n_chains // n_divs)
            regions_per_chain = max(1, n_regions // n_chains)
            stores_per_region = max(1, n_stores // n_regions)
            tail_store_start = n_stores - (stores_per_region * regions_per_chain) + 1
            mid_region = max(1, n_regions // 2)
            far_store_200 = 200 if n_stores >= 400 else max(15, n_stores // 5)
            mid_store = max(2, n_stores // 2 - 1)
            mid_far_store = max(3, n_stores // 2)
            mid_group_id = f"region:{mid_region}"
            tail_grant_id = f"chain:{n_chains}"
            deact_region = min(2, n_regions)
            deact_parent = f"region:{deact_region}"
            move_subtree_id = f"region:{min(max(3, n_regions // 4), n_regions - 1)}"
            move_target_parent = f"chain:{min(7, max(1, n_chains - 1))}"
            move_expected_products = stores_per_region * products_per_store

            conn.execute("""
                SELECT ambit.define_resource_type('root', '{}');
                SELECT ambit.define_resource_type('div', ARRAY['root']);
                SELECT ambit.define_resource_type('chain', ARRAY['div']);
                SELECT ambit.define_resource_type('region', ARRAY['chain']);
                SELECT ambit.define_resource_type('store', ARRAY['region']);
                SELECT ambit.define_resource_type('product', ARRAY['store']);
                INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
                VALUES ('root:1', NULL, 'root', 'Global Root', true, 0, 0);
            """)
            conn.execute(
                "INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout) "
                "SELECT 'div:' || d, 'root:1', 'div', 'Div ' || d, true, 0, 0 FROM generate_series(1, %s::int) d",
                (n_divs,),
            )
            conn.execute(
                "INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout) "
                "SELECT 'chain:' || c, 'div:' || LEAST(%s, ((c - 1) / %s) + 1), 'chain', 'Chain ' || c, true, 0, 0 "
                "FROM generate_series(1, %s::int) c",
                (n_divs, chains_per_div, n_chains),
            )
            conn.execute(
                "INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout) "
                "SELECT 'region:' || r, 'chain:' || LEAST(%s, ((r - 1) / %s) + 1), 'region', 'Region ' || r, true, 0, 0 "
                "FROM generate_series(1, %s::int) r",
                (n_chains, regions_per_chain, n_regions),
            )
            conn.execute(
                "INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout) "
                "SELECT 'store:' || s, 'region:' || LEAST(%s, ((s - 1) / %s) + 1), 'store', 'Store ' || s, true, 0, 0 "
                "FROM generate_series(1, %s::int) s",
                (n_regions, stores_per_region, n_stores),
            )
            deact_first = (deact_region - 1) * stores_per_region + 1
            deact_half = max(1, stores_per_region // 2)
            conn.execute(
                "UPDATE ambit.resources SET is_active = false "
                "WHERE id IN (SELECT 'store:' || s FROM generate_series(%s::int, %s::int) s)",
                (deact_first, deact_first + deact_half - 1),
            )
            deact_zero_id = f"store:{deact_first}"

        elif depth == 12:
            # Binary tree of levels l0 (root) -> l1 -> ... -> l9 -> store (l10, 1024 stores) -> product (l11, 102,400)
            n_stores = 1024
            n_products = n_stores * products_per_store
            tail_store_start = n_stores - 16 + 1
            far_store_200 = 200
            mid_store = 511
            mid_far_store = 512
            mid_group_id = "l6:32"  # 16 stores = 1,600 products
            tail_grant_id = "l6:64"  # last 16 stores = 1,600 products at far end
            deact_parent = "l6:2"
            deact_zero_id = "store:17"
            move_subtree_id = "l6:10"
            move_target_parent = "l5:3"
            move_expected_products = 16 * products_per_store

            conn.execute("SELECT ambit.define_resource_type('root', '{}');")
            for lv in range(1, 10):
                parent_t = "root" if lv == 1 else f"l{lv - 1}"
                conn.execute(
                    "SELECT ambit.define_resource_type(%s, ARRAY[%s])",
                    (f"l{lv}", parent_t),
                )
            conn.execute("""
                SELECT ambit.define_resource_type('store', ARRAY['l9']);
                SELECT ambit.define_resource_type('product', ARRAY['store']);
                INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
                VALUES ('root:1', NULL, 'root', 'Global Root', true, 0, 0);
            """)
            for lv in range(1, 10):
                cnt = 1 << lv
                parent_prefix = "root" if lv == 1 else f"l{lv - 1}"
                conn.execute(
                    "INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout) "
                    "SELECT %s || i, %s || ((i - 1) / 2 + 1), %s, %s || i, true, 0, 0 "
                    "FROM generate_series(1, %s::int) i",
                    (f"l{lv}:", f"{parent_prefix}:", f"l{lv}", f"L{lv} ", cnt),
                )
            conn.execute(
                "INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout) "
                "SELECT 'store:' || s, 'l9:' || ((s - 1) / 2 + 1), 'store', 'Store ' || s, true, 0, 0 "
                "FROM generate_series(1, %s::int) s",
                (n_stores,),
            )
            conn.execute(
                "UPDATE ambit.resources SET is_active = false "
                "WHERE id IN (SELECT 'store:' || s FROM generate_series(17, 24) s)"
            )
        else:
            raise ValueError(f"Unsupported depth: {depth}")

        conn.execute(
            "INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout) "
            "SELECT 'product:' || p, 'store:' || (((p - 1) / %s) + 1), 'product', 'Product ' || p, true, 0, 0 "
            "FROM generate_series(1, %s::int) p",
            (products_per_store, n_products),
        )
        timings["load_resources_s"] = round(time.perf_counter() - t0, 3)
        resource_count = conn.execute("SELECT count(*) FROM ambit.resources").fetchone()[0]

        t0 = time.perf_counter()
        conn.execute("SELECT ambit.rebuild_euler_tree();")
        timings["rebuild_euler_s"] = round(time.perf_counter() - t0, 3)

        # Application tables (stores + products)
        t0 = time.perf_counter()
        conn.execute("""
            CREATE TABLE bench.stores (
                id          bigint PRIMARY KEY,
                resource_id text NOT NULL UNIQUE REFERENCES ambit.resources(id),
                name        text NOT NULL
            );
            CREATE TABLE bench.products (
                id          bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                store_id    bigint NOT NULL REFERENCES bench.stores(id),
                resource_id text UNIQUE REFERENCES ambit.resources(id),
                price       double precision NOT NULL,
                name        text NOT NULL
            );
        """)
        conn.execute(
            "INSERT INTO bench.stores (id, resource_id, name) "
            "SELECT s, 'store:' || s, 'Store #' || s FROM generate_series(1, %s::int) s",
            (n_stores,),
        )
        # Shift tail_store_start..n_stores, mid_far_store, AND far_store_200 to +1000.0 (far tail of price order)
        conn.execute(
            """
            INSERT INTO bench.products (id, store_id, resource_id, price, name)
            SELECT
                i,
                ((i - 1) / %s) + 1 AS store_id,
                'product:' || i,
                ((i::bigint * 7919) %% 99991)::double precision / 100.0
                    + CASE
                        WHEN (((i - 1) / %s) + 1 >= %s)
                          OR ((((i - 1) / %s) + 1) = %s)
                          OR ((((i - 1) / %s) + 1) = %s)
                        THEN 1000.0
                        ELSE 0.0
                      END,
                'Product #' || i
            FROM generate_series(1, %s::int) i
            """,
            (
                products_per_store,
                products_per_store,
                tail_store_start,
                products_per_store,
                mid_far_store,
                products_per_store,
                far_store_200,
                n_products,
            ),
        )
        conn.execute(
            "SELECT setval(pg_get_serial_sequence('bench.products', 'id'), %s::bigint)",
            (n_products,),
        )
        timings["load_products_s"] = round(time.perf_counter() - t0, 3)

        # Native Unindexed PostgreSQL RLS baseline table (identical rows & standard B-trees, zero Ambit GiST)
        conn.execute("""
            CREATE TABLE bench_native.products (
                id          bigint PRIMARY KEY,
                store_id    bigint NOT NULL,
                resource_id text NOT NULL,
                price       double precision NOT NULL,
                name        text NOT NULL
            );
            INSERT INTO bench_native.products (id, store_id, resource_id, price, name)
            SELECT id, store_id, resource_id, price, name FROM bench.products;
        """)

        t0 = time.perf_counter()
        conn.execute("""
            CREATE INDEX idx_native_price_btree ON bench_native.products (price, id);
            CREATE INDEX idx_native_store_price_btree ON bench_native.products (store_id, price, id);
        """)
        timings["build_btrees_s"] = round(time.perf_counter() - t0, 3)

        # Roles, permissions, principals, groups, and grants
        t0 = time.perf_counter()
        conn.execute("""
            INSERT INTO ambit.permissions (id, resource_type) VALUES
                ('stores.read',     'store'),
                ('products.read',   'product'),
                ('products.create', 'product')
            ON CONFLICT (id) DO UPDATE SET resource_type = EXCLUDED.resource_type;
            SELECT ambit.define_role('reader', ARRAY['stores.read', 'products.read'], 'Reader');
            SELECT ambit.define_role('writer', ARRAY['stores.read', 'products.read', 'products.create'], 'Writer');
        """)

        sparse_leaf_prod = (mid_store - 1) * products_per_store + min(42, products_per_store)
        sparse_leaf_id = f"product:{sparse_leaf_prod}"

        conn.execute("SELECT ambit.grant_role('caller:admin', 'writer', 'root:1');")
        conn.execute("SELECT ambit.grant_role('caller:store_early', 'reader', %s);", (f"store:{early_store}",))
        conn.execute("SELECT ambit.grant_role('caller:store_mid', 'reader', %s);", (f"store:{mid_store}",))
        conn.execute("SELECT ambit.grant_role('caller:store_200_far', 'reader', %s);", (f"store:{far_store_200}",))
        conn.execute("SELECT ambit.grant_role('caller:store_mid_far', 'reader', %s);", (f"store:{mid_far_store}",))
        conn.execute("SELECT ambit.grant_role('caller:tail_far', 'reader', %s);", (tail_grant_id,))
        conn.execute("SELECT ambit.grant_role('caller:sparse_leaf', 'reader', %s);", (sparse_leaf_id,))
        conn.execute("SELECT ambit.grant_role('caller:deact_zero', 'reader', %s);", (deact_zero_id,))

        if mid_group_id:
            # Grant via ambit.group_members to verify automatic C group resolution across Track 1 & Track 2
            conn.execute("SELECT ambit.add_group_member('grp:mid_region_ops', 'caller:mid_group');")
            conn.execute("SELECT ambit.grant_role('grp:mid_region_ops', 'reader', %s);", (mid_group_id,))
        if deact_parent:
            conn.execute("SELECT ambit.grant_role('caller:deact_half', 'reader', %s);", (deact_parent,))
        if depth == 6:
            conn.execute("SELECT ambit.grant_role('caller:div1', 'reader', 'div:1');")

        # Fan-out k sweep: cover both {1, 8, 64, 256} and {1, 10, 50, 100, 200, 500}
        k_candidates = [1, 8, 10, 50, 64, 100, 200, 256, 500]
        k_store_counts = [k for k in k_candidates if k <= n_stores // 2]
        safe_store_span = max(2, tail_store_start - 1)
        for k in k_store_counts:
            cid = f"caller:k_{k}_stores"
            conn.execute("SELECT ambit.upsert_principal(%s, 'user', %s);", (cid, f"{k} stores"))
            if k == 1:
                conn.execute("SELECT ambit.grant_role(%s, 'reader', %s);", (cid, f"store:{mid_store}"))
            else:
                step = max(1, (safe_store_span - 35) // k)
                start = min(35, max(3, safe_store_span - k * step))
                conn.execute(
                    "INSERT INTO ambit.grants (subject_id, role_id, resource_id) "
                    "SELECT %s, 'reader', 'store:' || (%s::int + s * %s::int) FROM generate_series(0, %s::int) s "
                    "ON CONFLICT DO NOTHING",
                    (cid, start, step, k - 1),
                )

        leaf_grant_count = min(10000, max(200, n_products // 100))
        conn.execute(
            "SELECT ambit.upsert_principal('caller:leaf_grants', 'user', %s);",
            (f"{leaf_grant_count:,} single products",),
        )
        leaf_step = max(1, (n_products - 1) // leaf_grant_count)
        conn.execute(
            "INSERT INTO ambit.grants (subject_id, role_id, resource_id) "
            "SELECT 'caller:leaf_grants', 'reader', 'product:' || (1 + i * %s::int) "
            "FROM generate_series(0, %s::int) i ON CONFLICT DO NOTHING",
            (leaf_step, leaf_grant_count - 1),
        )
        conn.execute("SELECT ambit_sys.invalidate_caches();")

        # Database roles for Track 2 delegate and Native RLS baselines
        conn.execute("""
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'bench_delegate') THEN
                    CREATE ROLE bench_delegate LOGIN;
                END IF;
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'bench_scoped_store') THEN
                    CREATE ROLE bench_scoped_store LOGIN;
                END IF;
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'bench_native_sql') THEN
                    CREATE ROLE bench_native_sql LOGIN;
                END IF;
            END $$;
            ALTER ROLE bench_delegate SET statement_timeout = '25s';
            ALTER ROLE bench_native_sql SET statement_timeout = '25s';
        """)
        conn.execute(
            """
            INSERT INTO ambit.db_roles (pg_role, mode, principal_id, allowed_scope_resource_id) VALUES
                ('bench_delegate',     'delegate', NULL, NULL),
                ('bench_native_sql',   'delegate', NULL, NULL),
                ('bench_scoped_store', 'delegate', NULL, %s)
            ON CONFLICT (pg_role) DO UPDATE
                SET mode = EXCLUDED.mode,
                    principal_id = EXCLUDED.principal_id,
                    allowed_scope_resource_id = EXCLUDED.allowed_scope_resource_id
            """,
            (f"store:{mid_store}",),
        )

        # Configure Native Unindexed PostgreSQL FORCE RLS on bench_native.products:
        #   - Policy 1 (TO bench_delegate): ambit.accessible(...) matching snapshots 00..03
        #   - Policy 2 (TO bench_native_sql): pure SQL EXISTS join over hierarchy & group_members
        conn.execute("""
            GRANT USAGE ON SCHEMA bench_native TO bench_delegate, bench_native_sql;
            GRANT SELECT ON bench_native.products TO bench_delegate, bench_native_sql;
            GRANT USAGE ON SCHEMA ambit TO bench_native_sql;
            GRANT SELECT ON ambit.resources, ambit.grants, ambit.role_permissions,
                            ambit.principals, ambit.group_members TO bench_native_sql;

            ALTER TABLE bench_native.products ENABLE ROW LEVEL SECURITY;
            ALTER TABLE bench_native.products FORCE ROW LEVEL SECURITY;

            CREATE POLICY native_accessible_select ON bench_native.products
                FOR SELECT
                TO bench_delegate
                USING (ambit.accessible(resource_id, 'products.read'));

            CREATE POLICY native_sql_select ON bench_native.products
                FOR SELECT
                TO bench_native_sql
                USING (
                    EXISTS (
                        WITH RECURSIVE subjects(id) AS (
                            SELECT p.id
                            FROM ambit.principals p
                            WHERE p.id = pg_catalog.current_setting('app.principal_id', true)
                              AND p.is_active
                              AND (p.expires_at IS NULL OR p.expires_at > now())
                            UNION
                            SELECT gm.group_id
                            FROM ambit.group_members gm
                            JOIN subjects s ON s.id = gm.member_id
                            JOIN ambit.principals gp ON gp.id = gm.group_id
                            WHERE gp.is_active
                              AND (gp.expires_at IS NULL OR gp.expires_at > now())
                        )
                        SELECT 1
                        FROM ambit.resources r
                        WHERE r.id = bench_native.products.resource_id
                          AND r.is_active
                          AND EXISTS (
                              SELECT 1
                              FROM ambit.grants g
                              JOIN subjects s ON s.id = g.subject_id
                              JOIN ambit.role_permissions rp
                                ON rp.role_id = g.role_id
                               AND rp.permission_id = 'products.read'
                              JOIN ambit.resources gr
                                ON gr.id = g.resource_id
                               AND gr.is_active
                              WHERE r.tin BETWEEN gr.tin AND gr.tout
                          )
                          AND NOT EXISTS (
                              SELECT 1
                              FROM ambit.resources d
                              WHERE NOT d.is_active
                                AND r.tin BETWEEN d.tin AND d.tout
                          )
                    )
                );
        """)
        timings["grants_and_rls_s"] = round(time.perf_counter() - t0, 3)

        # Register bench.stores & bench.products for Track 1 (Stateless Mode: zero RLS!)
        conn.execute("""
            SELECT ambit.index_table(
                p_table           => 'bench.stores'::regclass,
                p_resource_column => 'resource_id',
                p_resource_type   => 'store',
                p_owns_resource   => true
            );
            SELECT ambit.index_table(
                p_table           => 'bench.products'::regclass,
                p_resource_column => 'resource_id',
                p_resource_type   => 'product',
                p_owns_resource   => true,
                p_parent_column   => 'store_id',
                p_parent_table    => 'bench.stores'::regclass
            );
        """)

        # Declare normal SQL B-tree indexes on bench.products; pg_ambit's DDL EventTrigger
        # automatically mirrors them into Subtree-Aware Sort+Bloom GiST (ambit_ckey_ops) indexes!
        conn.execute("CREATE INDEX idx_bench_price_btree ON bench.products (price, id);")
        conn.execute("CREATE INDEX idx_bench_store_price_btree ON bench.products (store_id, price, id);")

        price_ckey_idx = conn.execute(
            "SELECT index_name FROM ambit_sys.ckey_indexes "
            "WHERE table_regclass = 'bench.products'::regclass "
            "  AND source_btree_name = 'idx_bench_price_btree'"
        ).fetchone()[0]

        # Compact bulk-backfilled dead tuple versions so heap & GiST indexes contain
        # strictly live rows (matching normal schema-first migration + insert storage),
        # then measure clean single-index sorted GiST build time via REINDEX INDEX.
        t0 = time.perf_counter()
        conn.execute("VACUUM FULL ANALYZE bench.products;")
        conn.execute("VACUUM ANALYZE bench.stores;")
        conn.execute("VACUUM ANALYZE bench_native.products;")
        conn.execute("VACUUM ANALYZE ambit.resources;")
        conn.execute("VACUUM ANALYZE ambit.grants;")
        conn.execute("VACUUM ANALYZE ambit.principals;")
        conn.execute("VACUUM ANALYZE ambit.group_members;")
        timings["vacuum_analyze_s"] = round(time.perf_counter() - t0, 3)

        t0 = time.perf_counter()
        conn.execute(f"REINDEX INDEX bench.{price_ckey_idx};")
        timings["build_gist_s"] = round(time.perf_counter() - t0, 3)
        conn.execute("ANALYZE bench.products;")

        sizes = conn.execute(
            f"""
            SELECT
                pg_relation_size('bench.products'),
                pg_total_relation_size('bench.products'),
                pg_relation_size('bench.{price_ckey_idx}'),
                pg_relation_size('bench.idx_bench_price_btree'),
                pg_relation_size('bench.idx_bench_store_price_btree')
            """
        ).fetchone()

    mb = 1024 * 1024
    timings["setup_total_s"] = round(time.perf_counter() - t_total, 3)
    return {
        "dbname": dbname,
        "postgres_version": pg_version,
        "ext_version": ext_version,
        "n_products": n_products,
        "n_stores": n_stores,
        "resource_count": resource_count,
        "depth": depth,
        "early_store": early_store,
        "far_store_200": far_store_200,
        "mid_store": mid_store,
        "mid_far_store": mid_far_store,
        "mid_group_id": mid_group_id,
        "tail_grant_id": tail_grant_id,
        "sparse_leaf_id": sparse_leaf_id,
        "deact_zero_id": deact_zero_id,
        "deact_parent": deact_parent,
        "move_subtree_id": move_subtree_id,
        "move_target_parent": move_target_parent,
        "move_expected_products": move_expected_products,
        "k_store_counts": k_store_counts,
        "leaf_grant_count": leaf_grant_count,
        "price_ckey_index": price_ckey_idx,
        "timings": timings,
        "storage": {
            "products_heap_mb": round(sizes[0] / mb, 2),
            "products_total_mb": round(sizes[1] / mb, 2),
            "gist_price_index_mb": round(sizes[2] / mb, 2),
            "btree_price_index_mb": round(sizes[3] / mb, 2),
            "btree_store_price_index_mb": round(sizes[4] / mb, 2),
        },
    }


def enable_track2_on_db(meta: dict[str, Any]) -> dict[str, str]:
    """Promote bench.stores and bench.products to Track 2 (FORCE RLS + per-principal login)."""
    dbname = meta["dbname"]
    mid_store = meta["mid_store"]
    with psycopg.connect(conninfo("postgres", dbname), autocommit=True) as conn:
        conn.execute("""
            GRANT USAGE ON SCHEMA bench TO bench_delegate, bench_scoped_store;
            GRANT SELECT ON bench.stores TO bench_delegate, bench_scoped_store;
            GRANT SELECT, INSERT ON bench.products TO bench_delegate;
            GRANT SELECT ON bench.products TO bench_scoped_store;
            GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA bench TO bench_delegate;

            SELECT ambit.protect_table(
                p_table             => 'bench.stores'::regclass,
                p_resource_type     => 'store',
                p_select_permission => 'stores.read',
                p_resource_column   => 'resource_id',
                p_owns_resource     => true
            );
            SELECT ambit.protect_table(
                p_table             => 'bench.products'::regclass,
                p_resource_type     => 'product',
                p_select_permission => 'products.read',
                p_insert_permission => 'products.create',
                p_resource_column   => 'resource_id',
                p_owns_resource     => true,
                p_parent_column     => 'store_id',
                p_parent_table      => 'bench.stores'::regclass
            );
        """)
        login_row = conn.execute(
            """
            SELECT pg_role, password, principal_id, scope_resource_id
            FROM ambit.create_principal_login(
                p_principal_id      => 'caller:admin',
                p_scope_resource_id => %s,
                p_read_only         => true
            )
            """,
            (f"store:{mid_store}",),
        ).fetchone()
        conn.execute("ANALYZE bench.products;")
    return {
        "pg_role": login_row[0],
        "password": login_row[1],
        "principal_id": login_row[2],
        "scope_resource_id": login_row[3],
    }


def reference_page(
    dbname: str,
    principal: str,
    *,
    limit: int = 20,
    cursor_val: float | None = None,
    cursor_id: int | None = None,
    scope_resource: str | None = None,
    store_filter: int | None = None,
) -> list[tuple[int, float]]:
    """Ground-truth page computed via pure Euler interval algebra + recursive group expansion."""
    with psycopg.connect(conninfo("postgres", dbname), autocommit=True) as conn:
        params: list[Any] = [principal]
        scope_cte = ""
        scope_join = ""
        scope_cond = ""
        if scope_resource:
            scope_cte = ", sc AS (SELECT tin, tout FROM ambit.resources WHERE id = %s AND is_active)"
            scope_join = "CROSS JOIN sc"
            scope_cond = "AND r.tin >= sc.tin AND r.tin <= sc.tout"
            params.append(scope_resource)

        store_cond = f"AND p.store_id = {int(store_filter)}" if store_filter is not None else ""
        cursor_cond = ""
        if cursor_val is not None and cursor_id is not None:
            cursor_cond = "AND (p.price, p.id) > (%s::double precision, %s::bigint)"
            params.extend([cursor_val, cursor_id])

        sql = f"""
            WITH RECURSIVE subjects(id) AS (
                SELECT pr.id
                FROM ambit.principals pr
                WHERE pr.id = %s
                  AND pr.is_active
                  AND (pr.expires_at IS NULL OR pr.expires_at > now())
                UNION
                SELECT gm.group_id
                FROM ambit.group_members gm
                JOIN subjects s ON s.id = gm.member_id
                JOIN ambit.principals gp ON gp.id = gm.group_id
                WHERE gp.is_active
                  AND (gp.expires_at IS NULL OR gp.expires_at > now())
            ),
            granted AS (
                SELECT DISTINCT gr.tin, gr.tout
                FROM ambit.grants g
                JOIN subjects s ON s.id = g.subject_id
                JOIN ambit.role_permissions rp ON rp.role_id = g.role_id AND rp.permission_id = 'products.read'
                JOIN ambit.resources gr ON gr.id = g.resource_id AND gr.is_active
            ),
            inactive AS (
                SELECT tin, tout FROM ambit.resources WHERE NOT is_active
            )
            {scope_cte}
            SELECT p.id, p.price
            FROM bench.products p
            JOIN ambit.resources r ON r.id = p.resource_id
            {scope_join}
            WHERE r.is_active
              {scope_cond}
              {store_cond}
              {cursor_cond}
              AND EXISTS (SELECT 1 FROM granted g WHERE r.tin >= g.tin AND r.tin <= g.tout)
              AND NOT EXISTS (SELECT 1 FROM inactive d WHERE r.tin >= d.tin AND r.tin <= d.tout)
            ORDER BY p.price ASC, p.id ASC
            LIMIT {int(limit)}
        """
        rows = conn.execute(sql, params).fetchall()
        return [(int(r[0]), round(float(r[1]), 4)) for r in rows]


def make_track1_sql(
    *,
    limit: int = 20,
    cursor_val: float | None = None,
    cursor_id: int | None = None,
    store_filter: int | None = None,
) -> str:
    """Plain SQL query for Track 1 Stateless Mode (zero RLS, zero @> / <-> operators)."""
    conds = []
    if store_filter is not None:
        conds.append(f"p.store_id = {int(store_filter)}")
    conds.append("ambit.visible(p.resource_id, %s, 'products.read')")
    if cursor_val is not None and cursor_id is not None:
        conds.append(
            f"(p.price, p.id) > ({cursor_val!r}::double precision, {int(cursor_id)}::bigint)"
        )
    where = "WHERE " + " AND ".join(conds)
    return f"""
        SELECT p.id, p.price, p.name
        FROM bench.products p
        {where}
        ORDER BY p.price ASC, p.id ASC
        LIMIT {int(limit)}
    """


def make_plain_sql(
    *,
    table: str = "bench.products",
    limit: int = 20,
    cursor_val: float | None = None,
    cursor_id: int | None = None,
    store_filter: int | None = None,
) -> str:
    """Plain unmodified SQL query for Track 2 RLS and Native PostgreSQL RLS baselines."""
    conds = []
    if store_filter is not None:
        conds.append(f"p.store_id = {int(store_filter)}")
    if cursor_val is not None and cursor_id is not None:
        conds.append(
            f"(p.price, p.id) > ({cursor_val!r}::double precision, {int(cursor_id)}::bigint)"
        )
    where = ("WHERE " + " AND ".join(conds)) if conds else ""
    return f"""
        SELECT p.id, p.price, p.name
        FROM {table} p
        {where}
        ORDER BY p.price ASC, p.id ASC
        LIMIT {int(limit)}
    """


def measure_query(
    dbname: str,
    *,
    mode: str,
    principal: str,
    sql: str,
    pg_role: str | None = None,
    pg_password: str | None = None,
    require_ambit_scan: bool = False,
    warmups: int = 2,
    runs: int = 5,
    timeout_ms: int = 25000,
) -> dict[str, Any]:
    """Measure a read query in Track 1, Track 2 (delegate or direct login), or Native RLS."""
    if mode == "track1":
        role = pg_role or "postgres"
        params: tuple[Any, ...] = (principal,)
    elif mode == "track2_delegate":
        role = pg_role or "bench_delegate"
        params = ()
    elif mode == "track2_login":
        assert pg_role is not None
        role = pg_role
        params = ()
    elif mode == "native_sql_rls":
        role = "bench_native_sql"
        params = ()
    elif mode == "plain_rls":
        role = pg_role or "bench_delegate"
        params = ()
    else:
        raise ValueError(f"Unknown measure_query mode: {mode}")

    with psycopg.connect(conninfo(role, dbname, pg_password), autocommit=True) as conn:
        rows_result: list[tuple[int, float]] | None = None
        exec_times: list[float] = []
        plan_times: list[float] = []
        last_stats: dict[str, Any] = {}
        timed_out = False

        total_iters = warmups + runs
        i = 0
        while i < total_iters:
            try:
                with conn.transaction():
                    conn.execute("SET TRANSACTION READ ONLY")
                    if mode in ("track2_delegate", "plain_rls"):
                        conn.execute("SELECT ambit.set_principal(%s)", (principal,))
                    elif mode == "native_sql_rls":
                        conn.execute("SELECT pg_catalog.set_config('app.principal_id', %s, true)", (principal,))

                    plan_json = conn.execute(
                        f"EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) {sql}",
                        params,
                    ).fetchone()[0][0]
                    if i == 0:
                        rows = conn.execute(sql, params).fetchall()
                        rows_result = [(int(r[0]), round(float(r[1]), 4)) for r in rows]
            except psycopg.errors.QueryCanceled:
                timed_out = True
                break

            exec_ms = float(plan_json["Execution Time"])
            plan_ms = float(plan_json["Planning Time"])
            stats = extract_plan_stats(plan_json["Plan"])

            if require_ambit_scan:
                assert stats["uses_ambit_scan"], (
                    f"[{dbname}] {mode} ({principal}) did NOT select AmbitSubtreeIndexScan! "
                    f"Plan stats: {stats}"
                )
            else:
                assert not stats["uses_ambit_scan"], (
                    f"[{dbname}] baseline {mode} ({principal}) unexpectedly used AmbitSubtreeIndexScan!"
                )

            if i == 0 and exec_ms > 800:
                exec_times.append(exec_ms)
                plan_times.append(plan_ms)
                last_stats = stats
                break
            if i == 0 and exec_ms > 300:
                warmups = 1
                runs = 3
                total_iters = warmups + runs

            if i >= warmups:
                exec_times.append(exec_ms)
                plan_times.append(plan_ms)
                last_stats = stats
            i += 1

    if timed_out:
        return {
            "timed_out": True,
            "median_ms": None,
            "planning_ms": None,
            "buffers": None,
            "shared_hit": None,
            "shared_read": None,
            "rows_removed": None,
            "indexes": [],
            "uses_ambit_scan": False,
            "rows": rows_result,
        }

    return {
        "timed_out": False,
        "median_ms": round(statistics.median(exec_times), 3),
        "planning_ms": round(statistics.median(plan_times), 3),
        "buffers": last_stats["buffers"],
        "shared_hit": last_stats["shared_hit"],
        "shared_read": last_stats["shared_read"],
        "rows_removed": last_stats["rows_removed"],
        "indexes": last_stats["indexes"],
        "uses_ambit_scan": last_stats["uses_ambit_scan"],
        "rows": rows_result,
    }


def measure_writes_and_concurrency(meta: dict[str, Any]) -> dict[str, Any]:
    dbname = meta["dbname"]

    with psycopg.connect(conninfo("postgres", dbname), autocommit=True) as admin_conn:
        active_ids = [
            int(r[0])
            for r in admin_conn.execute(
                "SELECT s.id FROM bench.stores s JOIN ambit.resources r ON r.id = s.resource_id "
                "WHERE r.is_active ORDER BY s.id"
            ).fetchall()
        ]
    mid_idx = len(active_ids) // 2

    # 1a. Track 1 stateless 1-row insert (normal DB connection, zero set_principal)
    t1_single_ms: list[float] = []
    with psycopg.connect(conninfo("postgres", dbname), autocommit=True) as conn:
        for i in range(10):
            store_id = active_ids[(mid_idx + i) % len(active_ids)]
            t0 = time.perf_counter()
            with conn.transaction():
                conn.execute(
                    "INSERT INTO bench.products (store_id, price, name) VALUES (%s, %s, %s)",
                    (store_id, 39.50 + i * 0.01, f"Track1 Single #{i}"),
                )
            t1_single_ms.append((time.perf_counter() - t0) * 1000.0)

    # 1b. Track 2 delegate 1-row insert (median of 10)
    single_ms: list[float] = []
    with psycopg.connect(conninfo("bench_delegate", dbname), autocommit=True) as conn:
        for i in range(10):
            store_id = active_ids[(mid_idx + 10 + i) % len(active_ids)]
            t0 = time.perf_counter()
            with conn.transaction():
                conn.execute("SELECT ambit.set_principal('caller:admin')")
                conn.execute(
                    "INSERT INTO bench.products (store_id, price, name) VALUES (%s, %s, %s)",
                    (store_id, 42.50 + i * 0.01, f"Single #{i}"),
                )
            single_ms.append((time.perf_counter() - t0) * 1000.0)

    # 2. Bulk insert 1,000 products in 1 transaction across 10 active stores
    bulk_stores = [active_ids[(mid_idx + i) % len(active_ids)] for i in range(10)]
    with psycopg.connect(conninfo("bench_delegate", dbname), autocommit=True) as conn:
        t0 = time.perf_counter()
        with conn.transaction():
            conn.execute("SELECT ambit.set_principal('caller:admin')")
            conn.execute(
                """
                INSERT INTO bench.products (store_id, price, name)
                SELECT (%s::bigint[])[1 + (i %% 10)], ((i * 31) %% 50000)::double precision / 100.0, 'Bulk #' || i
                FROM generate_series(1, 1000) i
                """,
                (bulk_stores,),
            )
        bulk_1000_ms = (time.perf_counter() - t0) * 1000.0

    # 3. 8-client concurrent parallel inserts into 8 distinct active stores (50 rows per worker = 400 total)
    n_workers = 8
    rows_per_worker = 50
    stride = max(1, len(active_ids) // n_workers)
    worker_stores = [active_ids[(i * stride) % len(active_ids)] for i in range(n_workers)]

    def worker_insert(idx: int, store_id: int) -> float:
        t_start = time.perf_counter()
        with psycopg.connect(conninfo("bench_delegate", dbname), autocommit=True) as wconn:
            for j in range(rows_per_worker):
                with wconn.transaction():
                    wconn.execute("SELECT ambit.set_principal('caller:admin')")
                    wconn.execute(
                        "INSERT INTO bench.products (store_id, price, name) VALUES (%s, %s, %s)",
                        (store_id, 77.0 + j * 0.1, f"Conc w{idx} #{j}"),
                    )
        return (time.perf_counter() - t_start) * 1000.0

    t0 = time.perf_counter()
    with concurrent.futures.ThreadPoolExecutor(max_workers=n_workers) as pool:
        futs = [pool.submit(worker_insert, i, worker_stores[i]) for i in range(n_workers)]
        worker_latencies = [f.result() for f in futs]
    conc_wall_ms = (time.perf_counter() - t0) * 1000.0
    conc_total_rows = n_workers * rows_per_worker
    conc_rows_per_sec = round(conc_total_rows / (conc_wall_ms / 1000.0), 1)

    # 4. Subtree move
    move_id = meta["move_subtree_id"]
    move_target = meta["move_target_parent"]
    with psycopg.connect(conninfo("postgres", dbname), autocommit=True) as conn:
        t0 = time.perf_counter()
        with conn.transaction():
            conn.execute(
                "UPDATE ambit.resources SET parent_id = %s WHERE id = %s",
                (move_target, move_id),
            )
        move_ms = (time.perf_counter() - t0) * 1000.0

    return {
        "track1_insert_1_ms": round(statistics.median(t1_single_ms), 2),
        "insert_1_ms": round(statistics.median(single_ms), 2),
        "insert_1000_tx_ms": round(bulk_1000_ms, 2),
        "concurrent_8w_400rows_wall_ms": round(conc_wall_ms, 2),
        "concurrent_8w_rows_per_sec": conc_rows_per_sec,
        "concurrent_8w_worker_median_ms": round(statistics.median(worker_latencies), 2),
        "move_subtree_id": move_id,
        "move_expected_products": meta["move_expected_products"],
        "move_subtree_ms": round(move_ms, 2),
    }


def run_ablation_on_db(meta: dict[str, Any]) -> list[dict[str, Any]]:
    """Run controlled pruning ablation across full / euler_only / sort_only on plain SQL."""
    dbname = meta["dbname"]
    with psycopg.connect(conninfo("postgres", dbname), autocommit=True) as conn:
        has_guc = (
            conn.execute(
                "SELECT 1 FROM pg_settings WHERE name = 'ambit.gist_prune_mode'"
            ).fetchone()
            is not None
        )
    if not has_guc:
        return []

    ablation_callers = [
        ("Administrator", "caller:admin"),
        ("Region manager", "caller:mid_group"),
        ("Store manager (mid)", "caller:store_mid"),
        (f"Far-end store (store:{meta['far_store_200']})", "caller:store_200_far"),
        ("Far-end mid-tree store", "caller:store_mid_far"),
        ("Far-end high-tin tail", "caller:tail_far"),
        ("100 stores", "caller:k_100_stores"),
    ]
    results = []
    t2_sql = make_plain_sql(table="bench.products", limit=20)
    nat_sql = make_plain_sql(table="bench_native.products", limit=20)

    for label, principal in ablation_callers:
        ref = reference_page(dbname, principal, limit=20)
        entry: dict[str, Any] = {"caller": label, "modes": {}}
        for mode in ("full", "euler_only", "sort_only"):
            with psycopg.connect(conninfo("postgres", dbname), autocommit=True) as admin_conn:
                admin_conn.execute(f"ALTER DATABASE \"{dbname}\" SET ambit.gist_prune_mode = '{mode}'")
            r = measure_query(
                dbname,
                mode="track2_delegate",
                principal=principal,
                sql=t2_sql,
                require_ambit_scan=True,
                warmups=1,
                runs=5,
            )
            assert r["rows"] == ref, f"Ablation mismatch ({mode}) for {label}!"
            r.pop("rows", None)
            entry["modes"][mode] = r
        with psycopg.connect(conninfo("postgres", dbname), autocommit=True) as admin_conn:
            admin_conn.execute(f'ALTER DATABASE "{dbname}" RESET ambit.gist_prune_mode')

        nsql_r = measure_query(
            dbname,
            mode="native_sql_rls",
            principal=principal,
            sql=nat_sql,
            require_ambit_scan=False,
            warmups=1,
            runs=3,
        )
        nsql_r.pop("rows", None)
        entry["modes"]["native_sql_rls"] = nsql_r

        pr = measure_query(
            dbname,
            mode="plain_rls",
            principal=principal,
            sql=nat_sql,
            require_ambit_scan=False,
            warmups=1,
            runs=3,
        )
        pr.pop("rows", None)
        entry["modes"]["plain_rls"] = pr
        results.append(entry)
    return results


def run_db_suite(
    dbname: str,
    *,
    n_products: int,
    depth: int,
    run_plain_rls: bool = True,
    run_ablation: bool = False,
) -> dict[str, Any]:
    print(f"\n==> [{dbname}] Building hierarchy N={n_products:,}, D={depth} ...")
    meta = build_hierarchy_db(dbname, n_products=n_products, depth=depth)
    print(
        f"    Built in {meta['timings']['setup_total_s']}s "
        f"(Mirrored GiST build={meta['timings']['build_gist_s']}s, GiST={meta['storage']['gist_price_index_mb']} MB, "
        f"B-tree={meta['storage']['btree_price_index_mb']} MB, ext={meta['ext_version']})"
    )

    # 1. Define Axis 3 Read Scenarios (selectivity + tree position + deactivations + scoped)
    read_specs: list[dict[str, Any]] = [
        {"name": "Administrator (100%)", "principal": "caller:admin", "plain": run_plain_rls, "native_sql": True},
    ]
    if depth == 6:
        read_specs.append(
            {"name": "Division (~20%)", "principal": "caller:div1", "plain": run_plain_rls, "native_sql": True}
        )
    if meta["mid_group_id"]:
        read_specs.append(
            {"name": f"Mid-level ({meta['mid_group_id']})", "principal": "caller:mid_group", "plain": run_plain_rls, "native_sql": True}
        )
    read_specs.extend([
        {"name": "Early store (store:1)", "principal": "caller:store_early", "plain": False, "native_sql": True},
        {"name": "Store (mid, uniform)", "principal": "caller:store_mid", "plain": run_plain_rls, "native_sql": True},
        {"name": f"Far-end store (store:{meta['far_store_200']})", "principal": "caller:store_200_far", "plain": False, "native_sql": True},
        {"name": "Far-end mid-tree store", "principal": "caller:store_mid_far", "plain": run_plain_rls, "native_sql": True},
        {"name": "Far-end high-tin tail", "principal": "caller:tail_far", "plain": run_plain_rls, "native_sql": True},
        {"name": "Sparse single leaf (1 row)", "principal": "caller:sparse_leaf", "plain": False, "native_sql": True},
        {"name": "Deactivated subtree (0 rows)", "principal": "caller:deact_zero", "plain": False, "native_sql": True},
        {"name": "Scoped DB role (1 store)", "principal": "caller:admin", "scope": f"store:{meta['mid_store']}", "track1": False, "use_direct_login": True, "plain": False, "native_sql": False},
        {"name": "Scoped store SQL filter", "principal": "caller:store_mid", "store_filter": meta["mid_store"], "plain": run_plain_rls, "native_sql": True},
    ])
    if meta["deact_parent"]:
        read_specs.append(
            {"name": "Deactivated 50% subtree", "principal": "caller:deact_half", "plain": False, "native_sql": True}
        )

    # 2. Pre-compute ground truth pages & Pagination specs before running Track 1 & Track 2
    read_refs: dict[str, list[tuple[int, float]]] = {}
    for sp in read_specs:
        read_refs[sp["name"]] = reference_page(
            dbname,
            sp["principal"],
            limit=20,
            scope_resource=sp.get("scope"),
            store_filter=sp.get("store_filter"),
        )

    k_refs: dict[tuple[str, int], tuple[str, list[tuple[int, float]]]] = {}
    for k in meta["k_store_counts"]:
        princ = f"caller:k_{k}_stores"
        k_refs[("stores", k)] = (princ, reference_page(dbname, princ, limit=20))
    k_refs[("single_products", meta["leaf_grant_count"])] = (
        "caller:leaf_grants",
        reference_page(dbname, "caller:leaf_grants", limit=20),
    )

    page_princ = "caller:mid_group" if meta["mid_group_id"] else "caller:store_mid"
    deep_princ = (
        "caller:mid_group"
        if (meta["mid_group_id"] and n_products >= 1_000_000)
        else ("caller:div1" if depth == 6 else "caller:admin")
    )
    page_specs: list[dict[str, Any]] = [
        {"label": "P=10 (page 1)", "limit": 10, "page": 1, "principal": page_princ, "cval": None, "cid": None},
        {"label": "P=20 (page 1)", "limit": 20, "page": 1, "principal": page_princ, "cval": None, "cid": None},
        {"label": "P=50 (page 1)", "limit": 50, "page": 1, "principal": page_princ, "cval": None, "cid": None},
        {"label": "P=200 (page 1)", "limit": 200, "page": 1, "principal": page_princ, "cval": None, "cid": None},
    ]
    first80 = reference_page(dbname, page_princ, limit=80)
    if len(first80) == 80:
        cid80, cval80 = first80[-1]
        page_specs.insert(
            2,
            {"label": "P=20 (page 5 cursor)", "limit": 20, "page": 5, "principal": page_princ, "cval": cval80, "cid": cid80},
        )
    first1980 = reference_page(dbname, deep_princ, limit=1980)
    if len(first1980) == 1980:
        cid1980, cval1980 = first1980[-1]
        page_specs.append(
            {"label": "P=20 (deep page 100 cursor)", "limit": 20, "page": 100, "principal": deep_princ, "cval": cval1980, "cid": cid1980}
        )
    for psp in page_specs:
        psp["ref"] = reference_page(
            dbname,
            psp["principal"],
            limit=psp["limit"],
            cursor_val=psp["cval"],
            cursor_id=psp["cid"],
        )

    # =========================================================================
    # PHASE A: Track 1 (Stateless Backend Mode — 1 normal connection, ZERO RLS)
    # =========================================================================
    t1_reads: dict[str, dict[str, Any] | None] = {}
    for sp in read_specs:
        if not sp.get("track1", True):
            t1_reads[sp["name"]] = None
            continue
        t1_sql = make_track1_sql(limit=20, store_filter=sp.get("store_filter"))
        res = measure_query(
            dbname,
            mode="track1",
            principal=sp["principal"],
            sql=t1_sql,
            require_ambit_scan=True,
        )
        assert res["rows"] == read_refs[sp["name"]], f"[{dbname}] Track 1 mismatch for {sp['name']}!"
        res.pop("rows", None)
        t1_reads[sp["name"]] = res

    t1_ks: dict[tuple[str, int], dict[str, Any]] = {}
    for key, (princ, ref) in k_refs.items():
        res = measure_query(
            dbname,
            mode="track1",
            principal=princ,
            sql=make_track1_sql(limit=20),
            require_ambit_scan=True,
        )
        assert res["rows"] == ref, f"[{dbname}] Track 1 k={key} mismatch!"
        res.pop("rows", None)
        t1_ks[key] = res

    t1_pages: dict[str, dict[str, Any]] = {}
    for psp in page_specs:
        res = measure_query(
            dbname,
            mode="track1",
            principal=psp["principal"],
            sql=make_track1_sql(limit=psp["limit"], cursor_val=psp["cval"], cursor_id=psp["cid"]),
            require_ambit_scan=True,
        )
        assert res["rows"] == psp["ref"], f"[{dbname}] Track 1 pagination {psp['label']} mismatch!"
        res.pop("rows", None)
        t1_pages[psp["label"]] = res

    # =========================================================================
    # PHASE B: Track 2 (Scoped Connections & FORCE RLS) + Native RLS Baselines
    # =========================================================================
    scoped_login = enable_track2_on_db(meta)

    read_results = []
    for sp in read_specs:
        sf = sp.get("store_filter")
        ref = read_refs[sp["name"]]
        t2_sql = make_plain_sql(table="bench.products", limit=20, store_filter=sf)

        if sp.get("use_direct_login"):
            t2_res = measure_query(
                dbname,
                mode="track2_login",
                principal=sp["principal"],
                pg_role=scoped_login["pg_role"],
                pg_password=scoped_login["password"],
                sql=t2_sql,
                require_ambit_scan=True,
            )
        else:
            t2_res = measure_query(
                dbname,
                mode="track2_delegate",
                principal=sp["principal"],
                pg_role=sp.get("role", "bench_delegate"),
                sql=t2_sql,
                require_ambit_scan=True,
            )
        assert t2_res["rows"] == ref, f"[{dbname}] Track 2 mismatch for {sp['name']}!"
        t2_res.pop("rows", None)

        nsql_res = None
        if sp.get("native_sql"):
            nat_sql = make_plain_sql(table="bench_native.products", limit=20, store_filter=sf)
            nsql_res = measure_query(
                dbname,
                mode="native_sql_rls",
                principal=sp["principal"],
                sql=nat_sql,
                require_ambit_scan=False,
            )
            if not nsql_res["timed_out"] and nsql_res["rows"] is not None:
                assert nsql_res["rows"] == ref, f"[{dbname}] Native SQL RLS mismatch for {sp['name']}!"
            nsql_res.pop("rows", None)

        p_res = None
        if sp.get("plain"):
            nat_sql = make_plain_sql(table="bench_native.products", limit=20, store_filter=sf)
            p_res = measure_query(
                dbname,
                mode="plain_rls",
                principal=sp["principal"],
                sql=nat_sql,
                require_ambit_scan=False,
            )
            if not p_res["timed_out"] and p_res["rows"] is not None:
                assert p_res["rows"] == ref, f"[{dbname}] Plain RLS mismatch for {sp['name']}!"
            p_res.pop("rows", None)

        t1_res = t1_reads[sp["name"]]
        read_results.append(
            {
                "name": sp["name"],
                "track1": t1_res,
                "track2": t2_res,
                "ambit_gist": t2_res,
                "native_sql_rls": nsql_res,
                "plain_rls": p_res,
            }
        )
        t1_txt = f"T1={t1_res['median_ms']:6.3f}ms ({t1_res['buffers']:4d}b)" if t1_res else "T1=   n/a (direct login)"
        ns_txt = f" | NatSQL={nsql_res['median_ms']:7.3f}ms" if (nsql_res and not nsql_res["timed_out"]) else ""
        p_txt = f" | Plain={p_res['median_ms']:8.3f}ms" if (p_res and not p_res["timed_out"]) else ""
        print(
            f"    [Read] {sp['name']:30s} {t1_txt} | "
            f"T2={t2_res['median_ms']:6.3f}ms ({t2_res['buffers']:4d}b){ns_txt}{p_txt}"
        )

    # Axis 4: k-grant sweep + leaf grants
    k_results = []
    for key, (princ, ref) in k_refs.items():
        kind, k = key
        t2_res = measure_query(
            dbname,
            mode="track2_delegate",
            principal=princ,
            sql=make_plain_sql(table="bench.products", limit=20),
            require_ambit_scan=True,
        )
        assert t2_res["rows"] == ref, f"[{dbname}] Track 2 k={key} mismatch!"
        t2_res.pop("rows", None)
        t1_res = t1_ks[key]
        k_results.append(
            {
                "k": k,
                "kind": kind,
                "track1": t1_res,
                "track2": t2_res,
                "ambit_gist": t2_res,
            }
        )
        print(
            f"    [k-sweep] k={k:5d} {kind:15s} "
            f"T1={t1_res['median_ms']:6.3f}ms ({t1_res['buffers']:4d}b) | "
            f"T2={t2_res['median_ms']:6.3f}ms ({t2_res['buffers']:4d}b)"
        )

    # Axis 5: Page size P & keyset cursor pagination
    page_results = []
    for psp in page_specs:
        t2_res = measure_query(
            dbname,
            mode="track2_delegate",
            principal=psp["principal"],
            sql=make_plain_sql(
                table="bench.products",
                limit=psp["limit"],
                cursor_val=psp["cval"],
                cursor_id=psp["cid"],
            ),
            require_ambit_scan=True,
        )
        assert t2_res["rows"] == psp["ref"], f"[{dbname}] Track 2 pagination {psp['label']} mismatch!"
        t2_res.pop("rows", None)
        t1_res = t1_pages[psp["label"]]
        page_results.append(
            {
                "label": psp["label"],
                "limit": psp["limit"],
                "page": psp["page"],
                "track1": t1_res,
                "track2": t2_res,
                "ambit_gist": t2_res,
            }
        )
        print(
            f"    [Page] {psp['label']:28s} "
            f"T1={t1_res['median_ms']:6.3f}ms ({t1_res['buffers']:4d}b) | "
            f"T2={t2_res['median_ms']:6.3f}ms ({t2_res['buffers']:4d}b)"
        )

    ablation_results = run_ablation_on_db(meta) if run_ablation else []
    if ablation_results:
        print("    [Ablation] completed across full / euler_only / sort_only / native_sql_rls / plain_rls")

    # Axis 6: Writes, concurrency, subtree move (runs last since it mutates data)
    writes = measure_writes_and_concurrency(meta)
    print(
        f"    [Writes] T1 1-row={writes['track1_insert_1_ms']}ms | T2 1-row={writes['insert_1_ms']}ms | "
        f"1k-tx={writes['insert_1000_tx_ms']}ms | "
        f"8w-conc={writes['concurrent_8w_rows_per_sec']} rows/s ({writes['concurrent_8w_400rows_wall_ms']}ms) | "
        f"move={writes['move_subtree_ms']}ms ({writes['move_expected_products']} prods)"
    )

    # Revoke temporary per-principal login and drop temp DB to keep container disk usage low
    with psycopg.connect(conninfo("postgres", dbname), autocommit=True) as conn:
        conn.execute("SELECT ambit.revoke_principal_login('caller:admin');")
    with psycopg.connect(conninfo("postgres", "postgres"), autocommit=True) as conn:
        conn.execute(f'DROP DATABASE IF EXISTS "{dbname}" WITH (FORCE)')

    return {
        "meta": meta,
        "reads": read_results,
        "k_sweep": k_results,
        "pagination": page_results,
        "ablation": ablation_results,
        "writes": writes,
    }


def main() -> None:
    parser = argparse.ArgumentParser(description="AmbitDB v0.6.0 Two-Track Plain-SQL Multi-Axis Benchmark Suite")
    parser.add_argument("--mode", choices=["quick", "full"], default="full")
    parser.add_argument("--label", default="04_two_track_v060", help="Label for this snapshot")
    parser.add_argument("--out", required=True, help="Output JSON path")
    parser.add_argument("--ablation", action="store_true", help="Run pruning ablation on largest DB")
    args = parser.parse_args()

    t_all = time.perf_counter()
    configs: list[tuple[str, int, int, bool, bool]] = [
        ("bench_10k_d6", 10_000, 6, True, False),
        ("bench_100k_d3", 100_000, 3, False, False),
        ("bench_100k_d6", 100_000, 6, True, args.ablation and args.mode == "quick"),
        ("bench_100k_d12", 102_400, 12, False, False),
    ]
    if args.mode == "full":
        configs.append(("bench_1m_d6", 1_000_000, 6, True, args.ablation))

    datasets: dict[str, Any] = {}
    for dbname, n, d, plain, abl in configs:
        datasets[dbname] = run_db_suite(dbname, n_products=n, depth=d, run_plain_rls=plain, run_ablation=abl)

    out_payload = {
        "label": args.label,
        "mode": args.mode,
        "timestamp_utc": datetime.now(timezone.utc).strftime("%Y-%m-%d %H:%M:%S UTC"),
        "total_wall_s": round(time.perf_counter() - t_all, 2),
        "host": get_host_specs(),
        "datasets": datasets,
    }
    out_path = Path(args.out)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(json.dumps(out_payload, indent=2) + "\n", encoding="utf-8")
    print(f"\nSaved multi-axis snapshot to {out_path} in {out_payload['total_wall_s']}s")


if __name__ == "__main__":
    main()
