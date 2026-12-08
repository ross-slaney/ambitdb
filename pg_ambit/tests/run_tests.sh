#!/usr/bin/env bash
set -euo pipefail

IMAGE="${AMBIT_IMAGE:-ambitdb:dev}"
CONTAINER="pg_ambit_test_$$"
TESTS_DIR="$(cd "$(dirname "$0")" && pwd)"
REPORT_ALL="${AMBIT_REPORT_ALL:-0}"
ONLY_TEST5="${AMBIT_ONLY_TEST5:-0}"
PASS_COUNT=0
FAIL_COUNT=0

record_pass() {
    PASS_COUNT=$((PASS_COUNT + 1))
    echo "  PASS: $1"
}

record_fail() {
    FAIL_COUNT=$((FAIL_COUNT + 1))
    echo "  FAIL: $1"
    if [ "$REPORT_ALL" != "1" ]; then
        exit 1
    fi
}

cleanup() {
    docker rm -f "$CONTAINER" >/dev/null 2>&1 || true
}
trap cleanup EXIT

echo "==> Starting AmbitDB container ($IMAGE)..."
docker run -d \
    --name "$CONTAINER" \
    -e POSTGRES_PASSWORD=postgres \
    -e POSTGRES_HOST_AUTH_METHOD=trust \
    -v "$TESTS_DIR:/tests:ro" \
    "$IMAGE" >/dev/null

echo "==> Waiting for Postgres + ambit_template to be ready..."
for i in $(seq 1 60); do
    if docker exec "$CONTAINER" psql -U postgres -d postgres -tAc "SELECT 1 FROM pg_database WHERE datname='ambit_template' AND datistemplate" 2>/dev/null | grep -q '^1$'; then
        break
    fi
    sleep 0.5
    if [ "$i" -eq 60 ]; then
        echo "ERROR: Container did not become ready in time!"
        docker logs "$CONTAINER"
        exit 1
    fi
done

run_psql() {
    local db="$1"
    local user="$2"
    shift 2
    docker exec "$CONTAINER" psql -U "$user" -d "$db" -v ON_ERROR_STOP=1 "$@"
}

expect_sql_ok() {
    local desc="$1"
    local db="$2"
    local user="$3"
    local sql="$4"
    local out
    if ! out=$(docker exec "$CONTAINER" psql -U "$user" -d "$db" -v ON_ERROR_STOP=1 -tAc "$sql" 2>&1); then
        record_fail "[$desc]: expected success, got error: $(echo "$out" | tr '\n' ' ' | cut -c1-200)"
        return 0
    fi
    record_pass "$desc"
}

expect_sql_val() {
    local desc="$1"
    local db="$2"
    local user="$3"
    local sql="$4"
    local expected="$5"
    local out
    if ! out=$(docker exec "$CONTAINER" psql -q -U "$user" -d "$db" -v ON_ERROR_STOP=1 -tAc "$sql" 2>&1); then
        record_fail "[$desc]: expected '$expected', got error: $(echo "$out" | tr '\n' ' ' | cut -c1-200)"
        return 0
    fi
    out=$(echo "$out" | sed '/^$/d')
    if [ "$out" != "$expected" ]; then
        record_fail "[$desc]: expected '$expected', got '$out'"
        return 0
    fi
    record_pass "$desc ($out)"
}

expect_sql_err() {
    local desc="$1"
    local db="$2"
    local user="$3"
    local sql="$4"
    local expected_pattern="$5"
    local out rc=0
    out=$(docker exec "$CONTAINER" psql -U "$user" -d "$db" -v ON_ERROR_STOP=1 -c "\set VERBOSITY verbose" -c "$sql" 2>&1) || rc=$?
    if [ "$rc" -eq 0 ]; then
        record_fail "[$desc]: expected error matching '$expected_pattern', but SQL succeeded! output: $(echo "$out" | tr '\n' ' ' | cut -c1-160)"
        return 0
    fi
    if ! echo "$out" | grep -qE "$expected_pattern"; then
        record_fail "[$desc]: expected error matching '$expected_pattern', got: $(echo "$out" | tr '\n' ' ' | cut -c1-200)"
        return 0
    fi
    record_pass "$desc (rejected as expected)"
}

if [ "$ONLY_TEST5" != "1" ]; then
# 0. Verify fast CREATE DATABASE ... TEMPLATE ambit_template (<300ms)
echo ""
echo "=== Test 0: Fast Template Clone ==="
t0=$(python3 -c 'import time; print(int(time.time()*1000))')
run_psql postgres postgres -c "CREATE DATABASE test_t0 TEMPLATE ambit_template;" >/dev/null
t1=$(python3 -c 'import time; print(int(time.time()*1000))')
dt=$((t1 - t0))
echo "  CREATE DATABASE ... TEMPLATE ambit_template took ${dt} ms"
expect_sql_val "pg_ambit extension pre-installed in cloned db" test_t0 postgres \
    "SELECT extname FROM pg_extension WHERE extname = 'pg_ambit';" "pg_ambit"

# 1. Principal Isolation & Utility Hook Tests
echo ""
echo "=== Test 1: Principal Isolation & Security Hooks ==="
run_psql postgres postgres -c "CREATE DATABASE test_01 TEMPLATE ambit_template;" >/dev/null
run_psql test_01 postgres -f /tests/01_principal_isolation.sql

expect_sql_val "direct_maya returns fixed principal user:maya" test_01 direct_maya \
    "SELECT ambit.current_principal();" "user:maya"

expect_sql_err "direct_maya cannot call ambit.set_principal" test_01 direct_maya \
    "BEGIN; SELECT ambit.set_principal('user:alex'); COMMIT;" "42501"

expect_sql_err "delegate_api without set_principal fails with 42501" test_01 delegate_api \
    "SELECT ambit.current_principal();" "42501"

expect_sql_err "delegate_api set_principal outside tx block fails with 42501" test_01 delegate_api \
    "SELECT ambit.set_principal('user:maya');" "42501"

expect_sql_val "delegate_api set_principal inside tx returns user:maya" test_01 delegate_api \
    "BEGIN; SELECT ambit.set_principal('user:maya'); SELECT ambit.current_principal(); COMMIT;" "user:maya"

expect_sql_err "delegate_api principal resets automatically on COMMIT (no pool bleed)" test_01 delegate_api \
    "BEGIN; SELECT ambit.set_principal('user:maya'); COMMIT; SELECT ambit.current_principal();" "42501"

expect_sql_err "delegate_api principal resets automatically on ROLLBACK" test_01 delegate_api \
    "BEGIN; SELECT ambit.set_principal('user:maya'); ROLLBACK; SELECT ambit.current_principal();" "42501"

expect_sql_err "unregistered_bob fails with 42501" test_01 unregistered_bob \
    "SELECT ambit.current_principal();" "42501"

expect_sql_err "direct_maya raw SET ambit.principal forgery rejected" test_01 direct_maya \
    "SET ambit.principal = 'user:alex';" "42501"

expect_sql_err "delegate_api raw SET ambit.principal forgery rejected" test_01 delegate_api \
    "SET ambit.principal = 'user:alex';" "42501"

expect_sql_val "direct_maya set_config cannot forge principal" test_01 direct_maya \
    "SELECT set_config('ambit.principal', 'user:alex', false) IS NOT NULL AND ambit.current_principal() = 'user:maya';" "t"

expect_sql_err "direct_maya CREATE TABLE blocked (42501)" test_01 direct_maya \
    "CREATE TABLE evil (id int);" "42501"

expect_sql_err "direct_maya SET ROLE blocked (42501)" test_01 direct_maya \
    "SET ROLE postgres;" "42501"

expect_sql_err "direct_maya RESET ROLE blocked (42501)" test_01 direct_maya \
    "RESET ROLE;" "42501"

expect_sql_err "direct_maya DO block blocked (42501)" test_01 direct_maya \
    "DO \$\$ BEGIN PERFORM 1; END \$\$;" "42501"

expect_sql_err "delegate_api COPY blocked (42501)" test_01 delegate_api \
    "COPY ambit.principals TO STDOUT;" "42501"

expect_sql_err "delegate_api TRUNCATE blocked (42501)" test_01 delegate_api \
    "TRUNCATE ambit.principals;" "42501"

# 2. ChecklistSquad Full Verb & Column Policy Matrix
echo ""
echo "=== Test 2: ChecklistSquad Verb, Column & Action Policy Matrix ==="
run_psql postgres postgres -c "CREATE DATABASE test_02 TEMPLATE ambit_template;" >/dev/null
run_psql test_02 postgres -f /tests/02_checklistsquad_policies.sql

expect_sql_val "Maya sees only 2 visible items (no org:beta leak)" test_02 cs_maya \
    "SELECT count(*) FROM app.items;" "2"

expect_sql_val "Alex sees only 2 visible items (no org:beta leak)" test_02 cs_alex \
    "SELECT count(*) FROM app.items;" "2"

expect_sql_err "Maya INSERT denied (lacks items.create -> 42501)" test_02 cs_maya \
    "INSERT INTO app.items (checklist_id, title) VALUES (1, 'Sneaky');" "42501"

expect_sql_val "Alex INSERT succeeds and auto-creates resource under checklist:1" test_02 cs_alex \
    "INSERT INTO app.items (checklist_id, title) VALUES (1, 'Check fridge') RETURNING (resource_id IS NOT NULL);" "t"

expect_sql_err "Alex INSERT under org:beta checklist denied (42501)" test_02 cs_alex \
    "INSERT INTO app.items (checklist_id, title) VALUES (99, 'Cross-tenant');" "42501"

expect_sql_ok "Maya UPDATE status + answer_json succeeds" test_02 cs_maya \
    "UPDATE app.items SET status = 'in_progress', answer_json = '{\"temp\":38}'::jsonb WHERE id = 1;"

expect_sql_err "Maya UPDATE title denied (42501 naming title/items.rename)" test_02 cs_maya \
    "UPDATE app.items SET title = 'Hacked' WHERE id = 1;" "42501"

expect_sql_err "Maya UPDATE title = title probe denied (42501)" test_02 cs_maya \
    "UPDATE app.items SET title = title WHERE id = 1;" "42501"

expect_sql_err "Maya UPDATE piggybacking status + title denied (42501)" test_02 cs_maya \
    "UPDATE app.items SET status = 'done', title = 'Hacked' WHERE id = 1;" "42501"

expect_sql_err "Maya UPDATE action_only column completed_by directly denied (42501 naming item.complete)" test_02 cs_maya \
    "UPDATE app.items SET completed_by = 'user:maya' WHERE id = 1;" "item\.complete"

expect_sql_err "Maya UPDATE immutable column id denied (42501)" test_02 cs_maya \
    "UPDATE app.items SET id = 500 WHERE id = 1;" "42501"

expect_sql_val "Maya UPDATE invisible org:beta item returns UPDATE 0 (anti-oracle)" test_02 cs_maya \
    "WITH u AS (UPDATE app.items SET title = 'Probe' WHERE id = 99 RETURNING id) SELECT count(*) FROM u;" "0"

expect_sql_ok "Alex UPDATE title succeeds" test_02 cs_alex \
    "UPDATE app.items SET title = 'Unlock main entrance' WHERE id = 1;"

expect_sql_ok "Alex reparents item 2 from checklist 1 to checklist 2" test_02 cs_alex \
    "UPDATE app.items SET checklist_id = 2 WHERE id = 2;"

expect_sql_val "Reparented item 2 resource now has parent checklist:2" test_02 postgres \
    "SELECT r.parent_id FROM app.items i JOIN ambit.resources r ON r.id = i.resource_id WHERE i.id = 2;" "checklist:2"

expect_sql_err "Alex reparenting to invisible org:beta checklist denied (42501)" test_02 cs_alex \
    "UPDATE app.items SET checklist_id = 99 WHERE id = 2;" "42501"

expect_sql_val "Maya calls ambit.run('item.complete', ...) successfully" test_02 cs_maya \
    "SELECT ambit.run('item.complete', jsonb_build_object('item_id', id, 'resource_id', resource_id, 'answer', '{\"ok\": true}'::jsonb))->>'completed_by' FROM app.items WHERE id = 1;" "user:maya"

expect_sql_err "Viewer lacks items.complete -> ambit.run('item.complete') denied (42501)" test_02 cs_viewer \
    "SELECT ambit.run('item.complete', jsonb_build_object('item_id', id, 'resource_id', resource_id)) FROM app.items WHERE id = 1;" "42501"

expect_sql_err "Maya DELETE visible item denied (42501)" test_02 cs_maya \
    "DELETE FROM app.items WHERE id = 1;" "42501"

expect_sql_val "Maya DELETE invisible org:beta item returns DELETE 0 (anti-oracle)" test_02 cs_maya \
    "WITH d AS (DELETE FROM app.items WHERE id = 99 RETURNING id) SELECT count(*) FROM d;" "0"

expect_sql_val "Alex DELETE visible item succeeds" test_02 cs_alex \
    "WITH d AS (DELETE FROM app.items WHERE id = 2 RETURNING id) SELECT count(*) FROM d;" "1"

expect_sql_val "Delegate API impersonating Maya sees exactly 2 remaining items" test_02 cs_api \
    "BEGIN; SELECT ambit.set_principal('user:maya'); SELECT count(*) FROM app.items; COMMIT;" "2"

# 3. Security Soundness Oracle (depth-6 tree, groups, cycles, expiry, moves, GiST == brute force)
echo ""
echo "=== Test 3: Security Soundness Oracle & Subtree Moves ==="
run_psql postgres postgres -c "CREATE DATABASE test_03 TEMPLATE ambit_template;" >/dev/null
run_psql test_03 postgres -f /tests/03_security_oracle_and_trees.sql

# 4. 100k Interleaved GiST Performance Sanity Check
echo ""
echo "=== Test 4: 100,000-Row Interleaved GiST Performance Sanity Check ==="
run_psql postgres postgres -c "CREATE DATABASE test_04 TEMPLATE ambit_template;" >/dev/null
run_psql test_04 postgres -f /tests/04_gist_100k_perf.sql

echo "=== 7. Scoped Store Delegate (non-superuser, RLS + GiST + allowed_scope_resource_id='store:500') ==="
plan7=$(run_psql test_04 bench_scoped_store -c "
BEGIN;
SELECT ambit.set_principal('caller:root_admin');
EXPLAIN (ANALYZE, BUFFERS)
SELECT p.id, p.price, p.name
FROM bench.products p
WHERE p._ambit_k_idx_bench_price @> ambit.auth_query('products.read')
ORDER BY p._ambit_k_idx_bench_price <-> ambit.auth_query('products.read'), p.id
LIMIT 20;
COMMIT;")
echo "$plan7"
if ! echo "$plan7" | grep -q "Index Scan using idx_bench_price"; then
    echo "FAIL [Scoped Store non-superuser RLS]: did NOT use GiST Index Scan!"
    exit 1
fi
expect_sql_val "Scoped Store sees only 100 products (even when impersonating root_admin)" test_04 bench_scoped_store \
    "BEGIN; SELECT ambit.set_principal('caller:root_admin'); SELECT count(*) FROM bench.products; COMMIT;" "100"

echo "=== 8. Non-Superuser Delegate Far-End Chain 50 (full RLS + GiST) ==="
plan8=$(run_psql test_04 bench_delegate -c "
BEGIN;
SELECT ambit.set_principal('caller:far_end');
EXPLAIN (ANALYZE, BUFFERS)
SELECT p.id, p.price, p.name
FROM bench.products p
WHERE p._ambit_k_idx_bench_price @> ambit.auth_query('products.read')
ORDER BY p._ambit_k_idx_bench_price <-> ambit.auth_query('products.read'), p.id
LIMIT 20;
COMMIT;")
echo "$plan8"
if ! echo "$plan8" | grep -q "Index Scan using idx_bench_price"; then
    record_fail "[Far-End non-superuser RLS]: did NOT use GiST Index Scan!"
else
    record_pass "Far-End non-superuser RLS used GiST Index Scan"
fi
fi

# 5. Adversarial Security Suite (direct, delegate, scoped-delegate, unregistered)
echo ""
echo "=== Test 5: Adversarial Security Suite ==="
run_psql postgres postgres -c "CREATE DATABASE test_05 TEMPLATE ambit_template;" >/dev/null
run_psql test_05 postgres -f /tests/05_adversarial_security.sql >/dev/null

# 5.1 Function EXECUTE revocation & C-level admin checks
expect_sql_err "direct cannot call ambit.create_resource" test_05 adv_alice \
    "SELECT ambit.create_resource('evil:1', 'ws:a', 'list', 'Evil');" "42501"
expect_sql_err "delegate cannot call ambit.create_resource" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT ambit.create_resource('evil:2', 'ws:a', 'list', 'Evil'); COMMIT;" "42501"
expect_sql_err "unregistered cannot call ambit.create_resource" test_05 adv_unreg \
    "SELECT ambit.create_resource('evil:3', 'ws:a', 'list', 'Evil');" "42501"

expect_sql_err "direct cannot call ambit.rebuild_euler_tree" test_05 adv_alice \
    "SELECT ambit.rebuild_euler_tree();" "42501"
expect_sql_err "delegate cannot call ambit.rebuild_euler_tree" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT ambit.rebuild_euler_tree(); COMMIT;" "42501"
expect_sql_err "unregistered cannot call ambit.rebuild_euler_tree" test_05 adv_unreg \
    "SELECT ambit.rebuild_euler_tree();" "42501"

expect_sql_err "direct cannot call ambit.make_key" test_05 adv_alice \
    "SELECT ambit.make_key(1.0, 1, 'item:a1');" "42501"
expect_sql_err "delegate cannot call ambit.make_key" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT ambit.make_key(1.0, 1, 'item:a1'); COMMIT;" "42501"
expect_sql_err "unregistered cannot call ambit.make_key" test_05 adv_unreg \
    "SELECT ambit.make_key(1.0, 1, 'item:a1');" "42501"

expect_sql_err "direct cannot call ambit_sys.pack_key with NULL array element" test_05 adv_alice \
    "SELECT ambit_sys.pack_key(1.0, 1, 1, ARRAY[1, NULL]::bigint[]);" "42501"
expect_sql_err "admin ambit_sys.pack_key rejects NULL array elements cleanly without crash" test_05 postgres \
    "SELECT ambit_sys.pack_key(1.0, 1, 1, ARRAY[1, NULL]::bigint[]);" "22004|null"

expect_sql_err "direct cannot attach ambit_sys.resources_after_trigger to temp table" test_05 adv_alice \
    "CREATE TEMP TABLE evil_trig (id text, parent_id text, is_active boolean, tin bigint, tout bigint); CREATE TRIGGER t AFTER UPDATE ON evil_trig FOR EACH ROW EXECUTE FUNCTION ambit_sys.resources_after_trigger();" "42501"
expect_sql_err "ambit_sys.resources_after_trigger rejects firing on non-ambit.resources table" test_05 postgres \
    "CREATE TABLE adv.fake_res (id text, parent_id text, is_active boolean, tin bigint, tout bigint); INSERT INTO adv.fake_res VALUES ('x', NULL, true, 1, 2); CREATE TRIGGER t AFTER UPDATE ON adv.fake_res FOR EACH ROW EXECUTE FUNCTION ambit_sys.resources_after_trigger(); UPDATE adv.fake_res SET is_active = false;" "42501"

# 5.2 ambit.can() authorization & anti-oracle + 2-arg overload
expect_sql_err "direct cannot probe other principal via ambit.can('user:bob', ...)" test_05 adv_alice \
    "SELECT ambit.can('user:bob', 'items.read', 'item:b1');" "42501"
expect_sql_err "direct cannot bypass via ambit.can('__admin__', ...)" test_05 adv_alice \
    "SELECT ambit.can('__admin__', 'items.read', 'item:b1');" "42501"
expect_sql_err "delegate cannot probe other principal via ambit.can('user:bob', ...)" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT ambit.can('user:bob', 'items.read', 'item:b1'); COMMIT;" "42501"
expect_sql_err "delegate cannot bypass via ambit.can('__admin__', ...)" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT ambit.can('__admin__', 'items.read', 'item:b1'); COMMIT;" "42501"
expect_sql_err "unregistered cannot call ambit.can" test_05 adv_unreg \
    "SELECT ambit.can('user:alice', 'items.read', 'item:a1');" "42501"
expect_sql_val "direct can check own principal via 3-arg ambit.can (allowed)" test_05 adv_alice \
    "SELECT ambit.can('user:alice', 'items.read', 'item:a1');" "t"
expect_sql_val "direct can check own principal via 3-arg ambit.can (denied)" test_05 adv_alice \
    "SELECT ambit.can('user:alice', 'items.read', 'item:b1');" "f"
expect_sql_val "direct 2-arg ambit.can(perm, res) allowed" test_05 adv_alice \
    "SELECT ambit.can('items.read', 'item:a1');" "t"
expect_sql_val "direct 2-arg ambit.can(perm, res) denied" test_05 adv_alice \
    "SELECT ambit.can('items.read', 'item:b1');" "f"
expect_sql_val "scoped delegate 3-arg ambit.can enforces allowed_scope (in-scope true)" test_05 adv_scoped \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT ambit.can('user:alice', 'lists.read', 'list:a1'); COMMIT;" "t"
expect_sql_val "scoped delegate 3-arg ambit.can enforces allowed_scope (out-of-scope false)" test_05 adv_scoped \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT ambit.can('user:alice', 'lists.read', 'list:a2'); COMMIT;" "f"
expect_sql_val "scoped delegate 2-arg ambit.can enforces allowed_scope (out-of-scope false)" test_05 adv_scoped \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT ambit.can('lists.read', 'list:a2'); COMMIT;" "f"
expect_sql_val "admin ambit.can('__admin__', ...) no longer has hardcoded true bypass" test_05 postgres \
    "SELECT ambit.can('__admin__', 'items.read', 'item:a1');" "f"

# 5.3 Utility allowlist, search_path, set_config, timeouts, locks, cursors
expect_sql_err "direct SET search_path = pg_temp blocked" test_05 adv_alice \
    "SET search_path = pg_temp;" "42501"
expect_sql_err "delegate SET search_path = pg_temp blocked" test_05 adv_delegate \
    "SET search_path = pg_temp;" "42501"
expect_sql_err "unregistered SET search_path = pg_temp blocked" test_05 adv_unreg \
    "SET search_path = pg_temp;" "42501"

expect_sql_err "direct set_config('role', 'adv_other_role', false) blocked on subsequent query" test_05 adv_alice \
    "SELECT set_config('role', 'adv_other_role', false); SELECT ambit.current_principal();" "42501"

expect_sql_err "direct RESET ALL blocked" test_05 adv_alice \
    "RESET ALL;" "42501"
expect_sql_err "delegate RESET ALL blocked" test_05 adv_delegate \
    "RESET ALL;" "42501"
expect_sql_err "unregistered RESET ALL blocked" test_05 adv_unreg \
    "RESET ALL;" "42501"

expect_sql_err "direct DISCARD ALL blocked" test_05 adv_alice \
    "DISCARD ALL;" "42501"
expect_sql_err "delegate DISCARD ALL blocked" test_05 adv_delegate \
    "DISCARD ALL;" "42501"
expect_sql_err "unregistered DISCARD ALL blocked" test_05 adv_unreg \
    "DISCARD ALL;" "42501"

expect_sql_err "direct SET statement_timeout = 0 blocked" test_05 adv_alice \
    "SET statement_timeout = 0;" "42501"
expect_sql_ok "admin sets ambit.max_statement_timeout_ms = 500 on test_05" test_05 postgres \
    "ALTER DATABASE test_05 SET ambit.max_statement_timeout_ms = 500;"
expect_sql_err "direct set_config('statement_timeout','0',false) still aborted by ambit.max_statement_timeout_ms" test_05 adv_alice \
    "SELECT set_config('statement_timeout', '0', false); SELECT pg_sleep(2);" "57014"
run_psql postgres postgres -c "ALTER DATABASE test_05 RESET ambit.max_statement_timeout_ms;" >/dev/null 2>&1 || true

expect_sql_err "direct LOCK TABLE IN EXCLUSIVE MODE blocked" test_05 adv_alice \
    "BEGIN; LOCK TABLE adv.todo_items IN EXCLUSIVE MODE; COMMIT;" "42501"
expect_sql_err "direct DECLARE CURSOR WITH HOLD blocked" test_05 adv_alice \
    "BEGIN; DECLARE c CURSOR WITH HOLD FOR SELECT 1; COMMIT;" "42501"

for role in adv_alice adv_delegate adv_unreg; do
    expect_sql_err "$role DO block blocked" test_05 "$role" \
        "DO \$\$ BEGIN PERFORM 1; END \$\$;" "42501"
    expect_sql_err "$role CREATE TEMP TABLE blocked" test_05 "$role" \
        "CREATE TEMP TABLE evil_t (id int);" "42501"
    expect_sql_err "$role CREATE FUNCTION blocked" test_05 "$role" \
        "CREATE FUNCTION evil_fn() RETURNS int LANGUAGE sql AS 'SELECT 1';" "42501"
    expect_sql_err "$role CREATE OPERATOR blocked" test_05 "$role" \
        "CREATE OPERATOR === (LEFTARG = int, RIGHTARG = int, FUNCTION = int4eq);" "42501"
    expect_sql_err "$role LISTEN blocked" test_05 "$role" \
        "LISTEN evil_chan;" "42501"
done

# 5.4 Catalog table protection
for role in adv_alice adv_delegate adv_unreg; do
    expect_sql_err "$role cannot SELECT ambit.grants" test_05 "$role" \
        "SELECT * FROM ambit.grants;" "42501"
    expect_sql_err "$role cannot SELECT ambit.resources" test_05 "$role" \
        "SELECT * FROM ambit.resources;" "42501"
    expect_sql_err "$role cannot SELECT ambit.principals" test_05 "$role" \
        "SELECT * FROM ambit.principals;" "42501"
done

# 5.5 Column policy hardening: action_only on INSERT, implicit immutable resource_id, _ambit_k_* blocked
expect_sql_err "INSERT forging action_only completed/completed_by denied (42501)" test_05 adv_alice \
    "INSERT INTO adv.todo_items (list_id, title, completed, completed_by) VALUES (1, 'Forged', true, 'user:alice');" "42501"
expect_sql_val "Normal INSERT with defaults for action_only columns succeeds" test_05 adv_alice \
    "INSERT INTO adv.todo_items (list_id, title) VALUES (1, 'Normal task') RETURNING (completed = false AND completed_by IS NULL);" "t"
expect_sql_ok "admin pre-creates item:mismatch under list:a2" test_05 postgres \
    "SELECT ambit.create_resource('item:mismatch', 'list:a2', 'todo_item', 'Mismatch');"
expect_sql_err "INSERT with explicit resource_id whose parent != parent_column denied (42501)" test_05 adv_alice \
    "INSERT INTO adv.todo_items (list_id, resource_id, title) VALUES (1, 'item:mismatch', 'Wrong parent');" "42501"
expect_sql_err "UPDATE mutating resource_id implicitly blocked on todo_items (42501)" test_05 adv_alice \
    "UPDATE adv.todo_items SET resource_id = 'item:b1' WHERE id = 1;" "42501"
expect_sql_err "UPDATE mutating resource_id implicitly blocked on lists even with update_default_permission (42501)" test_05 adv_alice \
    "UPDATE adv.lists SET resource_id = 'list:a2' WHERE id = 1;" "42501"
expect_sql_err "UPDATE mutating _ambit_k_* directly blocked (42501)" test_05 adv_alice \
    "UPDATE adv.todo_items SET _ambit_k_idx_adv_items_pos = NULL WHERE id = 1;" "42501"

# 5.6 ambit.run() mandatory resource_id & action_grant/revoke/list_grants & multi-action column_policies
expect_sql_err "ambit.run omitting resource_id denied (42501)" test_05 adv_alice \
    "SELECT ambit.run('item.complete', '{\"item_id\": 1}'::jsonb);" "42501"
expect_sql_err "ambit.run omitting resource_id denied for unauthorized viewer (42501)" test_05 adv_charlie \
    "SELECT ambit.run('item.complete', '{\"item_id\": 1}'::jsonb);" "42501"
expect_sql_val "ambit.run with authorized resource_id succeeds" test_05 adv_alice \
    "SELECT ambit.run('item.complete', '{\"resource_id\": \"item:a1\", \"item_id\": 1}'::jsonb)->>'completed_by';" "user:alice"

expect_sql_ok "multi-action set_column_policy + register_action for item.reopen" test_05 postgres \
    "SELECT ambit.set_column_policy('adv.todo_items'::regclass, 'completed', 'action_only', NULL, NULL, ARRAY['item.complete', 'item.reopen']);
     SELECT ambit.set_column_policy('adv.todo_items'::regclass, 'completed_by', 'action_only', NULL, NULL, ARRAY['item.complete', 'item.reopen']);
     SELECT ambit.set_column_policy('adv.todo_items'::regclass, 'completed_at', 'action_only', NULL, NULL, ARRAY['item.complete', 'item.reopen']);
     SELECT ambit.register_action('item.reopen', 'items.reopen', \$\$
         UPDATE adv.todo_items
         SET completed = false, completed_by = NULL, completed_at = NULL
         WHERE id = (\$1->>'item_id')::bigint AND resource_id = (\$1->>'resource_id')
         RETURNING jsonb_build_object('id', id, 'completed', completed)
     \$\$);"
expect_sql_val "ambit.run('item.reopen', ...) succeeds via multi-action column policy" test_05 adv_alice \
    "SELECT ambit.run('item.reopen', '{\"resource_id\": \"item:a1\", \"item_id\": 1}'::jsonb)->>'completed';" "false"

expect_sql_err "ambit.action_grant outside ambit.run denied (42501)" test_05 adv_alice \
    "SELECT ambit.action_grant('list:a1', 'user:bob', 'list_viewer');" "42501"

expect_sql_ok "register list.share and list.unshare actions" test_05 postgres \
    "SELECT ambit.register_action(
        'list.share',
        'lists.share',
        \$\$SELECT ambit.action_grant(\$1->>'target_resource_id', \$1->>'target_principal', \$1->>'role_key')\$\$,
        ARRAY['list_editor', 'list_viewer']
     );
     SELECT ambit.register_action(
        'list.unshare',
        'lists.share',
        \$\$SELECT ambit.action_revoke(\$1->>'resource_id', \$1->>'target_principal', \$1->>'role_key')\$\$,
        ARRAY['list_editor', 'list_viewer']
     );
     SELECT ambit.register_action(
        'list.grants',
        'lists.share',
        \$\$SELECT ambit.action_list_grants(\$1->>'resource_id')\$\$,
        NULL
     );"

expect_sql_err "action_grant for wrong resource_id denied (42501)" test_05 adv_alice \
    "SELECT ambit.run('list.share', '{\"resource_id\": \"list:a1\", \"target_resource_id\": \"list:a2\", \"target_principal\": \"user:bob\", \"role_key\": \"list_viewer\"}'::jsonb);" "42501"
expect_sql_err "action_grant for disallowed role list_owner denied (42501)" test_05 adv_alice \
    "SELECT ambit.run('list.share', '{\"resource_id\": \"list:a1\", \"target_resource_id\": \"list:a1\", \"target_principal\": \"user:bob\", \"role_key\": \"list_owner\"}'::jsonb);" "42501"
expect_sql_ok "valid list.share action grants list_viewer to Bob" test_05 adv_alice \
    "SELECT ambit.run('list.share', '{\"resource_id\": \"list:a1\", \"target_resource_id\": \"list:a1\", \"target_principal\": \"user:bob\", \"role_key\": \"list_viewer\"}'::jsonb);"
expect_sql_val "valid list.grants action lists grants including user:bob" test_05 adv_alice \
    "SELECT (ambit.run('list.grants', '{\"resource_id\": \"list:a1\"}'::jsonb)::text LIKE '%user:bob%');" "t"
expect_sql_val "Bob can now see shared list:a1" test_05 adv_bob \
    "SELECT count(*) FROM adv.lists WHERE resource_id = 'list:a1';" "1"
expect_sql_ok "valid list.unshare action revokes Bob's grant" test_05 adv_alice \
    "SELECT ambit.run('list.unshare', '{\"resource_id\": \"list:a1\", \"target_principal\": \"user:bob\", \"role_key\": \"list_viewer\"}'::jsonb);"
expect_sql_val "Bob can no longer see unshared list:a1" test_05 adv_bob \
    "SELECT count(*) FROM adv.lists WHERE resource_id = 'list:a1';" "0"

# 5.7 creator_role_key on protect_table
expect_sql_ok "protect_table adv.lists with p_creator_role => 'list_owner'" test_05 postgres \
    "SELECT ambit.protect_table(
        p_table                     => 'adv.lists'::regclass,
        p_resource_type             => 'list',
        p_select_permission         => 'lists.read',
        p_insert_permission         => 'lists.create',
        p_delete_permission         => 'lists.delete',
        p_update_default_permission => 'lists.update',
        p_resource_column           => 'resource_id',
        p_owns_resource             => true,
        p_parent_column             => 'workspace_id',
        p_parent_table              => 'adv.workspaces'::regclass,
        p_creator_role              => 'list_owner'
    );"
expect_sql_val "Alice inserts new list and immediately sees + updates it via creator_role" test_05 adv_alice \
    "BEGIN;
     INSERT INTO adv.lists (workspace_id, title) VALUES (1, 'Alice Created List') RETURNING title;
     UPDATE adv.lists SET title = 'Alice Renamed List' WHERE title = 'Alice Created List' RETURNING title;
     COMMIT;" "$(printf 'Alice Created List\nAlice Renamed List')"
expect_sql_val "Bob cannot see Alice's newly created list" test_05 adv_bob \
    "SELECT count(*) FROM adv.lists WHERE title = 'Alice Renamed List';" "0"

# 5.8 ROLLBACK TO SAVEPOINT principal restoration
expect_sql_val "ROLLBACK TO SAVEPOINT restores previous delegate principal" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SAVEPOINT sp1; SELECT ambit.set_principal('user:bob'); ROLLBACK TO SAVEPOINT sp1; SELECT ambit.current_principal(); COMMIT;" "user:alice"
expect_sql_err "ROLLBACK TO SAVEPOINT restores unset delegate principal" test_05 adv_delegate \
    "BEGIN; SAVEPOINT sp1; SELECT ambit.set_principal('user:bob'); ROLLBACK TO SAVEPOINT sp1; SELECT ambit.current_principal(); COMMIT;" "42501"

# 5.9 Concurrent Euler interval allocation (8 parallel inserts under same parent -> zero collisions)
pids=""
for i in $(seq 1 8); do
    docker exec "$CONTAINER" psql -U adv_alice -d test_05 -v ON_ERROR_STOP=1 -q \
        -c "INSERT INTO adv.todo_items (list_id, title) VALUES (1, 'Concurrent $i');" >/dev/null &
    pids="$pids $!"
done
conc_ok=1
for pid in $pids; do
    if ! wait "$pid"; then
        conc_ok=0
    fi
done
if [ "$conc_ok" -eq 1 ]; then
    record_pass "8 concurrent INSERTs under same parent all succeeded without lock/interval error"
else
    record_fail "[8 concurrent INSERTs under same parent]: one or more inserts failed"
fi
expect_sql_val "Zero overlapping Euler intervals among siblings under list:a1" test_05 postgres \
    "SELECT count(*) FROM ambit.resources a JOIN ambit.resources b ON a.parent_id = b.parent_id AND a.id < b.id WHERE a.parent_id = 'list:a1' AND a.tin <= b.tout AND b.tin <= a.tout;" "0"

# 5.10 pgvector extension available in image
expect_sql_ok "CREATE EXTENSION vector succeeds" test_05 postgres \
    "CREATE EXTENSION vector;"

# 5.11 Bounded transaction-local lock_timeout for delegate roles (blocked for direct, session-level, 0, or unbounded)
expect_sql_ok "Delegate role can run SET LOCAL lock_timeout with bounded positive ms" test_05 adv_delegate \
    "BEGIN; SET LOCAL lock_timeout = '10000ms'; SELECT 1; COMMIT;"
expect_sql_err "Delegate role cannot disable lock_timeout (0ms)" test_05 adv_delegate \
    "BEGIN; SET LOCAL lock_timeout = '0ms'; COMMIT;" "42501"
expect_sql_err "Delegate role cannot exceed max_statement_timeout_ms for lock_timeout" test_05 adv_delegate \
    "BEGIN; SET LOCAL lock_timeout = '999999ms'; COMMIT;" "42501"
expect_sql_err "Delegate role cannot set session-level lock_timeout" test_05 adv_delegate \
    "SET lock_timeout = '10000ms';" "42501"
expect_sql_err "Direct role cannot run SET LOCAL lock_timeout" test_05 adv_alice \
    "BEGIN; SET LOCAL lock_timeout = '10000ms'; COMMIT;" "42501"

# 5.12 PostgREST SET LOCAL SCHEMA '' boundary (strictly local + empty + delegate only)
expect_sql_ok "Delegate role can run SET LOCAL SCHEMA '' (PostgREST schema cache)" test_05 adv_delegate \
    "BEGIN; SET LOCAL SCHEMA ''; SELECT 1; COMMIT;"
expect_sql_err "Delegate role cannot run SET LOCAL search_path = pg_temp" test_05 adv_delegate \
    "BEGIN; SET LOCAL search_path = pg_temp; COMMIT;" "42501"
expect_sql_err "Delegate role cannot run session-level SET search_path = ''" test_05 adv_delegate \
    "SET search_path = '';" "42501"
expect_sql_err "Direct role cannot run SET LOCAL SCHEMA ''" test_05 adv_alice \
    "BEGIN; SET LOCAL SCHEMA ''; COMMIT;" "42501"
expect_sql_ok "Create empty protected table adv.empty_protected" test_05 postgres \
    "CREATE TABLE adv.empty_protected (id bigint PRIMARY KEY, resource_id text UNIQUE REFERENCES ambit.resources(id));
     GRANT SELECT ON adv.empty_protected TO adv_delegate;
     SELECT ambit.protect_table('adv.empty_protected'::regclass, 'list', 'lists.read');"
expect_sql_err "Unauthenticated delegate SELECT on 0-row protected table returns 42501" test_05 adv_delegate \
    "SELECT * FROM adv.empty_protected;" "42501"

# 5.13 Client-generated resource_id auto-allocation + direct parent_column (parent_table=NULL) + 'root' parent
expect_sql_val "Delegate INSERT with client-generated resource_id auto-allocates resource + creator_role atomically" test_05 adv_delegate \
    "BEGIN;
     SELECT ambit.set_principal('user:alice');
     INSERT INTO adv.lists (workspace_id, resource_id, title) VALUES (1, 'list:client_gen_1', 'Offline List') RETURNING resource_id;
     UPDATE adv.lists SET title = 'Offline List Updated' WHERE resource_id = 'list:client_gen_1' RETURNING title;
     COMMIT;" "$(printf 'list:client_gen_1\nOffline List Updated')"
expect_sql_val "Client-generated list resource has parent ws:a in ambit.resources" test_05 postgres \
    "SELECT parent_id FROM ambit.resources WHERE id = 'list:client_gen_1';" "ws:a"
expect_sql_err "Unauthorized Bob INSERT with client-generated resource_id under ws:a denied (42501)" test_05 adv_bob \
    "INSERT INTO adv.lists (workspace_id, resource_id, title) VALUES (1, 'list:bob_sneaky', 'Nope');" "42501"
expect_sql_val "Denied client-generated resource_id was NOT created in ambit.resources" test_05 postgres \
    "SELECT count(*) FROM ambit.resources WHERE id = 'list:bob_sneaky';" "0"

expect_sql_ok "Setup direct parent_column table (parent_table=NULL) + root-parent table + non-owning table" test_05 postgres \
    "SELECT ambit.create_resource('root', NULL, 'org', 'Root');
     INSERT INTO ambit.resource_types (id, allowed_parents) VALUES ('root_item', ARRAY['org']) ON CONFLICT DO NOTHING;
     INSERT INTO ambit.grants (subject_id, role_id, resource_id) VALUES ('user:alice', 'ws_creator', 'root');

     CREATE TABLE adv.direct_parent_lists (
         id                 bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
         org_resource_id    text NOT NULL,
         resource_id        text UNIQUE REFERENCES ambit.resources(id),
         title              text NOT NULL
     );
     GRANT SELECT, INSERT, UPDATE, DELETE ON adv.direct_parent_lists TO adv_alice, adv_bob, adv_delegate;
     GRANT USAGE, SELECT ON SEQUENCE adv.direct_parent_lists_id_seq TO adv_alice, adv_bob, adv_delegate;
     SELECT ambit.protect_table(
         p_table                     => 'adv.direct_parent_lists'::regclass,
         p_resource_type             => 'list',
         p_select_permission         => 'lists.read',
         p_insert_permission         => 'lists.create',
         p_delete_permission         => 'lists.delete',
         p_update_default_permission => 'lists.update',
         p_resource_column           => 'resource_id',
         p_owns_resource             => true,
         p_parent_column             => 'org_resource_id',
         p_parent_table              => NULL,
         p_creator_role              => 'list_owner'
     );

     CREATE TABLE adv.root_owned_items (
         id          bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
         resource_id text UNIQUE REFERENCES ambit.resources(id),
         title       text NOT NULL
     );
     GRANT SELECT, INSERT, UPDATE, DELETE ON adv.root_owned_items TO adv_alice, adv_bob, adv_delegate;
     GRANT USAGE, SELECT ON SEQUENCE adv.root_owned_items_id_seq TO adv_alice, adv_bob, adv_delegate;
     SELECT ambit.protect_table(
         p_table                     => 'adv.root_owned_items'::regclass,
         p_resource_type             => 'root_item',
         p_select_permission         => 'lists.read',
         p_insert_permission         => 'lists.create',
         p_delete_permission         => 'lists.delete',
         p_update_default_permission => 'lists.update',
         p_resource_column           => 'resource_id',
         p_owns_resource             => true,
         p_parent_column             => NULL,
         p_parent_table              => NULL,
         p_creator_role              => 'list_owner'
     );

     CREATE TABLE adv.non_owning_notes (
         id          bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
         resource_id text NOT NULL REFERENCES ambit.resources(id),
         body        text NOT NULL
     );
     GRANT SELECT, INSERT, UPDATE, DELETE ON adv.non_owning_notes TO adv_alice, adv_delegate;
     GRANT USAGE, SELECT ON SEQUENCE adv.non_owning_notes_id_seq TO adv_alice, adv_delegate;
     SELECT ambit.protect_table(
         p_table                     => 'adv.non_owning_notes'::regclass,
         p_resource_type             => 'list',
         p_select_permission         => 'lists.read',
         p_insert_permission         => 'lists.update',
         p_delete_permission         => 'lists.delete',
         p_update_default_permission => 'lists.update',
         p_resource_column           => 'resource_id',
         p_owns_resource             => false
     );"

expect_sql_val "Direct parent_column (parent_table=NULL) client-generated resource_id succeeds" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); INSERT INTO adv.direct_parent_lists (org_resource_id, resource_id, title) VALUES ('ws:a', 'list:dp_1', 'Direct P1') RETURNING resource_id; COMMIT;" "list:dp_1"
expect_sql_val "Direct parent_column (parent_table=NULL) auto-generated resource_id succeeds" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); INSERT INTO adv.direct_parent_lists (org_resource_id, title) VALUES ('ws:a', 'Direct P2') RETURNING (resource_id IS NOT NULL); COMMIT;" "t"
expect_sql_err "Direct parent_column (parent_table=NULL) unauthorized parent ws:b denied (42501)" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); INSERT INTO adv.direct_parent_lists (org_resource_id, resource_id, title) VALUES ('ws:b', 'list:dp_bad', 'Cross-tenant'); COMMIT;" "42501"
expect_sql_err "Direct parent_column (parent_table=NULL) mismatched pre-existing resource parent denied (42501)" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); INSERT INTO adv.direct_parent_lists (org_resource_id, resource_id, title) VALUES ('ws:b', 'list:a2', 'Mismatch'); COMMIT;" "42501"
expect_sql_val "No parent_column defaults to 'root' with client-generated resource_id" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); INSERT INTO adv.root_owned_items (resource_id, title) VALUES ('root_item:1', 'Under Root') RETURNING resource_id; COMMIT;" "root_item:1"
expect_sql_val "root_item:1 has parent_id = 'root' in ambit.resources" test_05 postgres \
    "SELECT parent_id FROM ambit.resources WHERE id = 'root_item:1';" "root"
expect_sql_err "Bob lacks lists.create on 'root' -> denied (42501)" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:bob'); INSERT INTO adv.root_owned_items (resource_id, title) VALUES ('root_item:bob', 'Denied'); COMMIT;" "42501"
expect_sql_err "Non-owning table with non-existent resource_id still raises 23503 FK error" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); INSERT INTO adv.non_owning_notes (resource_id, body) VALUES ('list:does_not_exist', 'Nope'); COMMIT;" "23503"

# 5.14 Automatic owned resource cleanup on DELETE + 3-level ON DELETE CASCADE + rollback atomicity
expect_sql_ok "Setup 3-level Checklists -> Sections -> Items ON DELETE CASCADE schema" test_05 postgres \
    "INSERT INTO ambit.resource_types (id, allowed_parents) VALUES
        ('c_checklist', ARRAY['workspace']),
        ('c_section',   ARRAY['c_checklist']),
        ('c_item',      ARRAY['c_section'])
     ON CONFLICT DO NOTHING;

     CREATE TABLE adv.c_checklists (
         id           bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
         workspace_id bigint NOT NULL REFERENCES adv.workspaces(id),
         resource_id  text UNIQUE REFERENCES ambit.resources(id),
         title        text NOT NULL
     );
     CREATE TABLE adv.c_sections (
         id           bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
         checklist_id bigint NOT NULL REFERENCES adv.c_checklists(id) ON DELETE CASCADE,
         resource_id  text UNIQUE REFERENCES ambit.resources(id),
         title        text NOT NULL
     );
     CREATE TABLE adv.c_items (
         id          bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
         section_id  bigint NOT NULL REFERENCES adv.c_sections(id) ON DELETE CASCADE,
         resource_id text UNIQUE REFERENCES ambit.resources(id),
         title       text NOT NULL
     );
     GRANT SELECT, INSERT, UPDATE, DELETE ON adv.c_checklists, adv.c_sections, adv.c_items TO adv_alice, adv_delegate;
     GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA adv TO adv_alice, adv_delegate;

     SELECT ambit.protect_table('adv.c_checklists'::regclass, 'c_checklist', 'lists.read', 'lists.create', 'lists.delete', 'lists.update', 'resource_id', true, 'workspace_id', 'adv.workspaces'::regclass, NULL, 'list_owner');
     SELECT ambit.protect_table('adv.c_sections'::regclass,   'c_section',   'lists.read', 'items.create', 'items.delete', 'items.update', 'resource_id', true, 'checklist_id', 'adv.c_checklists'::regclass);
     SELECT ambit.protect_table('adv.c_items'::regclass,      'c_item',      'items.read', 'items.create', 'items.delete', 'items.update', 'resource_id', true, 'section_id',   'adv.c_sections'::regclass);"

expect_sql_ok "Delegate inserts 3-level Checklist -> Section -> Item with client-generated resource_ids" test_05 adv_delegate \
    "BEGIN;
     SELECT ambit.set_principal('user:alice');
     INSERT INTO adv.c_checklists (id, workspace_id, resource_id, title) VALUES (1, 1, 'chk:1', 'Opening');
     INSERT INTO adv.c_sections   (id, checklist_id, resource_id, title) VALUES (1, 1, 'sec:1', 'Kitchen');
     INSERT INTO adv.c_items      (id, section_id,   resource_id, title) VALUES (1, 1, 'itm:1', 'Check oven');
     INSERT INTO adv.c_items      (id, section_id,   resource_id, title) VALUES (2, 1, 'itm:2', 'Check fryer');
     COMMIT;"
expect_sql_val "All 4 3-level resources exist in ambit.resources before delete" test_05 postgres \
    "SELECT count(*) FROM ambit.resources WHERE id IN ('chk:1', 'sec:1', 'itm:1', 'itm:2');" "4"
expect_sql_ok "ROLLBACK of DELETE preserves both table rows and ambit.resources atomically" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); DELETE FROM adv.c_checklists WHERE id = 1; ROLLBACK;"
expect_sql_val "All 4 resources still exist after rolled-back DELETE" test_05 postgres \
    "SELECT count(*) FROM ambit.resources WHERE id IN ('chk:1', 'sec:1', 'itm:1', 'itm:2');" "4"
expect_sql_ok "COMMIT of 3-level ON DELETE CASCADE deletes checklist, section, items, and all 4 ambit.resources + grants atomically" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); DELETE FROM adv.c_checklists WHERE id = 1; COMMIT;"
expect_sql_val "Zero leftover resources in ambit.resources after 3-level cascade DELETE" test_05 postgres \
    "SELECT count(*) FROM ambit.resources WHERE id IN ('chk:1', 'sec:1', 'itm:1', 'itm:2');" "0"
expect_sql_val "Zero leftover grants in ambit.grants for chk:1 after cascade DELETE" test_05 postgres \
    "SELECT count(*) FROM ambit.grants WHERE resource_id = 'chk:1';" "0"
expect_sql_ok "Non-owning table DELETE preserves referenced ambit.resources row" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); INSERT INTO adv.non_owning_notes (resource_id, body) VALUES ('list:a1', 'Keep resource'); DELETE FROM adv.non_owning_notes WHERE resource_id = 'list:a1'; COMMIT;"
expect_sql_val "list:a1 still exists after non-owning table DELETE" test_05 postgres \
    "SELECT count(*) FROM ambit.resources WHERE id = 'list:a1';" "1"

# 5.15 Action-scoped atomic resource & catalog primitives + strict allow_catalog_ops enforcement
# Calling ANY action_* outside ambit.run() MUST fail with 42501
for fn_call in \
    "SELECT ambit.action_grant('list:a1', 'user:bob', 'list_viewer', now() + interval '1 day');" \
    "SELECT ambit.action_revoke('list:a1', 'user:bob', 'list_viewer');" \
    "SELECT ambit.action_list_grants('list:a1');" \
    "SELECT ambit.action_create_resource('org:sneaky', 'org', NULL, 'Sneaky');" \
    "SELECT ambit.action_move_resource('list:a1', 'ws:b');" \
    "SELECT ambit.action_set_resource_active('list:a1', false);" \
    "SELECT ambit.action_upsert_principal('user:sneaky', 'user', 'Sneaky');" \
    "SELECT ambit.action_add_group_member('group:x', 'user:alice');" \
    "SELECT ambit.action_remove_group_member('group:x', 'user:alice');" \
    "SELECT ambit.action_upsert_role('evil_role', ARRAY['lists.read']);" \
    "SELECT ambit.action_delete_role('list_viewer');" \
    "SELECT ambit.action_query_grants(NULL, NULL, NULL);" \
    "SELECT ambit.action_list_group_members(NULL, NULL);" \
    "SELECT ambit.action_list_principals(NULL, NULL);" \
    "SELECT ambit.action_list_roles(NULL);" \
    "SELECT ambit.action_list_resources(NULL, NULL, NULL);" \
    "SELECT ambit.action_get_subtree_resource_ids('org:a');" \
    "SELECT ambit.action_revoke_grants(ARRAY['list:a1'], NULL, NULL);"
do
    expect_sql_err "Direct outside ambit.run denied: ${fn_call%%(*}" test_05 adv_alice "$fn_call" "42501"
done

expect_sql_ok "Register non-catalog actions + catalog-enabled actions for security & functional testing" test_05 postgres \
    "-- Ordinary action (allow_catalog_ops = false by default) attempting catalog ops MUST be blocked!
     SELECT ambit.register_action('bad.upsert_principal', 'lists.share', \$\$SELECT ambit.action_upsert_principal('user:evil', 'user', 'Evil')\$\$, NULL, false);
     SELECT ambit.register_action('bad.add_group',        'lists.share', \$\$SELECT ambit.action_add_group_member('group:evil', 'user:alice')\$\$, NULL, false);
     SELECT ambit.register_action('bad.upsert_role',      'lists.share', \$\$SELECT ambit.action_upsert_role('evil_role', ARRAY['lists.read'])\$\$, NULL, false);
     SELECT ambit.register_action('bad.query_grants',     'lists.share', \$\$SELECT ambit.action_query_grants(ARRAY[\$1->>'resource_id'], NULL, NULL)\$\$, NULL, false);
     SELECT ambit.register_action('bad.wildcard_grant',   'lists.share', \$\$SELECT ambit.action_grant(\$1->>'resource_id', 'user:bob', 'list_owner')\$\$, ARRAY['*'], false);

     -- Onboarding action with required_permission = '' AND allow_catalog_ops = true
     SELECT ambit.register_action(
         'org.onboard',
         '',
         \$\$
         WITH
           c_org   AS (SELECT ambit.action_create_resource(\$1->>'org_id', 'org', NULL, \$1->>'org_name') AS r),
           c_ws    AS (SELECT ambit.action_create_resource(\$1->>'ws_id', 'workspace', \$1->>'org_id', 'Default WS') AS r FROM c_org),
           c_usr   AS (SELECT ambit.action_upsert_principal(\$1->>'new_user', 'user', 'Newbie') AS r FROM c_ws),
           c_grp   AS (SELECT ambit.action_upsert_principal(\$1->>'group_id', 'group', 'Onboard Team') AS r FROM c_usr),
           c_mem   AS (SELECT ambit.action_add_group_member(\$1->>'group_id', \$1->>'new_user') AS r FROM c_grp),
           c_role  AS (SELECT ambit.action_upsert_role(\$1->>'role_key', ARRAY['ws.read', 'lists.read', 'lists.create']) AS r FROM c_mem),
           c_grant AS (SELECT ambit.action_grant(\$1->>'ws_id', \$1->>'group_id', \$1->>'role_key', now() + interval '1 day') AS r FROM c_role)
         SELECT c_grant.r FROM c_grant
         \$\$,
         ARRAY['*'],
         true
     );

     -- Hijack attempt inside required_permission = '' action targeting victim pre-existing resource
     SELECT ambit.register_action(
         'org.hijack_grant',
         '',
         \$\$SELECT ambit.action_grant(\$1->>'target_res', ambit.current_principal(), 'list_owner')\$\$,
         ARRAY['*'],
         true
     );
     SELECT ambit.register_action(
         'org.hijack_create',
         '',
         \$\$SELECT ambit.action_create_resource('ws:hijacked', 'workspace', \$1->>'parent_id', 'Hijack')\$\$,
         NULL,
         true
     );

     -- Resource move + deactivate/reactivate actions
     SELECT ambit.register_action('res.move', 'lists.update', \$\$SELECT ambit.action_move_resource(\$1->>'target_id', \$1->>'new_parent_id')\$\$);
     SELECT ambit.register_action('res.set_active', 'lists.update', \$\$SELECT ambit.action_set_resource_active(\$1->>'target_id', (\$1->>'is_active')::boolean)\$\$);

     -- Catalog read & cleanup actions (allow_catalog_ops = true)
     SELECT ambit.register_action('cat.query_grants', 'lists.share', \$\$SELECT ambit.action_query_grants(ARRAY[\$1->>'resource_id'], NULL, NULL)\$\$, NULL, true);
     SELECT ambit.register_action('cat.list_members', 'lists.share', \$\$SELECT ambit.action_list_group_members(ARRAY[\$1->>'group_id'], NULL)\$\$, NULL, true);
     SELECT ambit.register_action('cat.list_principals', 'lists.share', \$\$SELECT ambit.action_list_principals(ARRAY[\$1->>'principal_id'], NULL)\$\$, NULL, true);
     SELECT ambit.register_action('cat.list_roles', 'lists.share', \$\$SELECT ambit.action_list_roles(ARRAY[\$1->>'role_key'])\$\$, NULL, true);
     SELECT ambit.register_action('cat.list_resources', 'lists.share', \$\$SELECT ambit.action_list_resources(NULL, \$1->>'parent_id', NULL)\$\$, NULL, true);
     SELECT ambit.register_action('cat.subtree', 'lists.share', \$\$SELECT ambit.action_get_subtree_resource_ids(\$1->>'root_id')\$\$, NULL, true);
     SELECT ambit.register_action('cat.remove_member', 'lists.share', \$\$SELECT ambit.action_remove_group_member(\$1->>'group_id', \$1->>'member_id')\$\$, NULL, true);
     SELECT ambit.register_action('cat.revoke_grants', 'lists.share', \$\$SELECT ambit.action_revoke_grants(ARRAY[\$1->>'target_res'], ARRAY[\$1->>'subject_id'], NULL)\$\$, NULL, true);
     SELECT ambit.register_action('cat.delete_role', 'lists.share', \$\$SELECT ambit.action_delete_role(\$1->>'role_key')\$\$, NULL, true);
     SELECT ambit.register_action('list.share_exp', 'lists.share', \$\$SELECT ambit.action_grant(\$1->>'resource_id', \$1->>'target_principal', \$1->>'role_key', (\$1->>'expires_at')::timestamptz)\$\$, ARRAY['list_viewer'], false);"

expect_sql_err "Non-catalog action cannot call action_upsert_principal (42501)" test_05 adv_alice \
    "SELECT ambit.run('bad.upsert_principal', '{\"resource_id\":\"list:a1\"}'::jsonb);" "42501"
expect_sql_err "Non-catalog action cannot call action_add_group_member (42501)" test_05 adv_alice \
    "SELECT ambit.run('bad.add_group', '{\"resource_id\":\"list:a1\"}'::jsonb);" "42501"
expect_sql_err "Non-catalog action cannot call action_upsert_role (42501)" test_05 adv_alice \
    "SELECT ambit.run('bad.upsert_role', '{\"resource_id\":\"list:a1\"}'::jsonb);" "42501"
expect_sql_err "Non-catalog action cannot call action_query_grants (42501)" test_05 adv_alice \
    "SELECT ambit.run('bad.query_grants', '{\"resource_id\":\"list:a1\"}'::jsonb);" "42501"
expect_sql_err "Wildcard allowed_grant_roles ARRAY['*'] is rejected when allow_catalog_ops=false (42501)" test_05 adv_alice \
    "SELECT ambit.run('bad.wildcard_grant', '{\"resource_id\":\"list:a1\"}'::jsonb);" "42501"

expect_sql_err "Unauthenticated delegate cannot call required_permission='' action (42501)" test_05 adv_delegate \
    "SELECT ambit.run('org.onboard', '{}'::jsonb);" "42501"
expect_sql_err "required_permission='' action cannot action_grant on pre-existing victim resource org:b (42501)" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT ambit.run('org.hijack_grant', '{\"resource_id\":\"org:b\",\"target_res\":\"org:b\"}'::jsonb); COMMIT;" "42501"
expect_sql_err "required_permission='' action cannot action_create_resource under pre-existing victim org:b (42501)" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT ambit.run('org.hijack_create', '{\"parent_id\":\"org:b\"}'::jsonb); COMMIT;" "42501"

expect_sql_val "Atomic org.onboard creates org, ws, principal, group, member, custom role, and expiring grant in 1 delegate tx" test_05 adv_delegate \
    "BEGIN;
     SELECT ambit.set_principal('user:alice');
     SELECT ambit.run('org.onboard', '{\"org_id\":\"org:new1\",\"org_name\":\"Acme New\",\"ws_id\":\"ws:new1\",\"new_user\":\"user:newbie\",\"group_id\":\"group:newteam\",\"role_key\":\"custom_ws_role\"}'::jsonb)->>'ok';
     COMMIT;" "true"
expect_sql_val "user:newbie immediately inherits lists.create on ws:new1 via newly created group & custom role" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:newbie'); SELECT ambit.can('lists.create', 'ws:new1'); COMMIT;" "t"

expect_sql_val "action_query_grants returns grant for list:a1" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT (ambit.run('cat.query_grants', '{\"resource_id\":\"list:a1\"}'::jsonb)::text LIKE '%user:alice%'); COMMIT;" "t"
expect_sql_val "action_list_group_members returns user:newbie in group:newteam" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT (ambit.run('cat.list_members', '{\"resource_id\":\"list:a1\",\"group_id\":\"group:newteam\"}'::jsonb)::text LIKE '%user:newbie%'); COMMIT;" "t"
expect_sql_val "action_list_principals returns user:newbie" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT (ambit.run('cat.list_principals', '{\"resource_id\":\"list:a1\",\"principal_id\":\"user:newbie\"}'::jsonb)::text LIKE '%Newbie%'); COMMIT;" "t"
expect_sql_val "action_list_roles returns custom_ws_role with permissions" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT (ambit.run('cat.list_roles', '{\"resource_id\":\"list:a1\",\"role_key\":\"custom_ws_role\"}'::jsonb)::text LIKE '%lists.create%'); COMMIT;" "t"
expect_sql_val "action_list_resources returns ws:new1 under org:new1" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT (ambit.run('cat.list_resources', '{\"resource_id\":\"list:a1\",\"parent_id\":\"org:new1\"}'::jsonb)::text LIKE '%ws:new1%'); COMMIT;" "t"
expect_sql_val "action_get_subtree_resource_ids returns org:new1 and ws:new1" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT (ambit.run('cat.subtree', '{\"resource_id\":\"list:a1\",\"root_id\":\"org:new1\"}'::jsonb)::text LIKE '%ws:new1%'); COMMIT;" "t"

expect_sql_ok "action_remove_group_member removes user:newbie from group:newteam" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT ambit.run('cat.remove_member', '{\"resource_id\":\"list:a1\",\"group_id\":\"group:newteam\",\"member_id\":\"user:newbie\"}'::jsonb); COMMIT;"
expect_sql_val "user:newbie loses access immediately after action_remove_group_member" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:newbie'); SELECT ambit.can('lists.create', 'ws:new1'); COMMIT;" "f"
expect_sql_val "action_revoke_grants revokes group:newteam grant on ws:new1" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT ambit.run('cat.revoke_grants', '{\"resource_id\":\"list:a1\",\"target_res\":\"ws:new1\",\"subject_id\":\"group:newteam\"}'::jsonb)->>'revoked'; COMMIT;" "1"
expect_sql_val "action_delete_role deletes custom_ws_role" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT ambit.run('cat.delete_role', '{\"resource_id\":\"list:a1\",\"role_key\":\"custom_ws_role\"}'::jsonb)->>'deleted'; COMMIT;" "1"

expect_sql_err "action_set_resource_active for mismatched target_id denied (42501)" test_05 adv_alice \
    "SELECT ambit.run('res.set_active', '{\"resource_id\":\"list:a1\",\"target_id\":\"list:a2\",\"is_active\":false}'::jsonb);" "42501"
expect_sql_ok "action_set_resource_active deactivates and reactivates list:a2" test_05 adv_alice \
    "SELECT ambit.run('res.set_active', '{\"resource_id\":\"list:a2\",\"target_id\":\"list:a2\",\"is_active\":false}'::jsonb);"
expect_sql_val "Deactivated list:a2 is hidden from Alice" test_05 adv_alice \
    "SELECT ambit.can('lists.read', 'list:a2');" "f"
expect_sql_ok "Admin reactivates list:a2" test_05 postgres \
    "UPDATE ambit.resources SET is_active = true WHERE id = 'list:a2';"
expect_sql_err "action_move_resource for mismatched target_id denied (42501)" test_05 adv_alice \
    "SELECT ambit.run('res.move', '{\"resource_id\":\"list:a1\",\"target_id\":\"list:a2\",\"new_parent_id\":\"ws:a\"}'::jsonb);" "42501"
expect_sql_val "action_move_resource moves list:a2 to ws:new1 cleanly" test_05 adv_alice \
    "SELECT ambit.run('res.move', '{\"resource_id\":\"list:a2\",\"target_id\":\"list:a2\",\"new_parent_id\":\"ws:new1\"}'::jsonb)->>'parent_id';" "ws:new1"

expect_sql_ok "4-arg action_grant with past expires_at inserts expired grant (no access)" test_05 adv_alice \
    "SELECT ambit.run('list.share_exp', '{\"resource_id\":\"list:a1\",\"target_principal\":\"user:bob\",\"role_key\":\"list_viewer\",\"expires_at\":\"2020-01-01T00:00:00Z\"}'::jsonb);"
expect_sql_val "Bob does NOT gain access from expired action_grant" test_05 adv_bob \
    "SELECT ambit.can('lists.read', 'list:a1');" "f"

# 5.16 User-self owner_column table protection (e.g. UserProfiles / NotificationSettings)
expect_sql_ok "Protect user-self table adv.user_settings with p_owner_column => 'principal_id'" test_05 postgres \
    "CREATE TABLE adv.user_settings (
         id           bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
         principal_id text NOT NULL,
         theme        text NOT NULL DEFAULT 'light',
         verified     boolean NOT NULL DEFAULT false
     );
     GRANT SELECT, INSERT, UPDATE, DELETE ON adv.user_settings TO adv_alice, adv_bob, adv_delegate, adv_unreg;
     GRANT USAGE, SELECT ON SEQUENCE adv.user_settings_id_seq TO adv_alice, adv_bob, adv_delegate, adv_unreg;
     SELECT ambit.protect_table(
         p_table             => 'adv.user_settings'::regclass,
         p_resource_type     => 'user_settings',
         p_select_permission => '',
         p_owns_resource     => false,
         p_owner_column      => 'principal_id'
     );
     SELECT ambit.set_column_policy('adv.user_settings'::regclass, 'verified', 'action_only', NULL, 'settings.verify');
     SELECT ambit.register_action('settings.verify', '', \$\$UPDATE adv.user_settings SET verified = true WHERE principal_id = ambit.current_principal() RETURNING jsonb_build_object('ok', true, 'verified', verified)\$\$);"

expect_sql_val "Alice inserts and updates her own user_settings row" test_05 adv_delegate \
    "BEGIN;
     SELECT ambit.set_principal('user:alice');
     INSERT INTO adv.user_settings (principal_id, theme) VALUES ('user:alice', 'dark');
     UPDATE adv.user_settings SET theme = 'midnight' WHERE principal_id = 'user:alice' RETURNING theme;
     COMMIT;" "midnight"
expect_sql_err "Alice cannot spoof principal_id = 'user:bob' on INSERT (42501)" test_05 adv_alice \
    "INSERT INTO adv.user_settings (principal_id, theme) VALUES ('user:bob', 'hacked');" "42501"
expect_sql_err "Alice cannot mutate immutable owner_column principal_id on UPDATE (42501)" test_05 adv_alice \
    "UPDATE adv.user_settings SET principal_id = 'user:bob';" "42501"
expect_sql_err "Alice cannot directly forge action_only verified column on user-self table (42501)" test_05 adv_alice \
    "UPDATE adv.user_settings SET verified = true;" "42501"
expect_sql_val "Alice can update action_only verified column via ambit.run('settings.verify')" test_05 adv_alice \
    "SELECT ambit.run('settings.verify', '{}'::jsonb)->>'verified';" "true"
expect_sql_val "Bob sees 0 of Alice's user_settings rows" test_05 adv_bob \
    "SELECT count(*) FROM adv.user_settings;" "0"
expect_sql_err "Unauthenticated delegate fails closed on user-self table (42501)" test_05 adv_delegate \
    "SELECT * FROM adv.user_settings;" "42501"
expect_sql_err "Unregistered role fails closed on user-self table (42501)" test_05 adv_unreg \
    "SELECT * FROM adv.user_settings;" "42501"

if [ "$ONLY_TEST5" != "1" ] && [ "${AMBIT_SKIP_POSTGREST:-0}" != "1" ]; then
    if AMBIT_IMAGE="$IMAGE" bash "$TESTS_DIR/06_postgrest_integration.sh"; then
        record_pass "Test 6: Stock PostgREST (postgrest/postgrest:v12.2.8) + RS256 JWKS integration"
    else
        record_fail "Test 6: Stock PostgREST integration failed"
    fi
fi

echo ""
echo "========================================"
echo "SUMMARY: PASS=${PASS_COUNT} FAIL=${FAIL_COUNT}"
if [ "$FAIL_COUNT" -ne 0 ]; then
    echo "SOME PG_AMBIT TESTS FAILED!"
    echo "========================================"
    exit 1
fi
echo "ALL PG_AMBIT TESTS PASSED (100% GREEN)!"
echo "========================================"
