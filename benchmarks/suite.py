#!/usr/bin/env python3
"""Multi-axis Big-O benchmark suite for AmbitDB (pg_ambit).

Evaluates AmbitDB GiST + FORCE RLS vs Plain Postgres RLS across six orthogonal axes:
  1. Table size N scaling (10k, 100k, 1M)
  2. Hierarchy depth D scaling (D=3, D=6, D=12)
  3. Access density/selectivity (sigma) & adversarial position (high-tin tail vs mid-tree far-end & deactivations)
  4. Grant fan-out k scaling (k=1..500 stores + direct leaf grants)
  5. Page size P & keyset cursor depth (P=20 page 1, P=20 page 5, P=200)
  6. Write, bulk-insert, subtree-move, index-build, storage, and 8-client concurrent insert throughput

Every read benchmark verifies 100% exact top-P equality against an independent ground-truth query.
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
PORT = int(os.getenv("BENCH_PG_PORT", "55433"))


def conninfo(user: str, dbname: str) -> str:
    return f"postgresql://{user}@{HOST}:{PORT}/{dbname}"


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
    if "Index Name" in plan_node:
        indexes.append(plan_node["Index Name"])
    for child in plan_node.get("Plans", []):
        c = extract_plan_stats(child)
        removed += c["rows_removed"]
        indexes.extend(c["indexes"])
    return {
        "shared_hit": hit,
        "shared_read": read,
        "buffers": hit + read,
        "rows_removed": removed,
        "indexes": sorted(set(indexes)),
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

        if depth == 3:
            # root (1) -> store (S) -> product (N)
            n_stores = n_products // products_per_store
            tail_store_start = max(1, n_stores - max(2, n_stores // 50) + 1)
            mid_store = max(2, n_stores // 2 - 1)
            mid_far_store = max(3, n_stores // 2)
            mid_group_id = None
            tail_grant_id = f"store:{tail_store_start}"
            conn.execute("""
                INSERT INTO ambit.resource_types (id, allowed_parents) VALUES
                    ('root',    '{}'),
                    ('store',   ARRAY['root']),
                    ('product', ARRAY['store']);
                INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
                VALUES ('root:1', NULL, 'root', 'Global Root', true, 0, 0),
                       ('root:2', NULL, 'root', 'Archive Root', true, 0, 0);
            """)
            conn.execute(
                """
                INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
                SELECT 'store:' || s, 'root:1', 'store', 'Store ' || s, true, 0, 0
                FROM generate_series(1, %s::int) s;
                """,
                (n_stores,),
            )
            deact_parent = None
            move_target_parent = "root:2"
            move_subtree_id = f"store:{max(1, min(10, n_stores))}"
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
            # Choose mid_store and mid_far_store safely outside deact_region and tail chain
            mid_store = max(2, n_stores // 2 - 1)
            mid_far_store = max(3, n_stores // 2)
            mid_group_id = f"region:{mid_region}"
            tail_grant_id = f"chain:{n_chains}"
            # Deactivate half of region:2's stores
            deact_region = min(2, n_regions)
            deact_parent = f"region:{deact_region}"
            move_subtree_id = f"region:{min(max(3, n_regions // 4), n_regions - 1)}"
            move_target_parent = f"chain:{min(7, max(1, n_chains - 1))}"
            move_expected_products = stores_per_region * products_per_store

            conn.execute("""
                INSERT INTO ambit.resource_types (id, allowed_parents) VALUES
                    ('root',    '{}'),
                    ('div',     ARRAY['root']),
                    ('chain',   ARRAY['div']),
                    ('region',  ARRAY['chain']),
                    ('store',   ARRAY['region']),
                    ('product', ARRAY['store']);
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
            # Deactivate first half of deact_region's stores
            deact_first = (deact_region - 1) * stores_per_region + 1
            deact_half = max(1, stores_per_region // 2)
            conn.execute(
                "UPDATE ambit.resources SET is_active = false "
                "WHERE id IN (SELECT 'store:' || s FROM generate_series(%s::int, %s::int) s)",
                (deact_first, deact_first + deact_half - 1),
            )

        elif depth == 12:
            # Binary tree of levels l0 (root) -> l1 -> ... -> l9 -> store (l10, 1024 stores) -> product (l11, 102,400)
            n_stores = 1024
            n_products = n_stores * products_per_store
            tail_store_start = n_stores - 16 + 1  # last l6 subtree (16 stores = 1,600 products)
            mid_store = 511
            mid_far_store = 512
            mid_group_id = "l6:32"  # 16 stores = 1,600 products
            tail_grant_id = "l6:64"  # last 16 stores = 1,600 products at far end
            deact_parent = "l6:2"
            move_subtree_id = "l6:10"  # 16 stores = 1,600 products
            move_target_parent = "l5:3"
            move_expected_products = 16 * products_per_store

            conn.execute("INSERT INTO ambit.resource_types (id, allowed_parents) VALUES ('root', '{}');")
            for lv in range(1, 10):
                parent_t = "root" if lv == 1 else f"l{lv - 1}"
                conn.execute(
                    "INSERT INTO ambit.resource_types (id, allowed_parents) VALUES (%s, ARRAY[%s])",
                    (f"l{lv}", parent_t),
                )
            conn.execute("""
                INSERT INTO ambit.resource_types (id, allowed_parents) VALUES
                    ('store',   ARRAY['l9']),
                    ('product', ARRAY['store']);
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
            # Deactivate half of l6:2 (stores 17..24)
            conn.execute(
                "UPDATE ambit.resources SET is_active = false "
                "WHERE id IN (SELECT 'store:' || s FROM generate_series(17, 24) s)"
            )
        else:
            raise ValueError(f"Unsupported depth: {depth}")

        # Insert product resources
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
        # Shift BOTH tail_store_start..n_stores AND mid_far_store to +1000.0!
        conn.execute(
            """
            INSERT INTO bench.products (id, store_id, resource_id, price, name)
            SELECT
                i,
                ((i - 1) / %s) + 1 AS store_id,
                'product:' || i,
                ((i::bigint * 7919) %% 99991)::double precision / 100.0
                    + CASE
                        WHEN (((i - 1) / %s) + 1 >= %s) OR ((((i - 1) / %s) + 1) = %s)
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
                n_products,
            ),
        )
        conn.execute(
            "SELECT setval(pg_get_serial_sequence('bench.products', 'id'), %s::bigint)",
            (n_products,),
        )
        timings["load_products_s"] = round(time.perf_counter() - t0, 3)

        t0 = time.perf_counter()
        conn.execute("""
            CREATE INDEX idx_bench_price_btree ON bench.products (price, id);
            CREATE INDEX idx_bench_store_price_btree ON bench.products (store_id, price, id);
        """)
        timings["build_btrees_s"] = round(time.perf_counter() - t0, 3)

        # Roles, permissions, principals, and grants
        t0 = time.perf_counter()
        conn.execute("""
            INSERT INTO ambit.permissions (id, resource_type) VALUES
                ('stores.read',     'store'),
                ('products.read',   'product'),
                ('products.create', 'product');
            INSERT INTO ambit.roles (id, name) VALUES
                ('reader', 'Reader'),
                ('writer', 'Writer');
            INSERT INTO ambit.role_permissions (role_id, permission_id) VALUES
                ('reader', 'stores.read'),
                ('reader', 'products.read'),
                ('writer', 'stores.read'),
                ('writer', 'products.read'),
                ('writer', 'products.create');
        """)

        callers: list[tuple[str, str]] = [
            ("caller:admin", "Administrator"),
            ("caller:store_mid", "Store manager (mid, uniform)"),
            ("caller:store_mid_far", "Far-end mid-tree store"),
            ("caller:tail_far", "Far-end high-tin tail"),
        ]
        if mid_group_id:
            callers.append(("caller:mid_group", f"Mid-level ({mid_group_id})"))
        if deact_parent:
            callers.append(("caller:deact_half", f"Deactivated 50% ({deact_parent})"))
        if depth == 6:
            callers.append(("caller:div1", "Division 1 (~20%)"))

        k_store_counts = [k for k in [1, 10, 50, 100, 200, 500] if k <= n_stores // 2]
        for k in k_store_counts:
            callers.append((f"caller:k_{k}_stores", f"{k} stores"))

        leaf_grant_count = min(10000, max(200, n_products // 100))
        callers.append(("caller:leaf_grants", f"{leaf_grant_count:,} single products"))

        for cid, cname in callers:
            conn.execute(
                "INSERT INTO ambit.principals (id, principal_type, display_name) VALUES (%s, 'user', %s)",
                (cid, cname),
            )

        # Base single-scope grants
        conn.execute(
            "INSERT INTO ambit.grants (subject_id, role_id, resource_id) VALUES "
            "('caller:admin', 'writer', 'root:1'),"
            "('caller:store_mid', 'reader', %s),"
            "('caller:store_mid_far', 'reader', %s),"
            "('caller:tail_far', 'reader', %s)",
            (f"store:{mid_store}", f"store:{mid_far_store}", tail_grant_id),
        )
        if mid_group_id:
            conn.execute(
                "INSERT INTO ambit.grants (subject_id, role_id, resource_id) VALUES ('caller:mid_group', 'reader', %s)",
                (mid_group_id,),
            )
        if deact_parent:
            conn.execute(
                "INSERT INTO ambit.grants (subject_id, role_id, resource_id) VALUES ('caller:deact_half', 'reader', %s)",
                (deact_parent,),
            )
        if depth == 6:
            conn.execute(
                "INSERT INTO ambit.grants (subject_id, role_id, resource_id) VALUES ('caller:div1', 'reader', 'div:1')"
            )

        # k-store spread grants (avoid tail stores and deactivated stores when possible)
        safe_store_span = max(2, tail_store_start - 1)
        for k in k_store_counts:
            if k == 1:
                conn.execute(
                    "INSERT INTO ambit.grants (subject_id, role_id, resource_id) VALUES ('caller:k_1_stores', 'reader', %s)",
                    (f"store:{mid_store}",),
                )
            else:
                step = max(1, (safe_store_span - 25) // k)
                start = min(25, max(1, safe_store_span - k * step))
                conn.execute(
                    "INSERT INTO ambit.grants (subject_id, role_id, resource_id) "
                    "SELECT %s, 'reader', 'store:' || (%s::int + s * %s::int) FROM generate_series(0, %s::int) s "
                    "ON CONFLICT DO NOTHING",
                    (f"caller:k_{k}_stores", start, step, k - 1),
                )

        # Scattered direct product leaf grants
        leaf_step = max(1, (n_products - 1) // leaf_grant_count)
        conn.execute(
            "INSERT INTO ambit.grants (subject_id, role_id, resource_id) "
            "SELECT 'caller:leaf_grants', 'reader', 'product:' || (1 + i * %s::int) "
            "FROM generate_series(0, %s::int) i ON CONFLICT DO NOTHING",
            (leaf_step, leaf_grant_count - 1),
        )

        # Non-superuser delegate roles
        conn.execute("""
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'bench_delegate') THEN
                    CREATE ROLE bench_delegate LOGIN;
                END IF;
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'bench_scoped_store') THEN
                    CREATE ROLE bench_scoped_store LOGIN;
                END IF;
            END $$;
        """)
        conn.execute(
            """
            INSERT INTO ambit.db_roles (pg_role, mode, principal_id, allowed_scope_resource_id) VALUES
                ('bench_delegate',     'delegate', NULL, NULL),
                ('bench_scoped_store', 'delegate', NULL, %s)
            ON CONFLICT (pg_role) DO UPDATE
                SET mode = EXCLUDED.mode,
                    principal_id = EXCLUDED.principal_id,
                    allowed_scope_resource_id = EXCLUDED.allowed_scope_resource_id
            """,
            (f"store:{mid_store}",),
        )
        conn.execute("""
            GRANT USAGE ON SCHEMA bench TO bench_delegate, bench_scoped_store;
            GRANT SELECT ON bench.stores TO bench_delegate, bench_scoped_store;
            GRANT SELECT, INSERT ON bench.products TO bench_delegate;
            GRANT SELECT ON bench.products TO bench_scoped_store;
            GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA bench TO bench_delegate;
        """)

        conn.execute("""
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
        timings["grants_and_rls_s"] = round(time.perf_counter() - t0, 3)

        t0 = time.perf_counter()
        conn.execute(
            "SELECT ambit.create_sort_index('bench.products'::regclass, 'idx_bench_price_gist', 'price', 'id');"
        )
        timings["build_gist_s"] = round(time.perf_counter() - t0, 3)

        t0 = time.perf_counter()
        conn.execute("VACUUM ANALYZE bench.products;")
        conn.execute("VACUUM ANALYZE bench.stores;")
        conn.execute("VACUUM ANALYZE ambit.resources;")
        conn.execute("VACUUM ANALYZE ambit.grants;")
        timings["vacuum_analyze_s"] = round(time.perf_counter() - t0, 3)

        sizes = conn.execute("""
            SELECT
                pg_relation_size('bench.products'),
                pg_total_relation_size('bench.products'),
                pg_relation_size('bench.idx_bench_price_gist'),
                pg_relation_size('bench.idx_bench_price_btree'),
                pg_relation_size('bench.idx_bench_store_price_btree')
        """).fetchone()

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
        "mid_store": mid_store,
        "mid_far_store": mid_far_store,
        "mid_group_id": mid_group_id,
        "tail_grant_id": tail_grant_id,
        "deact_parent": deact_parent,
        "move_subtree_id": move_subtree_id,
        "move_target_parent": move_target_parent,
        "move_expected_products": move_expected_products,
        "k_store_counts": k_store_counts,
        "leaf_grant_count": leaf_grant_count,
        "timings": timings,
        "storage": {
            "products_heap_mb": round(sizes[0] / mb, 2),
            "products_total_mb": round(sizes[1] / mb, 2),
            "gist_price_index_mb": round(sizes[2] / mb, 2),
            "btree_price_index_mb": round(sizes[3] / mb, 2),
            "btree_store_price_index_mb": round(sizes[4] / mb, 2),
        },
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
    """Ground-truth page computed via pure Euler interval algebra (no GiST)."""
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
            cursor_cond = "AND (p.price > %s OR (p.price = %s AND p.id > %s))"
            params.extend([cursor_val, cursor_val, cursor_id])

        sql = f"""
            WITH granted AS (
                SELECT DISTINCT gr.tin, gr.tout
                FROM ambit.grants g
                JOIN ambit.role_permissions rp ON rp.role_id = g.role_id AND rp.permission_id = 'products.read'
                JOIN ambit.resources gr ON gr.id = g.resource_id
                WHERE g.subject_id = %s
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


def measure_query(
    dbname: str,
    pg_role: str,
    principal: str,
    sql: str,
    *,
    warmups: int = 2,
    runs: int = 5,
    timeout_ms: int = 25000,
    pre_tx_sql: list[str] | None = None,
) -> dict[str, Any]:
    with psycopg.connect(conninfo(pg_role, dbname), autocommit=True) as conn:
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
                    if pre_tx_sql:
                        for stmt in pre_tx_sql:
                            conn.execute(stmt)
                    conn.execute("SELECT ambit.set_principal(%s)", (principal,))
                    if i == 0:
                        rows = conn.execute(sql).fetchall()
                        rows_result = [(int(r[0]), round(float(r[1]), 4)) for r in rows]
                    plan_json = conn.execute(
                        f"EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) {sql}"
                    ).fetchone()[0][0]
            except psycopg.errors.QueryCanceled:
                timed_out = True
                break

            exec_ms = float(plan_json["Execution Time"])
            plan_ms = float(plan_json["Planning Time"])
            stats = extract_plan_stats(plan_json["Plan"])

            if i == 0 and exec_ms > 2000:
                exec_times.append(exec_ms)
                plan_times.append(plan_ms)
                last_stats = stats
                break
            if i == 0 and exec_ms > 400:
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
        "rows": rows_result,
    }


def make_gist_sql(
    *,
    limit: int = 20,
    cursor_val: float | None = None,
    cursor_id: int | None = None,
    store_filter: int | None = None,
) -> str:
    if cursor_val is not None and cursor_id is not None:
        aq = f"ambit.auth_query('products.read', {cursor_val!r}::double precision, {int(cursor_id)}::bigint, false)"
    else:
        aq = "ambit.auth_query('products.read')"
    store_pred = f"p.store_id = {int(store_filter)} AND " if store_filter is not None else ""
    return f"""
        SELECT p.id, p.price, p.name
        FROM bench.products p
        WHERE {store_pred}p._ambit_k_idx_bench_price_gist @> {aq}
        ORDER BY p._ambit_k_idx_bench_price_gist <-> {aq}, p.id
        LIMIT {int(limit)}
    """


def make_plain_sql(
    *,
    limit: int = 20,
    cursor_val: float | None = None,
    cursor_id: int | None = None,
    store_filter: int | None = None,
) -> str:
    conds = []
    if store_filter is not None:
        conds.append(f"p.store_id = {int(store_filter)}")
    if cursor_val is not None and cursor_id is not None:
        conds.append(f"(p.price > {cursor_val!r}::double precision OR (p.price = {cursor_val!r}::double precision AND p.id > {int(cursor_id)}::bigint))")
    where = ("WHERE " + " AND ".join(conds)) if conds else ""
    return f"""
        SELECT p.id, p.price, p.name
        FROM bench.products p
        {where}
        ORDER BY p.price ASC, p.id ASC
        LIMIT {int(limit)}
    """


def measure_writes_and_concurrency(meta: dict[str, Any]) -> dict[str, Any]:
    dbname = meta["dbname"]
    mid_store = meta["mid_store"]

    with psycopg.connect(conninfo("postgres", dbname), autocommit=True) as admin_conn:
        active_ids = [
            int(r[0])
            for r in admin_conn.execute(
                "SELECT s.id FROM bench.stores s JOIN ambit.resources r ON r.id = s.resource_id "
                "WHERE r.is_active ORDER BY s.id"
            ).fetchall()
        ]
    mid_idx = len(active_ids) // 2

    # 1. Single product insert (median of 10)
    single_ms: list[float] = []
    with psycopg.connect(conninfo("bench_delegate", dbname), autocommit=True) as conn:
        for i in range(10):
            store_id = active_ids[(mid_idx + i) % len(active_ids)]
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
    """Run GiST pruning ablation if ambit.gist_prune_mode GUC is supported."""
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
        ("Far-end mid-tree store", "caller:store_mid_far"),
        ("Far-end high-tin tail", "caller:tail_far"),
        ("100 stores", "caller:k_100_stores"),
    ]
    results = []
    gist_sql = make_gist_sql(limit=20)
    plain_sql = make_plain_sql(limit=20)

    for label, principal in ablation_callers:
        ref = reference_page(dbname, principal, limit=20)
        entry: dict[str, Any] = {"caller": label, "modes": {}}
        for mode in ("full", "euler_only", "sort_only"):
            with psycopg.connect(conninfo("postgres", dbname), autocommit=True) as admin_conn:
                admin_conn.execute(f"ALTER DATABASE \"{dbname}\" SET ambit.gist_prune_mode = '{mode}'")
            r = measure_query(dbname, "bench_delegate", principal, gist_sql, warmups=1, runs=5)
            assert r["rows"] == ref, f"Ablation mismatch ({mode}) for {label}!"
            r.pop("rows", None)
            entry["modes"][mode] = r
        # Restore default
        with psycopg.connect(conninfo("postgres", dbname), autocommit=True) as admin_conn:
            admin_conn.execute(f'ALTER DATABASE "{dbname}" RESET ambit.gist_prune_mode')
        pr = measure_query(dbname, "bench_delegate", principal, plain_sql, warmups=1, runs=3)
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
        f"(GiST build={meta['timings']['build_gist_s']}s, GiST={meta['storage']['gist_price_index_mb']} MB, "
        f"B-tree={meta['storage']['btree_price_index_mb']} MB, ext={meta['ext_version']})"
    )

    # Read scenarios: selectivity + adversarial positions + deactivations + scoped
    read_specs: list[dict[str, Any]] = [
        {"name": "Administrator (100%)", "role": "bench_delegate", "principal": "caller:admin", "plain": run_plain_rls},
    ]
    if depth == 6:
        read_specs.append(
            {"name": "Division (~20%)", "role": "bench_delegate", "principal": "caller:div1", "plain": run_plain_rls}
        )
    if meta["mid_group_id"]:
        read_specs.append(
            {"name": f"Mid-level ({meta['mid_group_id']})", "role": "bench_delegate", "principal": "caller:mid_group", "plain": run_plain_rls}
        )
    read_specs.extend([
        {"name": "Store (mid, uniform)", "role": "bench_delegate", "principal": "caller:store_mid", "plain": run_plain_rls},
        {"name": "Far-end mid-tree store", "role": "bench_delegate", "principal": "caller:store_mid_far", "plain": run_plain_rls},
        {"name": "Far-end high-tin tail", "role": "bench_delegate", "principal": "caller:tail_far", "plain": run_plain_rls},
        {"name": "Scoped DB role (1 store)", "role": "bench_scoped_store", "principal": "caller:admin", "scope": f"store:{meta['mid_store']}", "plain": False},
        {"name": "Scoped store SQL filter", "role": "bench_delegate", "principal": "caller:store_mid", "store_filter": meta["mid_store"], "plain": run_plain_rls},
    ])
    if meta["deact_parent"]:
        read_specs.append(
            {"name": "Deactivated 50% subtree", "role": "bench_delegate", "principal": "caller:deact_half", "plain": False}
        )

    read_results = []
    for sp in read_specs:
        sf = sp.get("store_filter")
        ref = reference_page(dbname, sp["principal"], limit=20, scope_resource=sp.get("scope"), store_filter=sf)
        g_sql = make_gist_sql(limit=20, store_filter=sf)
        g_res = measure_query(dbname, sp["role"], sp["principal"], g_sql)
        assert g_res["rows"] == ref, f"[{dbname}] GiST mismatch for {sp['name']}!"
        g_res.pop("rows", None)

        p_res = None
        if sp.get("plain"):
            p_sql = make_plain_sql(limit=20, store_filter=sf)
            p_res = measure_query(dbname, sp["role"], sp["principal"], p_sql)
            if not p_res["timed_out"] and p_res["rows"] is not None:
                assert p_res["rows"] == ref, f"[{dbname}] Plain RLS mismatch for {sp['name']}!"
            p_res.pop("rows", None)

        read_results.append({"name": sp["name"], "ambit_gist": g_res, "plain_rls": p_res})
        p_txt = f" | Plain={p_res['median_ms']}ms" if (p_res and not p_res["timed_out"]) else ""
        print(f"    [Read] {sp['name']:28s} GiST={g_res['median_ms']:7.3f}ms ({g_res['buffers']:6d} bufs){p_txt}")

    # Axis 4: k-grant sweep + leaf grants
    k_results = []
    for k in meta["k_store_counts"]:
        princ = f"caller:k_{k}_stores"
        ref = reference_page(dbname, princ, limit=20)
        g_res = measure_query(dbname, "bench_delegate", princ, make_gist_sql(limit=20))
        assert g_res["rows"] == ref, f"[{dbname}] k={k} mismatch!"
        g_res.pop("rows", None)
        k_results.append({"k": k, "kind": "stores", "ambit_gist": g_res})
        print(f"    [k-sweep] k={k:4d} stores         GiST={g_res['median_ms']:7.3f}ms ({g_res['buffers']:6d} bufs)")

    leaf_ref = reference_page(dbname, "caller:leaf_grants", limit=20)
    leaf_res = measure_query(dbname, "bench_delegate", "caller:leaf_grants", make_gist_sql(limit=20))
    assert leaf_res["rows"] == leaf_ref, f"[{dbname}] leaf_grants mismatch!"
    leaf_res.pop("rows", None)
    k_results.append({"k": meta["leaf_grant_count"], "kind": "single_products", "ambit_gist": leaf_res})
    print(f"    [k-sweep] k={meta['leaf_grant_count']:5d} single prods  GiST={leaf_res['median_ms']:7.3f}ms ({leaf_res['buffers']:6d} bufs)")

    # Axis 5: Page size P & keyset cursor pagination (on mid_group if available else store_mid)
    page_princ = "caller:mid_group" if meta["mid_group_id"] else "caller:store_mid"
    page_results = []
    # Page 1, P=20
    p1_ref = reference_page(dbname, page_princ, limit=20)
    p1_res = measure_query(dbname, "bench_delegate", page_princ, make_gist_sql(limit=20))
    assert p1_res["rows"] == p1_ref
    p1_res.pop("rows", None)
    page_results.append({"label": "P=20 (page 1)", "limit": 20, "page": 1, "ambit_gist": p1_res})

    # Advance cursor to page 5 (after 80 rows)
    first80 = reference_page(dbname, page_princ, limit=80)
    if len(first80) == 80:
        cid80, cval80 = first80[-1]
        p5_ref = reference_page(dbname, page_princ, limit=20, cursor_val=cval80, cursor_id=cid80)
        p5_res = measure_query(
            dbname, "bench_delegate", page_princ, make_gist_sql(limit=20, cursor_val=cval80, cursor_id=cid80)
        )
        assert p5_res["rows"] == p5_ref, f"[{dbname}] page 5 cursor mismatch!"
        p5_res.pop("rows", None)
        page_results.append({"label": "P=20 (page 5 cursor)", "limit": 20, "page": 5, "ambit_gist": p5_res})

    # Large page P=200
    p200_ref = reference_page(dbname, page_princ, limit=200)
    p200_res = measure_query(dbname, "bench_delegate", page_princ, make_gist_sql(limit=200))
    assert p200_res["rows"] == p200_ref, f"[{dbname}] P=200 mismatch!"
    p200_res.pop("rows", None)
    page_results.append({"label": "P=200 (page 1)", "limit": 200, "page": 1, "ambit_gist": p200_res})
    for pr in page_results:
        r = pr["ambit_gist"]
        print(f"    [Page] {pr['label']:24s} GiST={r['median_ms']:7.3f}ms ({r['buffers']:6d} bufs)")

    ablation_results = run_ablation_on_db(meta) if run_ablation else []
    if ablation_results:
        print("    [Ablation] completed across full / euler_only / sort_only / plain_rls")

    # Axis 6: Writes, concurrency, subtree move (runs last since it mutates data!)
    writes = measure_writes_and_concurrency(meta)
    print(
        f"    [Writes] 1-row={writes['insert_1_ms']}ms | 1k-tx={writes['insert_1000_tx_ms']}ms | "
        f"8w-conc={writes['concurrent_8w_rows_per_sec']} rows/s ({writes['concurrent_8w_400rows_wall_ms']}ms) | "
        f"move={writes['move_subtree_ms']}ms ({writes['move_expected_products']} prods)"
    )

    # Drop temp DB to keep container disk usage low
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
    parser = argparse.ArgumentParser(description="AmbitDB Multi-Axis Big-O Benchmark Suite")
    parser.add_argument("--mode", choices=["quick", "full"], default="full")
    parser.add_argument("--label", default="run", help="Label for this snapshot (e.g., 00_baseline)")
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
