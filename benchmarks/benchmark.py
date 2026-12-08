#!/usr/bin/env python3
"""1,000,000-product apples-to-apples benchmark for AmbitDB (pg_ambit) vs Plain Postgres RLS."""

from __future__ import annotations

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
DB_NAME = os.getenv("BENCH_DB_NAME", "ambit_bench_1m")
OUT_DIR = Path(__file__).resolve().parent

PAPER2_PG16 = {
    "Administrator": {"a_ms": 5.6, "a_rows": 20, "b_ms": 14.0, "b_rows": 40},
    "Region manager": {"a_ms": 416.8, "a_rows": 9306, "b_ms": 18.6, "b_rows": 80},
    "Store manager": {"a_ms": 8420.0, "a_rows": 184205, "b_ms": 22.6, "b_rows": 80},
    "100 stores": {"a_ms": 107.6, "a_rows": 2233, "b_ms": 21.8, "b_rows": 4040},
    "10,000 single products": {"a_ms": 70.8, "a_rows": 1452, "b_ms": 390.2, "b_rows": 20040},
    "Far end (chain:50)": {"a_ms": 44208.0, "a_rows": 980020, "b_ms": 16.4, "b_rows": 80},
    "Scoped store manager": {"a_ms": 5.4, "a_rows": 20, "b_ms": 12.8, "b_rows": 40},
}

PAPER2_RQ3 = {
    1: {"a_ms": 11707.8, "a_rows": 193501, "b_ms": 15.5, "b_rows": 80},
    10: {"a_ms": 1295.4, "a_rows": 19481, "b_ms": 16.3, "b_rows": 440},
    45: {"a_ms": 204.3, "a_rows": 3825, "b_ms": 17.8, "b_rows": 1840},
    100: {"a_ms": 105.5, "a_rows": 1928, "b_ms": 20.2, "b_rows": 4040},
    500: {"a_ms": 24.0, "a_rows": 367, "b_ms": 38.9, "b_rows": 20040},
}


def conninfo(user: str, dbname: str = DB_NAME) -> str:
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
        elif Path("/proc/meminfo").exists():
            for line in Path("/proc/meminfo").read_text().splitlines():
                if line.startswith("MemTotal:"):
                    ram_gb = round(int(line.split()[1]) / (1024**2), 1)
                    break
    except Exception:
        pass
    return {
        "os": f"{platform.system()} {platform.release()}",
        "arch": platform.machine(),
        "cpu": cpu,
        "cpu_cores": cores,
        "ram_gb": ram_gb,
    }


def setup_dataset() -> dict[str, Any]:
    print(f"[1/4] Creating database {DB_NAME} and loading 1,010,556 resources + 1,000,000 products...")
    t_total = time.perf_counter()

    with psycopg.connect(conninfo("postgres", "postgres"), autocommit=True) as conn:
        conn.execute(f'DROP DATABASE IF EXISTS "{DB_NAME}" WITH (FORCE)')
        conn.execute(f'CREATE DATABASE "{DB_NAME}" TEMPLATE ambit_template')

    timings: dict[str, float] = {}
    with psycopg.connect(conninfo("postgres", DB_NAME), autocommit=True) as conn:
        pg_version = conn.execute("SHOW server_version").fetchone()[0]
        shared_buffers = conn.execute("SHOW shared_buffers").fetchone()[0]
        work_mem = conn.execute("SHOW work_mem").fetchone()[0]

        t0 = time.perf_counter()
        conn.execute("""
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
            SELECT 'region:' || r, 'chain:' || (((r - 1) / 10) + 1), 'region', 'Region ' || r, true, 0, 0
            FROM generate_series(1, 500) r;

            INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
            SELECT 'store:' || s, 'region:' || (((s - 1) / 20) + 1), 'store', 'Store ' || s, true, 0, 0
            FROM generate_series(1, 10000) s;

            INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
            SELECT 'product:' || p, 'store:' || (((p - 1) / 100) + 1), 'product', 'Product ' || p, true, 0, 0
            FROM generate_series(1, 1000000) p;
        """)
        timings["load_resources_s"] = round(time.perf_counter() - t0, 2)
        resource_count = conn.execute("SELECT count(*) FROM ambit.resources").fetchone()[0]
        assert resource_count == 1_010_556, f"Expected 1,010,556 resources, got {resource_count}"
        print(f"      Loaded {resource_count:,} resources in {timings['load_resources_s']}s")

        t0 = time.perf_counter()
        conn.execute("SELECT ambit.rebuild_euler_tree();")
        timings["rebuild_euler_s"] = round(time.perf_counter() - t0, 2)
        print(f"      Rebuilt Euler tree in {timings['rebuild_euler_s']}s")

        t0 = time.perf_counter()
        conn.execute("""
            CREATE TABLE bench.stores (
                id          bigint PRIMARY KEY,
                resource_id text NOT NULL UNIQUE REFERENCES ambit.resources(id),
                name        text NOT NULL
            );

            INSERT INTO bench.stores (id, resource_id, name)
            SELECT s, 'store:' || s, 'Store #' || s
            FROM generate_series(1, 10000) s;

            CREATE TABLE bench.products (
                id          bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                store_id    bigint NOT NULL REFERENCES bench.stores(id),
                resource_id text UNIQUE REFERENCES ambit.resources(id),
                price       double precision NOT NULL,
                name        text NOT NULL
            );

            INSERT INTO bench.products (id, store_id, resource_id, price, name)
            SELECT
                i,
                ((i - 1) / 100) + 1 AS store_id,
                'product:' || i,
                ((i::bigint * 7919) % 99991)::double precision / 100.0
                    + CASE WHEN ((i - 1) / 100) + 1 >= 9801 THEN 1000.0 ELSE 0.0 END,
                'Product #' || i
            FROM generate_series(1, 1000000) i;

            SELECT setval(pg_get_serial_sequence('bench.products', 'id'), 1000000);
        """)
        timings["load_products_s"] = round(time.perf_counter() - t0, 2)
        print(f"      Loaded 1,000,000 products in {timings['load_products_s']}s")

        t0 = time.perf_counter()
        conn.execute("""
            CREATE INDEX idx_bench_price_btree ON bench.products (price, id);
            CREATE INDEX idx_bench_store_price_btree ON bench.products (store_id, price, id);
        """)
        timings["build_btrees_s"] = round(time.perf_counter() - t0, 2)
        print(f"      Built standard B-tree indexes in {timings['build_btrees_s']}s")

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

            INSERT INTO ambit.principals (id, principal_type, display_name) VALUES
                ('caller:admin',        'user', 'Administrator'),
                ('caller:region_mgr',   'user', 'Region manager'),
                ('caller:store_mgr',    'user', 'Store manager'),
                ('caller:100_stores',   'user', '100 stores'),
                ('caller:10k_products', 'user', '10,000 single products'),
                ('caller:far_end',      'user', 'Far end (chain:50)'),
                ('caller:rq3_1',        'user', 'RQ3 1 store'),
                ('caller:rq3_10',       'user', 'RQ3 10 stores'),
                ('caller:rq3_45',       'user', 'RQ3 45 stores'),
                ('caller:rq3_100',      'user', 'RQ3 100 stores'),
                ('caller:rq3_500',      'user', 'RQ3 500 stores');

            INSERT INTO ambit.grants (subject_id, role_id, resource_id) VALUES
                ('caller:admin',      'writer', 'root:1'),
                ('caller:region_mgr', 'reader', 'region:250'),
                ('caller:store_mgr',  'reader', 'store:5000'),
                ('caller:far_end',    'reader', 'chain:50'),
                ('caller:rq3_1',      'reader', 'store:5000');

            INSERT INTO ambit.grants (subject_id, role_id, resource_id)
            SELECT 'caller:100_stores', 'reader', 'store:' || (s * 97 + 1)
            FROM generate_series(0, 99) s;

            INSERT INTO ambit.grants (subject_id, role_id, resource_id)
            SELECT 'caller:10k_products', 'reader', 'product:' || (i * 97 + 1)
            FROM generate_series(0, 9999) i;

            INSERT INTO ambit.grants (subject_id, role_id, resource_id)
            SELECT 'caller:rq3_10', 'reader', 'store:' || (s * 971 + 1)
            FROM generate_series(0, 9) s;

            INSERT INTO ambit.grants (subject_id, role_id, resource_id)
            SELECT 'caller:rq3_45', 'reader', 'store:' || (s * 211 + 1)
            FROM generate_series(0, 44) s;

            INSERT INTO ambit.grants (subject_id, role_id, resource_id)
            SELECT 'caller:rq3_100', 'reader', 'store:' || (s * 97 + 1)
            FROM generate_series(0, 99) s;

            INSERT INTO ambit.grants (subject_id, role_id, resource_id)
            SELECT 'caller:rq3_500', 'reader', 'store:' || (s * 19 + 1)
            FROM generate_series(0, 499) s;

            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'bench_delegate') THEN
                    CREATE ROLE bench_delegate LOGIN;
                END IF;
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'bench_scoped_store') THEN
                    CREATE ROLE bench_scoped_store LOGIN;
                END IF;
            END $$;

            INSERT INTO ambit.db_roles (pg_role, mode, principal_id, allowed_scope_resource_id) VALUES
                ('bench_delegate',     'delegate', NULL, NULL),
                ('bench_scoped_store', 'delegate', NULL, 'store:5000')
            ON CONFLICT (pg_role) DO UPDATE
                SET mode = EXCLUDED.mode,
                    principal_id = EXCLUDED.principal_id,
                    allowed_scope_resource_id = EXCLUDED.allowed_scope_resource_id;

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
        timings["grants_and_rls_s"] = round(time.perf_counter() - t0, 2)

        t0 = time.perf_counter()
        conn.execute(
            "SELECT ambit.create_sort_index('bench.products'::regclass, 'idx_bench_price_gist', 'price', 'id');"
        )
        timings["build_gist_s"] = round(time.perf_counter() - t0, 2)
        print(f"      Populated ambit_key & built GiST index in {timings['build_gist_s']}s")

        t0 = time.perf_counter()
        conn.execute("VACUUM ANALYZE bench.products;")
        conn.execute("VACUUM ANALYZE bench.stores;")
        conn.execute("VACUUM ANALYZE ambit.resources;")
        conn.execute("VACUUM ANALYZE ambit.grants;")
        timings["vacuum_analyze_s"] = round(time.perf_counter() - t0, 2)

        sizes = conn.execute("""
            SELECT
                pg_relation_size('bench.products')                 AS table_heap_bytes,
                pg_total_relation_size('bench.products')           AS table_total_bytes,
                pg_relation_size('bench.idx_bench_price_gist')     AS gist_index_bytes,
                pg_relation_size('bench.idx_bench_price_btree')    AS btree_price_bytes,
                pg_relation_size('bench.idx_bench_store_price_btree') AS btree_store_price_bytes
        """).fetchone()

    timings["setup_total_s"] = round(time.perf_counter() - t_total, 2)
    mb = 1024 * 1024
    storage = {
        "products_heap_mb": round(sizes[0] / mb, 1),
        "products_total_mb": round(sizes[1] / mb, 1),
        "gist_price_index_mb": round(sizes[2] / mb, 1),
        "btree_price_index_mb": round(sizes[3] / mb, 1),
        "btree_store_price_index_mb": round(sizes[4] / mb, 1),
        "paper2_price_projection_mb": 706.0,
    }
    print(
        f"      Storage: GiST index = {storage['gist_price_index_mb']} MB "
        f"(vs Paper 2 Price projection = 706 MB), B-tree = {storage['btree_price_index_mb']} MB, "
        f"Products heap = {storage['products_heap_mb']} MB"
    )
    return {
        "postgres_version": pg_version,
        "shared_buffers": shared_buffers,
        "work_mem": work_mem,
        "resource_count": resource_count,
        "product_count": 1_000_000,
        "timings": timings,
        "storage": storage,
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
    # Root plan node's Shared Hit/Read already includes children in PostgreSQL EXPLAIN JSON!
    return {
        "shared_hit": hit,
        "shared_read": read,
        "rows_removed": removed,
        "indexes": indexes,
    }


def measure_query(
    pg_role: str,
    principal: str,
    sql: str,
    *,
    warmups: int = 2,
    runs: int = 7,
    timeout_ms: int = 30000,
) -> dict[str, Any]:
    with psycopg.connect(conninfo(pg_role), autocommit=True) as conn:
        # First fetch actual top-20 rows for correctness verification (unless timeout)
        rows_result: list[tuple[int, float]] | None = None
        exec_times: list[float] = []
        plan_times: list[float] = []
        last_stats: dict[str, Any] = {}
        timed_out = False

        # Warmups + measured runs
        total_iters = warmups + runs
        i = 0
        while i < total_iters:
            try:
                with conn.transaction():
                    conn.execute("SET TRANSACTION READ ONLY")
                    conn.execute(f"SET LOCAL statement_timeout = {timeout_ms}")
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

            # If a single baseline run already takes > 3s, record 1-3 runs instead of waiting minutes
            if i == 0 and exec_ms > 3000:
                exec_times.append(exec_ms)
                plan_times.append(plan_ms)
                last_stats = stats
                break
            if i == 0 and exec_ms > 500:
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
            "timeout_ms": timeout_ms,
            "median_ms": None,
            "planning_ms": None,
            "shared_hit": None,
            "shared_read": None,
            "rows_removed": None,
            "indexes": [],
            "runs": 0,
            "top20": rows_result,
        }

    return {
        "timed_out": False,
        "median_ms": round(statistics.median(exec_times), 3),
        "planning_ms": round(statistics.median(plan_times), 3),
        "shared_hit": last_stats["shared_hit"],
        "shared_read": last_stats["shared_read"],
        "rows_removed": last_stats["rows_removed"],
        "indexes": sorted(set(last_stats["indexes"])),
        "runs": len(exec_times),
        "top20": rows_result,
    }


def reference_top20(principal: str, scope_resource: str | None = None, store_filter: int | None = None) -> list[tuple[int, float]]:
    """Ground-truth top-20 via direct Euler interval join (admin connection, no GiST)."""
    with psycopg.connect(conninfo("postgres"), autocommit=True) as conn:
        scope_sql = ""
        params: list[Any] = [principal]
        if scope_resource:
            scope_sql = " AND r.tin >= sc.tin AND r.tin <= sc.tout "
            params.append(scope_resource)
        store_sql = ""
        if store_filter is not None:
            store_sql = f" AND p.store_id = {int(store_filter)} "

        if scope_resource:
            sql = f"""
                WITH granted AS (
                    SELECT DISTINCT gr.tin, gr.tout
                    FROM ambit.grants g
                    JOIN ambit.role_permissions rp ON rp.role_id = g.role_id AND rp.permission_id = 'products.read'
                    JOIN ambit.resources gr ON gr.id = g.resource_id
                    WHERE g.subject_id = %s
                ),
                sc AS (SELECT tin, tout FROM ambit.resources WHERE id = %s)
                SELECT p.id, p.price
                FROM bench.products p
                JOIN ambit.resources r ON r.id = p.resource_id
                CROSS JOIN sc
                WHERE r.is_active
                  {scope_sql}
                  {store_sql}
                  AND EXISTS (SELECT 1 FROM granted g WHERE r.tin >= g.tin AND r.tin <= g.tout)
                ORDER BY p.price ASC, p.id ASC
                LIMIT 20
            """
        else:
            sql = f"""
                WITH granted AS (
                    SELECT DISTINCT gr.tin, gr.tout
                    FROM ambit.grants g
                    JOIN ambit.role_permissions rp ON rp.role_id = g.role_id AND rp.permission_id = 'products.read'
                    JOIN ambit.resources gr ON gr.id = g.resource_id
                    WHERE g.subject_id = %s
                )
                SELECT p.id, p.price
                FROM bench.products p
                JOIN ambit.resources r ON r.id = p.resource_id
                WHERE r.is_active
                  {store_sql}
                  AND EXISTS (SELECT 1 FROM granted g WHERE r.tin >= g.tin AND r.tin <= g.tout)
                ORDER BY p.price ASC, p.id ASC
                LIMIT 20
            """
        rows = conn.execute(sql, params).fetchall()
        return [(int(r[0]), round(float(r[1]), 4)) for r in rows]


def run_read_benchmarks() -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    print("[2/4] Running 7 Paper-2 callers (AmbitDB GiST + RLS vs Plain Postgres RLS)...")
    gist_sql = """
        SELECT p.id, p.price, p.name
        FROM bench.products p
        WHERE p._ambit_k_idx_bench_price_gist @> ambit.auth_query('products.read')
        ORDER BY p._ambit_k_idx_bench_price_gist <-> ambit.auth_query('products.read'), p.id
        LIMIT 20
    """
    plain_sql = """
        SELECT p.id, p.price, p.name
        FROM bench.products p
        ORDER BY p.price ASC, p.id ASC
        LIMIT 20
    """
    scoped_gist_sql = """
        SELECT p.id, p.price, p.name
        FROM bench.products p
        WHERE p.store_id = 5000
          AND p._ambit_k_idx_bench_price_gist @> ambit.auth_query('products.read')
        ORDER BY p._ambit_k_idx_bench_price_gist <-> ambit.auth_query('products.read'), p.id
        LIMIT 20
    """
    scoped_plain_sql = """
        SELECT p.id, p.price, p.name
        FROM bench.products p
        WHERE p.store_id = 5000
        ORDER BY p.price ASC, p.id ASC
        LIMIT 20
    """

    paper2_scenarios = [
        ("Administrator", "bench_delegate", "caller:admin", 1_000_000, gist_sql, plain_sql, None, None),
        ("Region manager", "bench_delegate", "caller:region_mgr", 2_000, gist_sql, plain_sql, None, None),
        ("Store manager", "bench_delegate", "caller:store_mgr", 100, gist_sql, plain_sql, None, None),
        ("100 stores", "bench_delegate", "caller:100_stores", 10_000, gist_sql, plain_sql, None, None),
        ("10,000 single products", "bench_delegate", "caller:10k_products", 10_000, gist_sql, plain_sql, None, None),
        ("Far end (chain:50)", "bench_delegate", "caller:far_end", 20_000, gist_sql, plain_sql, None, None),
        ("Scoped store manager", "bench_delegate", "caller:store_mgr", 100, scoped_gist_sql, scoped_plain_sql, None, 5000),
        ("Scoped DB role (store:5000)", "bench_scoped_store", "caller:admin", 100, gist_sql, plain_sql, "store:5000", None),
    ]

    paper2_results: list[dict[str, Any]] = []
    for name, role, principal, visible, g_sql, p_sql, scope_res, store_filter in paper2_scenarios:
        ambit_res = measure_query(role, principal, g_sql)
        plain_res = measure_query(role, principal, p_sql)

        # Verify exact top-20 match!
        assert ambit_res["top20"] is not None and len(ambit_res["top20"]) == 20, f"{name}: GiST did not return 20 rows"
        if not plain_res["timed_out"] and plain_res["top20"] is not None:
            assert ambit_res["top20"] == plain_res["top20"], f"{name}: GiST != Plain RLS!"
        else:
            ref = reference_top20(principal, scope_res, store_filter)
            assert ambit_res["top20"] == ref, f"{name}: GiST != Ground Truth!"

        # Drop raw top20 payload from JSON output
        ambit_res.pop("top20", None)
        plain_res.pop("top20", None)

        p_str = f">{plain_res['timeout_ms']}ms (TIMEOUT)" if plain_res["timed_out"] else f"{plain_res['median_ms']:.2f} ms"
        print(
            f"      {name:<28} AmbitDB: {ambit_res['median_ms']:7.2f} ms "
            f"(buf={ambit_res['shared_hit']+ambit_res['shared_read']}) | "
            f"Plain RLS: {p_str}"
        )
        paper2_results.append({
            "caller": name,
            "visible_rows": visible,
            "ambit_gist": ambit_res,
            "plain_rls": plain_res,
            "paper2_pg16": PAPER2_PG16.get(name),
        })

    print("[3/4] Running RQ3 store-count sweep (1, 10, 45, 100, 500 stores)...")
    rq3_scenarios = [
        (1, "caller:rq3_1", 100),
        (10, "caller:rq3_10", 1_000),
        (45, "caller:rq3_45", 4_500),
        (100, "caller:rq3_100", 10_000),
        (500, "caller:rq3_500", 50_000),
    ]
    rq3_results: list[dict[str, Any]] = []
    for stores, principal, visible in rq3_scenarios:
        ambit_res = measure_query("bench_delegate", principal, gist_sql)
        plain_res = measure_query("bench_delegate", principal, plain_sql)
        assert ambit_res["top20"] is not None and len(ambit_res["top20"]) == 20
        if not plain_res["timed_out"] and plain_res["top20"] is not None:
            assert ambit_res["top20"] == plain_res["top20"], f"RQ3 {stores} stores mismatch!"
        ambit_res.pop("top20", None)
        plain_res.pop("top20", None)
        p_str = f">{plain_res['timeout_ms']}ms (TIMEOUT)" if plain_res["timed_out"] else f"{plain_res['median_ms']:.2f} ms"
        print(
            f"      {stores:>3} stores ({visible:>6,} rows)  AmbitDB: {ambit_res['median_ms']:7.2f} ms "
            f"(buf={ambit_res['shared_hit']+ambit_res['shared_read']}) | "
            f"Plain RLS: {p_str}"
        )
        rq3_results.append({
            "stores": stores,
            "visible_rows": visible,
            "ambit_gist": ambit_res,
            "plain_rls": plain_res,
            "paper2_pg16": PAPER2_RQ3[stores],
        })

    return paper2_results, rq3_results


def run_write_benchmarks() -> dict[str, Any]:
    print("[4/4] Running write benchmarks (insert 1, insert 1,000 in 1 tx, move region:123 -> chain:7)...")

    # 1. Insert 1 product (median of 10 runs, real delegate role with auto-resource + GiST maintenance)
    single_times: list[float] = []
    with psycopg.connect(conninfo("bench_delegate"), autocommit=True) as conn:
        for i in range(12):
            t0 = time.perf_counter()
            with conn.transaction():
                conn.execute("SELECT ambit.set_principal('caller:admin')")
                conn.execute(
                    "INSERT INTO bench.products (store_id, price, name) VALUES (%s, %s, %s)",
                    (5000, 42.50 + i * 0.01, f"Single Insert #{i}"),
                )
            elapsed_ms = (time.perf_counter() - t0) * 1000.0
            if i >= 2:  # 2 warmups, 10 measured
                single_times.append(elapsed_ms)
    insert_1_ms = round(statistics.median(single_times), 2)

    # 2. Insert 1,000 products in 1 transaction
    with psycopg.connect(conninfo("bench_delegate"), autocommit=True) as conn:
        t0 = time.perf_counter()
        with conn.transaction():
            conn.execute("SELECT ambit.set_principal('caller:admin')")
            conn.execute("""
                INSERT INTO bench.products (store_id, price, name)
                SELECT 5001, (g * 0.37)::double precision, 'Bulk Product #' || g
                FROM generate_series(1, 1000) g
            """)
        insert_1000_ms = round((time.perf_counter() - t0) * 1000.0, 2)

    # 3. Move region:123 (20 stores, 2,000 products) to chain:7
    with psycopg.connect(conninfo("postgres"), autocommit=True) as conn:
        moved_products_count = conn.execute("""
            SELECT count(*)
            FROM bench.products p
            JOIN ambit.resources pr ON pr.id = p.resource_id
            JOIN ambit.resources reg ON reg.id = 'region:123'
            WHERE pr.tin >= reg.tin AND pr.tin <= reg.tout
        """).fetchone()[0]

        t0 = time.perf_counter()
        with conn.transaction():
            conn.execute(
                "UPDATE ambit.resources SET parent_id = 'chain:7' WHERE id = 'region:123'"
            )
        move_region_ms = round((time.perf_counter() - t0) * 1000.0, 2)

        # Verify chain:7 now sees all 2,000 moved products through GiST index!
        conn.execute("""
            INSERT INTO ambit.principals (id, principal_type, display_name)
            VALUES ('caller:chain7', 'user', 'Chain 7 Verifier')
            ON CONFLICT (id) DO NOTHING;
            INSERT INTO ambit.grants (subject_id, role_id, resource_id)
            VALUES ('caller:chain7', 'reader', 'chain:7');
        """)

    with psycopg.connect(conninfo("bench_delegate"), autocommit=True) as conn:
        with conn.transaction():
            conn.execute("SET TRANSACTION READ ONLY")
            conn.execute("SELECT ambit.set_principal('caller:chain7')")
            chain7_count = conn.execute("""
                SELECT count(*)
                FROM bench.products p
                WHERE p._ambit_k_idx_bench_price_gist @> ambit.auth_query('products.read')
            """).fetchone()[0]
    # chain:7 originally had 10 regions (20,000 products) + moved region:123 (2,000 products) = 22,000
    assert chain7_count == 22_000, f"Expected 22,000 products under chain:7 after move, got {chain7_count}"

    print(f"      Insert 1 product (median of 10):    {insert_1_ms:.2f} ms")
    print(f"      Insert 1,000 products (1 tx):       {insert_1000_ms:.2f} ms ({insert_1000_ms/1000:.2f} ms/row)")
    print(f"      Move region:123 ({moved_products_count:,} products): {move_region_ms:.2f} ms (verified chain:7 sees {chain7_count:,} products)")

    return {
        "insert_1_product_ms": insert_1_ms,
        "insert_1000_products_ms": insert_1000_ms,
        "move_region_123_ms": move_region_ms,
        "move_region_products": moved_products_count,
        "post_move_chain7_visible": chain7_count,
        "paper2_pg16": {
            "insert_1_no_proj_ms": 1.4,
            "insert_1_3_proj_ms": 5.7,
            "insert_1000_no_proj_ms": 211.8,
            "insert_1000_3_proj_ms": 635.6,
            "move_region_no_proj_ms": 5.2,
            "move_region_3_proj_ms": 501.0,
        },
    }


def fmt_ms(res: dict[str, Any]) -> str:
    if res["timed_out"]:
        return f">{res['timeout_ms']:,} (timeout)"
    return f"{res['median_ms']:.2f}"


def fmt_buf(res: dict[str, Any]) -> str:
    if res["timed_out"]:
        return "—"
    return f"{res['shared_hit'] + res['shared_read']:,}"


def write_results_md(data: dict[str, Any]) -> None:
    specs = data["host"]
    setup = data["setup"]
    storage = setup["storage"]
    writes = data["writes"]

    lines: list[str] = [
        "# AmbitDB 1,000,000-Product Benchmark Results",
        "",
        f"Measured on {data['timestamp_utc']} against a live `ambitdb:dev` (PostgreSQL {setup['postgres_version']}) Docker container with real non-superuser `delegate` roles (`bench_delegate`, `bench_scoped_store`) and `FORCE ROW LEVEL SECURITY` enabled on `bench.products`.",
        "",
        "## Hardware and Container Configuration",
        "",
        f"- **Host OS / Architecture:** {specs['os']} ({specs['arch']})",
        f"- **CPU / Memory:** {specs['cpu']} ({specs['cpu_cores']} cores, {specs['ram_gb']} GB RAM)",
        f"- **Database Image:** `ambitdb:dev` (PostgreSQL {setup['postgres_version']} + `pg_ambit` 1.0)",
        f"- **PostgreSQL Settings:** `shared_buffers={setup['shared_buffers']}`, `work_mem={setup['work_mem']}`, `--shm-size=2g`",
        f"- **Dataset:** {setup['resource_count']:,} resources (1 root -> 5 divisions -> 50 chains -> 500 regions -> 10,000 stores -> {setup['product_count']:,} products)",
        "- **Price Distribution:** `((i::bigint * 7919) % 99991)::double precision / 100.0 + CASE WHEN store >= 9801 THEN 1000.0 ELSE 0.0 END` (Chain 50's 20,000 products sit at the very far end of the price sort order)",
        f"- **Reproduce:** `./benchmarks/run.sh`",
        "",
        "## 1. First Page of 20 Products Sorted by Price (Paper 2 Callers)",
        "",
        "Every AmbitDB query ran as a non-superuser `delegate` role with `FORCE ROW LEVEL SECURITY` active and verified 100% exact top-20 equality against ground truth.",
        "",
        "| Caller | Visible Rows | AmbitDB GiST + RLS (ms) | AmbitDB Buffers (hit+read) | Plain Postgres RLS (ms) | Plain RLS Buffers | Paper 2 PG16 Method A (ms) | Paper 2 PG16 Method B Projections (ms) |",
        "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |",
    ]

    for row in data["paper2_callers"]:
        p2 = row.get("paper2_pg16")
        p2_a = f"{p2['a_ms']:.1f}" if p2 else "—"
        p2_b = f"{p2['b_ms']:.1f}" if p2 else "—"
        lines.append(
            f"| {row['caller']} | {row['visible_rows']:,} | **{fmt_ms(row['ambit_gist'])}** | "
            f"{fmt_buf(row['ambit_gist'])} | {fmt_ms(row['plain_rls'])} | {fmt_buf(row['plain_rls'])} | "
            f"{p2_a} | {p2_b} |"
        )

    lines.extend([
        "",
        "## 2. RQ3 Sweep: Number of Granted Stores (1 to 500 Stores)",
        "",
        "| Granted Stores | Visible Rows | AmbitDB GiST + RLS (ms) | AmbitDB Buffers | Plain Postgres RLS (ms) | Plain RLS Buffers | Paper 2 PG16 Method A (ms) | Paper 2 PG16 Method B (ms) |",
        "| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |",
    ])

    for row in data["rq3_sweep"]:
        p2 = row["paper2_pg16"]
        lines.append(
            f"| {row['stores']} | {row['visible_rows']:,} | **{fmt_ms(row['ambit_gist'])}** | "
            f"{fmt_buf(row['ambit_gist'])} | {fmt_ms(row['plain_rls'])} | {fmt_buf(row['plain_rls'])} | "
            f"{p2['a_ms']:.1f} | {p2['b_ms']:.1f} |"
        )

    lines.extend([
        "",
        "## 3. Index Storage (1,000,000 Products, 6 Hierarchy Levels)",
        "",
        "AmbitDB stores one compact GiST entry per product row (no 6x ancestor-row amplification table).",
        "",
        "| Storage Artifact | Size (MB) | Build Time (s) | Notes |",
        "| --- | ---: | ---: | --- |",
        f"| `bench.products` heap | {storage['products_heap_mb']:.1f} | {setup['timings']['load_products_s']:.2f} | 1,000,000 rows including `_ambit_k_idx_bench_price_gist` column |",
        f"| `bench.products` total (heap + all indexes) | {storage['products_total_mb']:.1f} | — | Heap + PK + ResourceId unique + 2 B-trees + 1 GiST index |",
        f"| **AmbitDB GiST price index (`idx_bench_price_gist`)** | **{storage['gist_price_index_mb']:.1f}** | **{setup['timings']['build_gist_s']:.2f}** | Single native GiST index with Euler bounds + 4,096-bit ancestor Bloom filter |",
        f"| Standard B-tree `(price, id)` | {storage['btree_price_index_mb']:.1f} | {setup['timings']['build_btrees_s']:.2f} | Plain Postgres baseline sort index |",
        f"| Standard B-tree `(store_id, price, id)` | {storage['btree_store_price_index_mb']:.1f} | — | Scoped store baseline index |",
        f"| Paper 2 `(Price, Id)` projection (PostgreSQL 16) | {storage['paper2_price_projection_mb']:.1f} | 55.0 | 6,000,000 projection rows (6x amplification) |",
        "",
        "## 4. Write Latencies (1,000,000-Row Table with Active GiST Index & RLS)",
        "",
        "| Operation | AmbitDB (`pg_ambit` + GiST + RLS) (ms) | Paper 2 PG16 Without Projections (ms) | Paper 2 PG16 With 3 Projections (ms) |",
        "| --- | ---: | ---: | ---: |",
        f"| Insert 1 product (auto-resource + GiST update, median of 10) | **{writes['insert_1_product_ms']:.2f}** | {writes['paper2_pg16']['insert_1_no_proj_ms']:.1f} | {writes['paper2_pg16']['insert_1_3_proj_ms']:.1f} |",
        f"| Insert 1,000 products in 1 transaction | **{writes['insert_1000_products_ms']:.2f}** | {writes['paper2_pg16']['insert_1000_no_proj_ms']:.1f} | {writes['paper2_pg16']['insert_1000_3_proj_ms']:.1f} |",
        f"| Move `region:123` ({writes['move_region_products']:,} products) to `chain:7` | **{writes['move_region_123_ms']:.2f}** | {writes['paper2_pg16']['move_region_no_proj_ms']:.1f} | {writes['paper2_pg16']['move_region_3_proj_ms']:.1f} |",
        "",
        f"After moving `region:123` to `chain:7`, `caller:chain7` immediately saw all {writes['post_move_chain7_visible']:,} authorized products (20,000 original + 2,000 moved) through the GiST index with zero manual rebuild.",
        "",
    ])

    (OUT_DIR / "RESULTS.md").write_text("\n".join(lines), encoding="utf-8")


def main() -> None:
    specs = get_host_specs()
    setup = setup_dataset()
    paper2_callers, rq3_sweep = run_read_benchmarks()
    writes = run_write_benchmarks()

    payload = {
        "timestamp_utc": datetime.now(timezone.utc).strftime("%Y-%m-%d %H:%M:%S UTC"),
        "host": specs,
        "setup": setup,
        "paper2_callers": paper2_callers,
        "rq3_sweep": rq3_sweep,
        "writes": writes,
    }

    (OUT_DIR / "results.json").write_text(
        json.dumps(payload, indent=2) + "\n", encoding="utf-8"
    )
    write_results_md(payload)
    print(f"\nWrote {OUT_DIR / 'results.json'} and {OUT_DIR / 'RESULTS.md'}")


if __name__ == "__main__":
    main()
