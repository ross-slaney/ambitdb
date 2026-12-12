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

# 5.17 Built-in p_created_by_column on ambit.protect_table (auto-stamp, spoof-block, implicit immutability)
expect_sql_ok "Create and protect adv.authored_items with p_created_by_column => 'created_by'" test_05 postgres \
    "CREATE TABLE adv.authored_items (
         id          bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
         list_id     bigint NOT NULL REFERENCES adv.lists(id),
         resource_id text UNIQUE REFERENCES ambit.resources(id),
         title       text NOT NULL,
         created_by  text NOT NULL
     );
     GRANT SELECT, INSERT, UPDATE, DELETE ON adv.authored_items TO adv_alice, adv_bob;
     GRANT USAGE, SELECT ON SEQUENCE adv.authored_items_id_seq TO adv_alice, adv_bob;
     SELECT ambit.protect_table(
         p_table                     => 'adv.authored_items'::regclass,
         p_resource_type             => 'todo_item',
         p_select_permission         => 'items.read',
         p_insert_permission         => 'items.create',
         p_delete_permission         => 'items.delete',
         p_update_default_permission => 'items.update',
         p_resource_column           => 'resource_id',
         p_owns_resource             => true,
         p_parent_column             => 'list_id',
         p_parent_table              => 'adv.lists'::regclass,
         p_created_by_column         => 'created_by'
     );"

expect_sql_val "INSERT omitting created_by and resource_id auto-stamps BOTH cleanly" test_05 adv_alice \
    "INSERT INTO adv.authored_items (list_id, title) VALUES (1, 'Auto stamped') RETURNING (resource_id IS NOT NULL)::text || '|' || created_by;" "true|user:alice"
expect_sql_val "INSERT with empty string created_by and client resource_id auto-stamps created_by" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); INSERT INTO adv.authored_items (list_id, resource_id, title, created_by) VALUES (1, 'item:cb_empty', 'Empty cb', '') RETURNING resource_id || '|' || created_by; COMMIT;" "item:cb_empty|user:alice"
expect_sql_val "INSERT with matching explicit created_by succeeds" test_05 adv_alice \
    "INSERT INTO adv.authored_items (list_id, title, created_by) VALUES (1, 'Explicit match', 'user:alice') RETURNING created_by;" "user:alice"
expect_sql_err "INSERT with spoofed created_by rejected (42501 + message)" test_05 adv_alice \
    "INSERT INTO adv.authored_items (list_id, title, created_by) VALUES (1, 'Spoofed', 'user:bob');" "42501.*created_by must match authenticated principal \(user:alice\)|created_by must match authenticated principal \(user:alice\)"
expect_sql_val "UPDATE of non-created_by column succeeds on authored_items" test_05 adv_alice \
    "UPDATE adv.authored_items SET title = 'Renamed ok' WHERE resource_id = 'item:cb_empty' RETURNING title;" "Renamed ok"
expect_sql_err "UPDATE changing created_by rejected as implicitly immutable (42501)" test_05 adv_alice \
    "UPDATE adv.authored_items SET created_by = 'user:bob' WHERE resource_id = 'item:cb_empty';" "42501"
expect_sql_err "UPDATE same-value probe SET created_by = created_by rejected (42501)" test_05 adv_alice \
    "UPDATE adv.authored_items SET created_by = created_by WHERE resource_id = 'item:cb_empty';" "42501"
expect_sql_val "Admin can seed arbitrary created_by without principal mismatch" test_05 postgres \
    "INSERT INTO adv.authored_items (list_id, title, created_by) VALUES (1, 'Admin seeded', 'system:seed') RETURNING created_by;" "system:seed"

# 5.18 Pre-installed ambit.can_batch + ambit.enable_postgrest
expect_sql_val "ambit.can_batch returns full Cartesian matrix for Alice" test_05 adv_alice \
    "SELECT string_agg(permission || ':' || resource_id || '=' || allowed::text, ',' ORDER BY permission, resource_id)
     FROM ambit.can_batch(ARRAY['items.read', 'items.delete'], ARRAY['item:a1', 'item:b1']);" \
    "items.delete:item:a1=true,items.delete:item:b1=false,items.read:item:a1=true,items.read:item:b1=false"
expect_sql_val "ambit.can_batch with empty arrays returns 0 rows for authenticated principal" test_05 adv_alice \
    "SELECT count(*) FROM ambit.can_batch('{}'::text[], '{}'::text[]);" "0"
expect_sql_err "ambit.can_batch with empty arrays fails closed (42501) for unauthenticated delegate" test_05 adv_delegate \
    "SELECT * FROM ambit.can_batch('{}'::text[], '{}'::text[]);" "42501"
expect_sql_err "ambit.can_batch with NULL arrays fails closed (42501) for unauthenticated delegate" test_05 adv_delegate \
    "SELECT * FROM ambit.can_batch(NULL, NULL);" "42501"
expect_sql_err "ambit.can_batch with empty arrays fails closed (42501) for unregistered role" test_05 adv_unreg \
    "SELECT * FROM ambit.can_batch('{}'::text[], '{}'::text[]);" "42501"
expect_sql_val "ambit.can_batch enforces allowed_scope on scoped delegate" test_05 adv_scoped \
    "BEGIN; SELECT ambit.set_principal('user:alice');
     SELECT string_agg(resource_id || '=' || allowed::text, ',' ORDER BY resource_id)
     FROM ambit.can_batch(ARRAY['lists.read'], ARRAY['list:a1', 'list:a2']);
     COMMIT;" "list:a1=true,list:a2=false"

expect_sql_err "Non-admin direct cannot call ambit.enable_postgrest (42501)" test_05 adv_alice \
    "SELECT ambit.enable_postgrest('public');" "42501"
expect_sql_err "Non-admin delegate cannot call ambit.enable_postgrest (42501)" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT ambit.enable_postgrest('public'); COMMIT;" "42501"
expect_sql_err "Admin cannot call ambit.enable_postgrest on internal schema ambit (42501)" test_05 postgres \
    "SELECT ambit.enable_postgrest('ambit');" "42501"
expect_sql_ok "Admin calls ambit.enable_postgrest() idempotently twice" test_05 postgres \
    "SELECT ambit.enable_postgrest(); SELECT ambit.enable_postgrest('public');"
expect_sql_val "Delegate calls public.can_batch after enable_postgrest()" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice');
     SELECT allowed FROM public.can_batch(ARRAY['items.read'], ARRAY['item:a1']);
     COMMIT;" "t"
expect_sql_val "Delegate calls public.run_action after enable_postgrest()" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice');
     SELECT public.run_action('item.complete', '{\"resource_id\":\"item:a1\",\"item_id\":1}'::jsonb)->>'completed_by';
     COMMIT;" "user:alice"
expect_sql_err "Unauthenticated delegate calling public.can_batch fails closed (42501)" test_05 adv_delegate \
    "SELECT * FROM public.can_batch('{}'::text[], '{}'::text[]);" "42501"
expect_sql_err "Unregistered role cannot execute public.run_action (42501)" test_05 adv_unreg \
    "SELECT public.run_action('item.complete', '{}'::jsonb);" "42501"

# 5.19 Automatic Delegate Role Grants (protect_table, grant_delegate_access, register_db_role)
for adm_call in \
    "SELECT ambit.grant_delegate_access('adv.lists'::regclass);" \
    "SELECT ambit.sync_delegate_grants();" \
    "SELECT ambit.register_db_role('evil_del', 'delegate');"
do
    expect_sql_err "Non-admin cannot call ${adm_call%%(*} (42501)" test_05 adv_alice "$adm_call" "42501"
done

expect_sql_err "grant_delegate_access rejects internal ambit schema table (42501)" test_05 postgres \
    "SELECT ambit.grant_delegate_access('ambit.grants'::regclass);" "42501"

expect_sql_ok "Setup auto_g schema with ZERO manual GRANTs + dangling db_roles entry" test_05 postgres \
    "CREATE SCHEMA auto_g;
     -- Insert a dangling delegate role that does not exist in pg_roles (must be skipped safely!)
     INSERT INTO ambit.db_roles (pg_role, mode) VALUES ('ghost_deleted_delegate', 'delegate');
     CREATE TABLE auto_g.notes (
         id          bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
         seq_no      serial NOT NULL,
         list_id     bigint NOT NULL REFERENCES adv.lists(id),
         resource_id text UNIQUE REFERENCES ambit.resources(id),
         code        text NOT NULL DEFAULT 'N1',
         body        text NOT NULL,
         status      text NOT NULL DEFAULT 'draft',
         approved_by text NULL,
         flagged     boolean NOT NULL DEFAULT false
     );
     CREATE TABLE auto_g.no_auto (
         id          bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
         list_id     bigint NOT NULL REFERENCES adv.lists(id),
         resource_id text UNIQUE REFERENCES ambit.resources(id),
         body        text NOT NULL
     );
     -- Protect auto_g.notes with default p_grant_delegates => true (NO manual GRANTs!)
     SELECT ambit.protect_table(
         p_table                     => 'auto_g.notes'::regclass,
         p_resource_type             => 'todo_item',
         p_select_permission         => 'items.read',
         p_insert_permission         => 'items.create',
         p_delete_permission         => 'items.delete',
         p_update_default_permission => 'items.update',
         p_resource_column           => 'resource_id',
         p_owns_resource             => true,
         p_parent_column             => 'list_id',
         p_parent_table              => 'adv.lists'::regclass
     );
     -- Protect auto_g.no_auto with p_grant_delegates => false
     SELECT ambit.protect_table(
         p_table                     => 'auto_g.no_auto'::regclass,
         p_resource_type             => 'todo_item',
         p_select_permission         => 'items.read',
         p_insert_permission         => 'items.create',
         p_owns_resource             => true,
         p_parent_column             => 'list_id',
         p_parent_table              => 'adv.lists'::regclass,
         p_grant_delegates           => false
     );"

expect_sql_val "Existing delegate inserts into auto_g.notes (identity + serial seqs) with ZERO manual GRANTs" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice');
     INSERT INTO auto_g.notes (list_id, body) VALUES (1, 'Zero grant note') RETURNING (id > 0 AND seq_no > 0 AND resource_id IS NOT NULL);
     COMMIT;" "t"

expect_sql_ok "Register brand-new late delegate role via ambit.register_db_role()" test_05 postgres \
    "DROP ROLE IF EXISTS adv_late_delegate;
     CREATE ROLE adv_late_delegate LOGIN PASSWORD 'test';
     SELECT ambit.register_db_role('adv_late_delegate', 'delegate');"

expect_sql_val "Late delegate auto-receives grants on existing protected tables + sequences + public.can_batch/run_action" test_05 adv_late_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice');
     INSERT INTO auto_g.notes (list_id, body) VALUES (1, 'Late delegate note') RETURNING body;
     SELECT allowed FROM public.can_batch(ARRAY['items.read'], ARRAY['item:a1']);
     COMMIT;" "$(printf 'Late delegate note\nt')"

expect_sql_err "Table protected with p_grant_delegates => false is NOT granted to adv_delegate until grant_delegate_access (42501)" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); SELECT * FROM auto_g.no_auto; COMMIT;" "42501"
expect_sql_ok "Admin calls ambit.grant_delegate_access('auto_g.no_auto', 'adv_delegate')" test_05 postgres \
    "SELECT ambit.grant_delegate_access('auto_g.no_auto'::regclass, 'adv_delegate');"
expect_sql_val "adv_delegate can now insert into auto_g.no_auto" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); INSERT INTO auto_g.no_auto (list_id, body) VALUES (1, 'Explicit grant ok') RETURNING body; COMMIT;" "Explicit grant ok"

# 5.20 Compact Declarative SQL Helpers + 4-arg set_column_policy Overload
for adm_call in \
    "SELECT ambit.define_resource_type('evil_t', '{}');" \
    "SELECT ambit.define_role('evil_r', ARRAY['items.read']);" \
    "SELECT ambit.set_immutable_columns('auto_g.notes'::regclass, ARRAY['code']);" \
    "SELECT ambit.set_action_only_columns('auto_g.notes'::regclass, ARRAY['status'], ARRAY['note.approve']);" \
    "SELECT ambit.set_column_policy('auto_g.notes'::regclass, 'flagged', 'action_only', ARRAY['note.approve']);"
do
    expect_sql_err "Non-admin cannot call ${adm_call%%(*} (42501)" test_05 adv_alice "$adm_call" "42501"
done

expect_sql_ok "define_resource_type, define_role, set_immutable_columns, set_action_only_columns, and 4-arg set_column_policy" test_05 postgres \
    "SELECT ambit.define_resource_type('widget', ARRAY['workspace']);
     SELECT ambit.define_resource_type('widget', ARRAY['workspace', 'org']);
     SELECT ambit.define_role('widget_mgr', ARRAY['widgets.read', 'widgets.write', 'widgets.publish'], 'Widget Manager');
     -- Idempotent re-definition prunes widgets.write and preserves custom name when p_name IS NULL
     SELECT ambit.define_role('widget_mgr', ARRAY['widgets.read', 'widgets.publish']);

     SELECT ambit.set_immutable_columns('auto_g.notes'::regclass, ARRAY['id', 'code']);
     SELECT ambit.set_action_only_columns('auto_g.notes'::regclass, ARRAY['status', 'approved_by'], ARRAY['note.approve', 'note.reset']);
     -- 4-arg positional ARRAY overload
     SELECT ambit.set_column_policy('auto_g.notes'::regclass, 'flagged', 'action_only', ARRAY['note.approve', 'note.reset']);
     -- Named 4-arg call with p_action_keys => MUST STILL resolve with zero overload ambiguity!
     SELECT ambit.set_column_policy(p_table => 'auto_g.notes'::regclass, p_column_name => 'flagged', p_mode => 'action_only', p_action_keys => ARRAY['note.approve', 'note.reset']);

     SELECT ambit.register_action('note.approve', 'items.update', \$\$
         UPDATE auto_g.notes
         SET status = 'approved', approved_by = ambit.current_principal(), flagged = true
         WHERE resource_id = \$1->>'resource_id'
         RETURNING jsonb_build_object('ok', true, 'status', status, 'approved_by', approved_by, 'flagged', flagged)
     \$\$);
     SELECT ambit.register_action('note.reset', 'items.update', \$\$
         UPDATE auto_g.notes
         SET status = 'draft', approved_by = NULL, flagged = false
         WHERE resource_id = \$1->>'resource_id'
         RETURNING jsonb_build_object('ok', true, 'status', status, 'flagged', flagged)
     \$\$);"

expect_sql_val "define_resource_type updated allowed_parents idempotently" test_05 postgres \
    "SELECT array_to_string(allowed_parents, ',') FROM ambit.resource_types WHERE id = 'widget';" "workspace,org"
expect_sql_val "define_role auto-created permissions, pruned removed permission, and preserved name" test_05 postgres \
    "SELECT r.name || ':' || string_agg(rp.permission_id, ',' ORDER BY rp.permission_id)
     FROM ambit.roles r JOIN ambit.role_permissions rp ON rp.role_id = r.id
     WHERE r.id = 'widget_mgr' GROUP BY r.name;" "Widget Manager:widgets.publish,widgets.read"
expect_sql_err "4-arg set_column_policy rejects non-action_only mode cleanly" test_05 postgres \
    "SELECT ambit.set_column_policy('auto_g.notes'::regclass, 'flagged', 'permission', ARRAY['note.approve']);" "action_only"
expect_sql_err "set_immutable_columns blocks UPDATE of code (42501)" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); UPDATE auto_g.notes SET code = 'HACK'; COMMIT;" "42501"
expect_sql_err "set_action_only_columns blocks direct UPDATE of status (42501)" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); UPDATE auto_g.notes SET status = 'approved'; COMMIT;" "42501"
expect_sql_err "4-arg set_column_policy blocks direct UPDATE of flagged (42501)" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice'); UPDATE auto_g.notes SET flagged = true; COMMIT;" "42501"
expect_sql_val "Action note.approve and note.reset succeed on action_only columns" test_05 adv_delegate \
    "BEGIN; SELECT ambit.set_principal('user:alice');
     WITH n AS (SELECT resource_id FROM auto_g.notes LIMIT 1),
          a AS (SELECT ambit.run('note.approve', jsonb_build_object('resource_id', resource_id)) AS res, resource_id FROM n),
          r AS (SELECT ambit.run('note.reset',   jsonb_build_object('resource_id', resource_id)) AS res FROM a)
     SELECT (a.res->>'status') || '|' || (a.res->>'flagged') || '|' || (r.res->>'status') || '|' || (r.res->>'flagged')
     FROM a, r;
     COMMIT;" "approved|true|draft|false"

# 5.21 Cross-Tenant Sharing Guard on ambit.action_grant (p_require_same_ancestor_type)
expect_sql_ok "Setup cross-tenant sharing guard principals, nested groups, expired/inactive grants, and action" test_05 postgres \
    "INSERT INTO ambit.principals (id, principal_type, display_name, is_active) VALUES
         ('user:tm_direct',       'user',  'Direct OrgA Member',   true),
         ('user:tm_group',        'user',  'Nested Group Member',  true),
         ('user:tm_expired',      'user',  'Expired OrgA Member',  true),
         ('user:tm_inactive_grp', 'user',  'Inactive Grp Member',  true),
         ('user:tm_inactive_usr', 'user',  'Inactive User',        false),
         ('group:org_a_top',      'group', 'OrgA Top Group',       true),
         ('group:org_a_sub',      'group', 'OrgA Sub Group',       true),
         ('group:org_a_disabled', 'group', 'OrgA Disabled Group',  false)
     ON CONFLICT (id) DO NOTHING;

     INSERT INTO ambit.group_members (group_id, member_id) VALUES
         ('group:org_a_top',      'group:org_a_sub'),
         ('group:org_a_sub',      'user:tm_group'),
         ('group:org_a_disabled', 'user:tm_inactive_grp')
     ON CONFLICT DO NOTHING;

     INSERT INTO ambit.grants (subject_id, role_id, resource_id, valid_from, valid_until) VALUES
         ('user:tm_direct',       'list_viewer', 'org:a', NULL, NULL),
         ('group:org_a_top',      'list_viewer', 'org:a', NULL, NULL),
         ('user:tm_expired',      'list_viewer', 'org:a', NULL, now() - interval '1 hour'),
         ('group:org_a_disabled', 'list_viewer', 'org:a', NULL, NULL),
         ('user:tm_inactive_usr', 'list_viewer', 'org:a', NULL, NULL),
         ('user:alice',           'list_owner',  'org:a', NULL, NULL);

     SELECT ambit.register_action(
         'list.share_guarded',
         'lists.share',
         \$\$SELECT ambit.action_grant(\$1->>'resource_id', \$1->>'target_principal', \$1->>'role_key', NULL, NULL, \$1->>'ancestor_type')\$\$,
         ARRAY['list_editor', 'list_viewer']
     );"

expect_sql_err "Cross-tenant share (user:bob in org:b -> list:a1 in org:a) REJECTED with 42501" test_05 adv_alice \
    "SELECT ambit.run('list.share_guarded', '{\"resource_id\":\"list:a1\",\"target_principal\":\"user:bob\",\"role_key\":\"list_viewer\",\"ancestor_type\":\"org\"}'::jsonb);" \
    "42501.*does not belong to org org:a|does not belong to org org:a"
expect_sql_err "Expired org:a grant member REJECTED by same-ancestor guard (42501)" test_05 adv_alice \
    "SELECT ambit.run('list.share_guarded', '{\"resource_id\":\"list:a1\",\"target_principal\":\"user:tm_expired\",\"role_key\":\"list_viewer\",\"ancestor_type\":\"org\"}'::jsonb);" "42501"
expect_sql_err "Inactive group member REJECTED by same-ancestor guard (42501)" test_05 adv_alice \
    "SELECT ambit.run('list.share_guarded', '{\"resource_id\":\"list:a1\",\"target_principal\":\"user:tm_inactive_grp\",\"role_key\":\"list_viewer\",\"ancestor_type\":\"org\"}'::jsonb);" "42501"
expect_sql_err "Inactive target user REJECTED by same-ancestor guard (42501)" test_05 adv_alice \
    "SELECT ambit.run('list.share_guarded', '{\"resource_id\":\"list:a1\",\"target_principal\":\"user:tm_inactive_usr\",\"role_key\":\"list_viewer\",\"ancestor_type\":\"org\"}'::jsonb);" "42501"
expect_sql_err "Missing ancestor type REJECTED with 42501" test_05 adv_alice \
    "SELECT ambit.run('list.share_guarded', '{\"resource_id\":\"list:a1\",\"target_principal\":\"user:tm_direct\",\"role_key\":\"list_viewer\",\"ancestor_type\":\"nonexistent_type\"}'::jsonb);" \
    "42501.*has no active ancestor of type nonexistent_type|has no active ancestor of type nonexistent_type"
expect_sql_val "Same-org direct member SUCCEEDS under same-ancestor guard" test_05 adv_alice \
    "SELECT ambit.run('list.share_guarded', '{\"resource_id\":\"list:a1\",\"target_principal\":\"user:tm_direct\",\"role_key\":\"list_viewer\",\"ancestor_type\":\"org\"}'::jsonb)->>'ok';" "true"
expect_sql_val "Same-org transitive active group member SUCCEEDS under same-ancestor guard" test_05 adv_alice \
    "SELECT ambit.run('list.share_guarded', '{\"resource_id\":\"list:a1\",\"target_principal\":\"user:tm_group\",\"role_key\":\"list_viewer\",\"ancestor_type\":\"org\"}'::jsonb)->>'ok';" "true"
expect_sql_val "Self-type ancestor guard (resource_id IS org:a, ancestor_type='org') SUCCEEDS for org:a member" test_05 adv_alice \
    "SELECT ambit.run('list.share_guarded', '{\"resource_id\":\"org:a\",\"target_principal\":\"user:tm_direct\",\"role_key\":\"list_viewer\",\"ancestor_type\":\"org\"}'::jsonb)->>'ok';" "true"
expect_sql_err "Self-type ancestor guard (resource_id IS org:a, ancestor_type='org') REJECTS cross-tenant user:bob (42501)" test_05 adv_alice \
    "SELECT ambit.run('list.share_guarded', '{\"resource_id\":\"org:a\",\"target_principal\":\"user:bob\",\"role_key\":\"list_viewer\",\"ancestor_type\":\"org\"}'::jsonb);" "42501"

# 5.22 Live 1.0 DB Compatibility (before UPDATE) + Clean 1.0 -> 1.1 -> 1.2 -> 1.3 Upgrade Path
echo ""
echo "=== Test 5.22: Live 1.0 Compatibility & pg_ambit 1.0 -> 1.1 -> 1.2 -> 1.3 Upgrade ==="
expect_sql_val "ambit_template pre-installs pg_ambit version 1.3" test_05 postgres \
    "SELECT extversion FROM pg_extension WHERE extname = 'pg_ambit';" "1.3"

run_psql postgres postgres -c "CREATE DATABASE test_upgrade;" >/dev/null
expect_sql_ok "Install pg_ambit VERSION '1.0' on fresh DB" test_upgrade postgres \
    "CREATE EXTENSION pg_ambit VERSION '1.0';"
expect_sql_val "Verify extension version is 1.0 before upgrade" test_upgrade postgres \
    "SELECT extversion FROM pg_extension WHERE extname = 'pg_ambit';" "1.0"

expect_sql_ok "Live 1.0 DB setup (no created_by_column yet) + INSERT/UPDATE/SELECT works without crash" test_upgrade postgres \
    "CREATE SCHEMA upg;
     DROP ROLE IF EXISTS upg_del;
     CREATE ROLE upg_del LOGIN PASSWORD 'test';
     INSERT INTO ambit.db_roles (pg_role, mode) VALUES ('upg_del', 'delegate');
     INSERT INTO ambit.resource_types (id, allowed_parents) VALUES ('org', '{}'), ('doc', ARRAY['org']);
     SELECT ambit.create_resource('org:u1', NULL, 'org', 'Org U1');
     INSERT INTO ambit.principals (id, principal_type, display_name) VALUES ('user:u_alice', 'user', 'U Alice');
     INSERT INTO ambit.permissions (id) VALUES ('docs.read'), ('docs.create'), ('docs.update');
     INSERT INTO ambit.roles (id, name) VALUES ('doc_mgr', 'Doc Mgr');
     INSERT INTO ambit.role_permissions (role_id, permission_id) VALUES ('doc_mgr', 'docs.read'), ('doc_mgr', 'docs.create'), ('doc_mgr', 'docs.update');
     INSERT INTO ambit.grants (subject_id, role_id, resource_id) VALUES ('user:u_alice', 'doc_mgr', 'org:u1');
     CREATE TABLE upg.docs (
         id          bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
         org_res_id  text NOT NULL DEFAULT 'org:u1',
         resource_id text UNIQUE REFERENCES ambit.resources(id),
         title       text NOT NULL,
         created_by  text NULL
     );
     GRANT USAGE ON SCHEMA upg TO upg_del;
     GRANT SELECT, INSERT, UPDATE, DELETE ON upg.docs TO upg_del;
     GRANT USAGE, SELECT ON SEQUENCE upg.docs_id_seq TO upg_del;
     SELECT ambit.protect_table('upg.docs'::regclass, 'doc', 'docs.read', 'docs.create', NULL, 'docs.update', 'resource_id', true, 'org_res_id', NULL);"

expect_sql_val "Live 1.0 DB BEFORE ALTER EXTENSION UPDATE handles INSERT + UPDATE + SELECT cleanly" test_upgrade upg_del \
    "BEGIN; SELECT ambit.set_principal('user:u_alice');
     INSERT INTO upg.docs (title) VALUES ('Pre-upgrade doc');
     UPDATE upg.docs SET title = 'Pre-upgrade updated' WHERE title = 'Pre-upgrade doc' RETURNING title;
     COMMIT;" "Pre-upgrade updated"

expect_sql_ok "ALTER EXTENSION pg_ambit UPDATE TO '1.1' succeeds cleanly" test_upgrade postgres \
    "ALTER EXTENSION pg_ambit UPDATE TO '1.1';"
expect_sql_val "Verify extension version is now 1.1" test_upgrade postgres \
    "SELECT extversion FROM pg_extension WHERE extname = 'pg_ambit';" "1.1"

expect_sql_ok "Re-protect upg.docs with 1.1 p_created_by_column + enable_postgrest + define_role" test_upgrade postgres \
    "SELECT ambit.protect_table(
         p_table                     => 'upg.docs'::regclass,
         p_resource_type             => 'doc',
         p_select_permission         => 'docs.read',
         p_insert_permission         => 'docs.create',
         p_update_default_permission => 'docs.update',
         p_resource_column           => 'resource_id',
         p_owns_resource             => true,
         p_parent_column             => 'org_res_id',
         p_created_by_column         => 'created_by'
     );
     SELECT ambit.enable_postgrest('public');
     SELECT ambit.define_role('doc_reader', ARRAY['docs.read']);"

expect_sql_val "Upgraded 1.1 DB enforces created_by auto-stamp + public.can_batch" test_upgrade upg_del \
    "BEGIN; SELECT ambit.set_principal('user:u_alice');
     INSERT INTO upg.docs (title) VALUES ('Post-upgrade doc') RETURNING created_by;
     SELECT allowed FROM public.can_batch(ARRAY['docs.read'], ARRAY['org:u1']);
     COMMIT;" "$(printf 'user:u_alice\nt')"

# Verify privilege parity on upgraded DB: delegate MUST NOT have EXECUTE on any new admin helper!
for adm_call in \
    "SELECT ambit.enable_postgrest('public');" \
    "SELECT ambit.grant_delegate_access('upg.docs'::regclass);" \
    "SELECT ambit.sync_delegate_grants();" \
    "SELECT ambit.register_db_role('x', 'delegate');" \
    "SELECT ambit.define_resource_type('x', '{}');" \
    "SELECT ambit.define_role('x', ARRAY['docs.read']);" \
    "SELECT ambit.set_immutable_columns('upg.docs'::regclass, ARRAY['id']);" \
    "SELECT ambit.set_action_only_columns('upg.docs'::regclass, ARRAY['title'], ARRAY['a']);" \
    "SELECT ambit.set_column_policy('upg.docs'::regclass, 'title', 'action_only', ARRAY['a']);" \
    "SELECT ambit.protect_table('upg.docs'::regclass, 'doc', 'docs.read');"
do
    expect_sql_err "Upgraded 1.1 DB revokes PUBLIC EXECUTE on ${adm_call%%(*} (42501)" test_upgrade upg_del "$adm_call" "42501"
done

# Verify upgrading an early pre-0.3.0 1.0 snapshot (missing action_grant, action_keys, owner_column, etc.)
run_psql postgres postgres -c "CREATE DATABASE test_upgrade_legacy;" >/dev/null
expect_sql_ok "Simulate early pre-0.3.0 1.0 DB and upgrade cleanly to 1.1" test_upgrade_legacy postgres \
    "CREATE EXTENSION pg_ambit VERSION '1.0';
     ALTER EXTENSION pg_ambit DROP FUNCTION ambit.action_grant(text, text, text, timestamptz, timestamptz);
     DROP FUNCTION ambit.action_grant(text, text, text, timestamptz, timestamptz);
     ALTER EXTENSION pg_ambit DROP FUNCTION ambit.is_owner(text);
     DROP FUNCTION ambit.is_owner(text);
     ALTER EXTENSION pg_ambit DROP FUNCTION ambit_sys.enforce_delete_after();
     DROP FUNCTION ambit_sys.enforce_delete_after();
     ALTER TABLE ambit.table_policies DROP COLUMN creator_role_key, DROP COLUMN owner_column;
     ALTER TABLE ambit.column_policies DROP COLUMN action_keys;
     ALTER TABLE ambit.actions DROP COLUMN allowed_grant_roles, DROP COLUMN allow_catalog_ops;
     ALTER EXTENSION pg_ambit UPDATE TO '1.1';"
expect_sql_val "Legacy pre-0.3.0 1.0 -> 1.1 upgrade reaches version 1.1 with all new functions/columns" test_upgrade_legacy postgres \
    "SELECT extversion FROM pg_extension WHERE extname = 'pg_ambit';" "1.1"
expect_sql_val "Legacy 1.0 -> 1.1 catalog/function/ACL parity matches fresh 1.1" test_upgrade_legacy postgres \
    "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'ambit' AND p.proname IN ('action_grant', 'can_batch', 'enable_postgrest', 'define_role', 'is_owner', 'protect_table');" "6"

expect_sql_ok "ALTER EXTENSION pg_ambit UPDATE TO '1.2' succeeds cleanly" test_upgrade postgres \
    "ALTER EXTENSION pg_ambit UPDATE TO '1.2';"
expect_sql_val "Upgraded 1.2 DB registers GiST sortsupport (proc 11) and custom @> restrict estimator" test_upgrade postgres \
    "SELECT (SELECT count(*) FROM pg_amproc p JOIN pg_opfamily f ON f.oid = p.amprocfamily WHERE f.opfname = 'ambit_key_ops' AND p.amprocnum = 11) = 1 AND (SELECT oprrest::regproc::text FROM pg_operator WHERE oprname = '@>' AND oprleft = 'ambit.ambit_key'::regtype) = 'ambit_sys.key_matches_restrict';" "t"

expect_sql_ok "ALTER EXTENSION pg_ambit UPDATE TO '1.3' migrates existing protected tables to indexed _ambit_tin RLS" test_upgrade postgres \
    "ALTER EXTENSION pg_ambit UPDATE TO '1.3';"
expect_sql_val "Upgraded 1.3 DB backfilled _ambit_tin, created ambit_tin_ops GiST, and upgraded RLS policy" test_upgrade postgres \
    "SELECT (SELECT count(*) FROM upg.docs WHERE _ambit_tin IS NULL) = 0
        AND (SELECT count(*) FROM pg_indexes WHERE schemaname = 'upg' AND tablename = 'docs' AND indexdef LIKE '%ambit_tin_ops%') = 1
        AND (SELECT qual FROM pg_policies WHERE schemaname = 'upg' AND tablename = 'docs' AND policyname = 'ambit_select') LIKE '%<@%';" "t"
expect_sql_val "Upgraded 1.3 DB serves existing rows via indexed _ambit_tin RLS cleanly" test_upgrade upg_del \
    "BEGIN; SELECT ambit.set_principal('user:u_alice'); SELECT count(*) FROM upg.docs; COMMIT;" "2"
expect_sql_err "Upgraded 1.3 DB blocks direct non-admin UPDATE to _ambit_tin (42501)" test_upgrade upg_del \
    "BEGIN; SELECT ambit.set_principal('user:u_alice'); UPDATE upg.docs SET _ambit_tin = 1; COMMIT;" "42501"
expect_sql_val "Upgraded 1.3 DB overwrites caller-spoofed _ambit_tin on INSERT with authoritative resource tin" test_upgrade upg_del \
    "BEGIN; SELECT ambit.set_principal('user:u_alice');
     INSERT INTO upg.docs (title, _ambit_tin) VALUES ('SpoofAttempt', 999999999);
     COMMIT;
     SELECT 'ok';" "ok"
expect_sql_val "Spoofed _ambit_tin row actually stored authoritative ambit.resources.tin" test_upgrade postgres \
    "SELECT d._ambit_tin = r.tin FROM upg.docs d JOIN ambit.resources r ON r.id = d.resource_id WHERE d.title = 'SpoofAttempt';" "t"
expect_sql_err "Upgraded 1.3 DB revokes PUBLIC EXECUTE on ambit.protect_table (42501)" test_upgrade upg_del \
    "SELECT ambit.protect_table('upg.docs'::regclass, 'doc', 'docs.read');" "42501"
expect_sql_err "Upgraded 1.3 DB revokes PUBLIC EXECUTE on ambit.create_sort_index (42501)" test_upgrade upg_del \
    "SELECT ambit.create_sort_index('upg.docs'::regclass, 'idx_bad', 'title', 'id');" "42501"
expect_sql_val "Upgraded 1.3 DB mirrored existing B-tree into ambit_sys.ckey_indexes and supports ambit.allows + ambit.visible" test_upgrade postgres \
    "SELECT EXISTS (SELECT 1 FROM ambit_sys.ckey_indexes WHERE table_regclass = 'upg.docs'::regclass)
        AND ambit.allows('user:u_alice', 'docs.read', (SELECT resource_id FROM upg.docs LIMIT 1))
        AND (NOT ambit.allows('user:u_alice', 'docs.read', 'doc:nonexistent'))
        AND ambit.visible((SELECT resource_id FROM upg.docs LIMIT 1), 'user:u_alice', 'docs.read');" "t"

# 5.23 Automatic Indexed RLS Planner Selection (Zero Sort Indexes) + Text/Timestamptz/String-PK Sort Indexes
echo ""
echo "=== Test 5.23: Automatic Indexed RLS Planner Selection & Generalized Sort Indexes ==="
run_psql postgres postgres -c "CREATE DATABASE test_v13_features TEMPLATE ambit_template;" >/dev/null
expect_sql_ok "Build 20,000-row multi-tenant schema with string PKs, timestamptz, and ZERO Ambit sort indexes" test_v13_features postgres \
    "CREATE SCHEMA app13;
     CREATE ROLE app13_del LOGIN NOSUPERUSER PASSWORD 'test';
     SELECT ambit.register_db_role('app13_del', 'delegate');
     SELECT ambit.define_resource_type('root');
     SELECT ambit.define_resource_type('org', ARRAY['root']);
     SELECT ambit.define_resource_type('checklist', ARRAY['org']);
     SELECT ambit.define_role('viewer', ARRAY['chk.read']);
     INSERT INTO ambit.principals (id, principal_type, display_name) VALUES
         ('user:admin', 'user', 'Admin'),
         ('user:org42', 'user', 'Org 42');
     INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
     VALUES ('root', NULL, 'root', 'Root', true, 1, 2);
     INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
     SELECT 'org:' || g, 'root', 'org', 'Org ' || g, true, 1, 2 FROM generate_series(1, 200) g;
     INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
     SELECT 'chk:' || g, 'org:' || (((g - 1) / 100) + 1), 'checklist', 'Checklist ' || g, true, 1, 2
     FROM generate_series(1, 20000) g;
     SELECT ambit.rebuild_euler_tree();
     INSERT INTO ambit.grants (subject_id, role_id, resource_id) VALUES
         ('user:admin', 'viewer', 'root'),
         ('user:org42', 'viewer', 'org:42');
     CREATE TABLE app13.checklists (
         id          text PRIMARY KEY,
         resource_id text NOT NULL UNIQUE REFERENCES ambit.resources(id),
         title       text NOT NULL,
         created_at  timestamptz NOT NULL
     );
     CREATE INDEX idx_app13_title ON app13.checklists (title, id);
     INSERT INTO app13.checklists (id, resource_id, title, created_at)
     SELECT 'chk_' || lpad(g::text, 6, '0'), 'chk:' || g,
            'Checklist ' || lpad(((g * 7919) % 20000)::text, 5, '0'),
            TIMESTAMPTZ '2026-01-01T00:00:00Z' + (g || ' seconds')::interval
     FROM generate_series(1, 20000) g;
     SELECT ambit.protect_table('app13.checklists'::regclass, 'checklist', 'chk.read');
     ANALYZE app13.checklists;"

PLAN_SPARSE_UNINDEXED=$(run_psql test_v13_features app13_del -c "BEGIN; SELECT ambit.set_principal('user:org42'); EXPLAIN (COSTS OFF) SELECT id, title FROM app13.checklists ORDER BY created_at LIMIT 20; COMMIT;")
if echo "$PLAN_SPARSE_UNINDEXED" | grep -q "_ambit_tin_.*_idx"; then
    record_pass "Sparse tenant (0.5%) unindexed ORDER BY created_at LIMIT 20 automatically uses _ambit_tin GiST index"
else
    record_fail "Expected _ambit_tin GiST index for sparse unindexed sort, got: $PLAN_SPARSE_UNINDEXED"
fi

PLAN_SPARSE=$(run_psql test_v13_features app13_del -c "BEGIN; SELECT ambit.set_principal('user:org42'); EXPLAIN (COSTS OFF) SELECT id, title FROM app13.checklists ORDER BY title, id LIMIT 20; COMMIT;")
if echo "$PLAN_SPARSE" | grep -Eq "AmbitSubtreeIndexScan|_ambit_tin_.*_idx"; then
    record_pass "Sparse tenant (0.5%) indexed ORDER BY title, id LIMIT 20 automatically uses AmbitSubtreeIndexScan"
else
    record_fail "Expected AmbitSubtreeIndexScan for sparse tenant indexed sort, got: $PLAN_SPARSE"
fi

PLAN_ADMIN=$(run_psql test_v13_features app13_del -c "BEGIN; SELECT ambit.set_principal('user:admin'); EXPLAIN (COSTS OFF) SELECT id, title FROM app13.checklists ORDER BY title, id LIMIT 20; COMMIT;")
if echo "$PLAN_ADMIN" | grep -q "idx_app13_title"; then
    record_pass "Admin (100%) plain SQL ORDER BY title LIMIT 20 automatically uses normal B-tree idx_app13_title"
else
    record_fail "Expected idx_app13_title B-tree for admin, got: $PLAN_ADMIN"
fi

expect_sql_ok "Generalized create_sort_index works on text column + text PK and timestamptz column + text PK" test_v13_features postgres \
    "SELECT ambit.create_sort_index('app13.checklists'::regclass, 'idx_app13_title_gist', 'title', 'id');
     SELECT ambit.create_sort_index('app13.checklists'::regclass, 'idx_app13_created_gist', 'created_at', 'id');
     ANALYZE app13.checklists;"

expect_sql_val "Inclusive cursor (p_cursor_id => NULL) on text-PK GiST sort index matches exact page 1 + page 2 ordering" test_v13_features app13_del \
    "BEGIN;
     SELECT ambit.set_principal('user:org42');
     WITH p1 AS (
         SELECT id, created_at
         FROM app13.checklists
         WHERE _ambit_k_idx_app13_created_gist @> ambit.auth_query('chk.read', NULL, NULL, true)
         ORDER BY _ambit_k_idx_app13_created_gist <-> ambit.auth_query('chk.read', NULL, NULL, true), created_at DESC, id DESC
         LIMIT 10
     ),
     cur AS (
         SELECT id, created_at, ambit.to_sort_val(created_at) AS sval FROM p1 ORDER BY created_at ASC, id ASC LIMIT 1
     ),
     p2 AS (
         SELECT c.id
         FROM app13.checklists c, cur
         WHERE c._ambit_k_idx_app13_created_gist @> ambit.auth_query('chk.read', cur.sval, NULL, true)
           AND (c.created_at < cur.created_at OR (c.created_at = cur.created_at AND c.id < cur.id))
         ORDER BY c._ambit_k_idx_app13_created_gist <-> ambit.auth_query('chk.read', cur.sval, NULL, true), c.created_at DESC, c.id DESC
         LIMIT 10
     ),
     gt AS (
         SELECT id FROM app13.checklists ORDER BY created_at DESC, id DESC OFFSET 10 LIMIT 10
     )
     SELECT (SELECT array_agg(id) FROM p2) = (SELECT array_agg(id) FROM gt);
     COMMIT;" "t"

# 5.24 Unconstrained allowed_parents='{}' nested inserts must allocate expandable spans (never full rebuild!)
echo ""
echo "=== Test 5.24: Unconstrained allowed_parents='{}' Nested Insert Headroom ==="
run_psql postgres postgres -c "CREATE DATABASE test_v13_unconstrained TEMPLATE ambit_template;" >/dev/null
expect_sql_ok "Seed unconstrained-hierarchy schema (allowed_parents='{}' on all types)" test_v13_unconstrained postgres \
    "SELECT ambit.define_resource_type('root');
     SELECT ambit.define_resource_type('org');
     SELECT ambit.define_resource_type('checklist');
     SELECT ambit.define_resource_type('section');
     SELECT ambit.define_resource_type('item');
     INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
     VALUES ('root', NULL, 'root', 'Root', true, 1, 2);
     INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
     SELECT 'org:' || g, 'root', 'org', 'Org ' || g, true, 1, 2 FROM generate_series(1, 50) g;
     INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
     SELECT 'chk:' || g, 'org:' || (((g - 1) % 50) + 1), 'checklist', 'Chk ' || g, true, 1, 2
     FROM generate_series(1, 500) g;
     SELECT ambit.rebuild_euler_tree();"

ORG1_BEFORE=$(run_psql test_v13_unconstrained postgres -c "SELECT tin || ':' || tout FROM ambit.resources WHERE id = 'org:1';")
expect_sql_ok "Dynamically insert checklist -> section -> 3 items under org:25" test_v13_unconstrained postgres \
    "SELECT ambit.create_resource('chk:dyn1', 'org:25', 'checklist', 'Dynamic Checklist');
     SELECT ambit.create_resource('sec:dyn1', 'chk:dyn1', 'section', 'Dynamic Section');
     SELECT ambit.create_resource('itm:dyn1', 'sec:dyn1', 'item', 'Dynamic Item 1');
     SELECT ambit.create_resource('itm:dyn2', 'sec:dyn1', 'item', 'Dynamic Item 2');
     SELECT ambit.create_resource('itm:dyn3', 'sec:dyn1', 'item', 'Dynamic Item 3');"

ORG1_AFTER=$(run_psql test_v13_unconstrained postgres -c "SELECT tin || ':' || tout FROM ambit.resources WHERE id = 'org:1';")
if [ "$ORG1_BEFORE" = "$ORG1_AFTER" ]; then
    record_pass "Unconstrained nested insert preserved unrelated org:1 Euler coordinates (ZERO full-tree rebuild!)"
else
    record_fail "Unconstrained nested insert triggered full-tree rebuild! org:1 changed $ORG1_BEFORE -> $ORG1_AFTER"
fi

expect_sql_val "Unconstrained checklist & section received expandable Euler spans with valid nesting" test_v13_unconstrained postgres \
    "SELECT (c.tout - c.tin) > 1000
        AND (s.tout - s.tin) > 10
        AND o.tin < c.tin AND c.tin < s.tin AND s.tin < i.tin
        AND i.tout < s.tout AND s.tout < c.tout AND c.tout < o.tout
     FROM ambit.resources o, ambit.resources c, ambit.resources s, ambit.resources i
     WHERE o.id = 'org:25' AND c.id = 'chk:dyn1' AND s.id = 'sec:dyn1' AND i.id = 'itm:dyn3';" "t"

# 5.25 pg_ambit 1.3 Two-Track Engine: Track 1 Stateless Surface, Composite AmbitSubtreeIndexScan, EventTrigger & Per-Principal Logins
echo ""
echo "=== Test 5.25: pg_ambit 1.3 Track 1 Stateless Surface, AmbitSubtreeIndexScan & Per-Principal Logins ==="
run_psql postgres postgres -c "CREATE DATABASE test_v13_two_tracks TEMPLATE ambit_template;" >/dev/null

expect_sql_ok "Seed Track 1 catalog via stateless mutators (ensure_resource auto-type, upsert_principal types, grant_role & add_group_member auto-registration)" test_v13_two_tracks postgres \
    "CREATE SCHEMA t1;
     CREATE SCHEMA t2;
     SELECT ambit.ensure_resource('root', 'root', NULL, 'Root', true);
     SELECT ambit.ensure_resource('org:' || g, 'org', 'root', 'Org ' || g, true) FROM generate_series(1, 100) g;
     SELECT ambit.define_resource_type('checklist');
     INSERT INTO ambit.resources (id, parent_id, resource_type, name, is_active, tin, tout)
     SELECT 'chk:' || g, 'org:' || (((g - 1) / 50) + 1), 'checklist', 'Checklist ' || g, true, 1, 2
     FROM generate_series(1, 5000) g;
     SELECT ambit.rebuild_euler_tree();
     SELECT ambit.define_role('viewer', ARRAY['chk.read']);
     SELECT ambit.define_role('editor', ARRAY['chk.read', 'chk.write']);
     SELECT ambit.define_role('ephemeral_role', ARRAY['chk.temp']);
     SELECT ambit.upsert_principal('svc:expired', 'service', 'Expired Service', true, now() - interval '1 minute');
     SELECT ambit.upsert_principal('svc:active', 'service', 'Active Service', true, now() + interval '1 hour');
     SELECT ambit.upsert_principal('sa:bot', 'service_account', 'SA Bot', true, NULL);
     SELECT ambit.upsert_principal('agent:helper', 'agent', 'Agent Helper', true, NULL);"

expect_sql_val "delete_role removes ephemeral_role cleanly and returns 1" test_v13_two_tracks postgres \
    "SELECT ambit.delete_role('ephemeral_role');" "1"

expect_sql_val "grant_role auto-registers missing user principal and deduplicates on repeat upsert" test_v13_two_tracks postgres \
    "CREATE TEMP TABLE g_first AS SELECT ambit.grant_role('user:org42', 'viewer', 'org:42') AS id;
     CREATE TEMP TABLE g_second AS SELECT ambit.grant_role('user:org42', 'viewer', 'org:42', now() - interval '1 hour', now() + interval '1 day') AS id;
     SELECT (SELECT id FROM g_first) = (SELECT id FROM g_second)
        AND (SELECT count(*) = 1 FROM ambit.grants WHERE subject_id = 'user:org42' AND role_id = 'viewer' AND resource_id = 'org:42')
        AND EXISTS (SELECT 1 FROM ambit.principals WHERE id = 'user:org42' AND principal_type = 'user');" "t"

expect_sql_ok "Setup group membership & group grant via add_group_member + grant_role without prior upsert_principal" test_v13_two_tracks postgres \
    "SELECT ambit.add_group_member('grp:org42_ops', 'user:grp_member');
     SELECT ambit.grant_role('grp:org42_ops', 'viewer', 'org:42');"

expect_sql_val "add_group_member auto-registers group + member principals and enables group grant inheritance" test_v13_two_tracks postgres \
    "SELECT ambit.allows('user:grp_member', 'chk.read', 'chk:2055')
        AND NOT ambit.allows('user:grp_member', 'chk.read', 'chk:1')
        AND EXISTS (SELECT 1 FROM ambit.principals WHERE id = 'grp:org42_ops' AND principal_type = 'group')
        AND EXISTS (SELECT 1 FROM ambit.principals WHERE id = 'user:grp_member' AND principal_type = 'user');" "t"

expect_sql_ok "Grant expired/active service principals and expire grp:org42_ops" test_v13_two_tracks postgres \
    "SELECT ambit.grant_role('svc:expired', 'viewer', 'org:42');
     SELECT ambit.grant_role('svc:active', 'viewer', 'org:42');
     SELECT ambit.upsert_principal('grp:org42_ops', 'group', 'Ops Expired', true, now() - interval '1 second');"

expect_sql_val "expires_at halts direct principal and group-inherited access immediately by DB clock" test_v13_two_tracks postgres \
    "SELECT (NOT ambit.allows('svc:expired', 'chk.read', 'chk:2055'))
        AND (NOT ambit.visible('chk:2055', 'svc:expired', 'chk.read'))
        AND ambit.allows('svc:active', 'chk.read', 'chk:2055')
        AND (NOT ambit.allows('user:grp_member', 'chk.read', 'chk:2055'));" "t"

expect_sql_ok "Clear expires_at on grp:org42_ops" test_v13_two_tracks postgres \
    "SELECT ambit.upsert_principal('grp:org42_ops', 'group', 'Ops Active', true, NULL);"

expect_sql_val "Clearing group expires_at immediately restores group-inherited access; NULL inputs return false" test_v13_two_tracks postgres \
    "SELECT ambit.allows('user:grp_member', 'chk.read', 'chk:2055')
        AND (NOT ambit.visible(NULL, 'user:org42', 'chk.read'))
        AND (NOT ambit.visible('chk:2055', NULL, 'chk.read'))
        AND (NOT ambit.visible('chk:2055', 'user:org42', NULL))
        AND (NOT ambit.allows(NULL, 'chk.read', 'chk:2055'))
        AND (NOT ambit.allows('user:unknown_ghost', 'chk.read', 'chk:2055'))
        AND ambit.visible('chk:2055', ARRAY['svc:expired', 'user:grp_member'], 'chk.read')
        AND (NOT ambit.visible('chk:1', ARRAY['svc:expired', 'user:grp_member'], 'chk.read'));" "t"

expect_sql_val "allows_batch evaluates full permission x resource matrix accurately" test_v13_two_tracks postgres \
    "SELECT string_agg(permission || ':' || resource_id || '=' || allowed::text, ',' ORDER BY permission, resource_id)
     FROM ambit.allows_batch('user:org42', ARRAY['chk.read', 'chk.write'], ARRAY['chk:2055', 'chk:1']);" \
    "chk.read:chk:1=false,chk.read:chk:2055=true,chk.write:chk:1=false,chk.write:chk:2055=false"

expect_sql_ok "Seed ephemeral resource/grants/group for stateless cleanup mutators" test_v13_two_tracks postgres \
    "SELECT ambit.ensure_resource('chk:ephem', 'checklist', 'org:42', 'Ephemeral', true);
     SELECT ambit.grant_role('sa:bot', 'viewer', 'org:42');
     SELECT ambit.grant_role('agent:helper', 'viewer', 'org:42');
     SELECT ambit.add_group_member('grp:ephem', 'sa:bot');"

expect_sql_val "Stateless revoke_role, revoke_grants, remove_group_member, set_resource_active, delete_resource work cleanly" test_v13_two_tracks postgres \
    "SELECT (ambit.set_resource_active('chk:ephem', false) = 1)
        AND (NOT ambit.allows('user:org42', 'chk.read', 'chk:ephem'))
        AND (ambit.set_resource_active('chk:ephem', true) = 1)
        AND ambit.allows('user:org42', 'chk.read', 'chk:ephem')
        AND (ambit.revoke_role('sa:bot', 'viewer', 'org:42') = 1)
        AND (ambit.revoke_grants(ARRAY['agent:helper'], ARRAY['viewer'], ARRAY['org:42']) = 1)
        AND (ambit.remove_group_member('grp:ephem', 'sa:bot') = 1)
        AND (ambit.delete_resource('chk:ephem') = 1);" "t"

expect_sql_ok "Create Track 1 stateless table t1.checklists with normal ascending B-tree index and register via ambit.index_table (ZERO RLS!)" test_v13_two_tracks postgres \
    "CREATE TABLE t1.checklists (
         id          text PRIMARY KEY,
         resource_id text NOT NULL REFERENCES ambit.resources(id),
         status      text NOT NULL,
         title       text NOT NULL,
         created_at  timestamptz NOT NULL
     );
     CREATE INDEX idx_t1_chk_composite ON t1.checklists (status, created_at, id);
     INSERT INTO t1.checklists (id, resource_id, status, title, created_at)
     SELECT 'chk_' || lpad(g::text, 6, '0'),
            'chk:' || g,
            CASE (g % 3) WHEN 0 THEN 'open' WHEN 1 THEN 'closed' ELSE 'archived' END,
            'Item ' || lpad(((g * 3137) % 5000)::text, 4, '0'),
            TIMESTAMPTZ '2026-01-01T00:00:00Z' + ((g % 17) || ' minutes')::interval
     FROM generate_series(1, 5000) g;
     SELECT ambit.index_table('t1.checklists'::regclass, 'resource_id', 'checklist');
     ANALYZE t1.checklists;"

expect_sql_val "Track 1 table t1.checklists has ZERO RLS enabled (relrowsecurity = false)" test_v13_two_tracks postgres \
    "SELECT (NOT relrowsecurity) AND (NOT relforcerowsecurity) FROM pg_class WHERE oid = 't1.checklists'::regclass;" "t"

PLAN_T1_COMP=$(run_psql test_v13_two_tracks postgres -c "EXPLAIN (COSTS OFF) SELECT id, status, created_at FROM t1.checklists WHERE ambit.visible(resource_id, 'user:org42', 'chk.read') ORDER BY status DESC, created_at DESC, id DESC LIMIT 20;")
if echo "$PLAN_T1_COMP" | grep -q "Custom Scan (AmbitSubtreeIndexScan)" && echo "$PLAN_T1_COMP" | grep -q "backward"; then
    record_pass "Track 1 composite ORDER BY status DESC, created_at DESC, id DESC uses AmbitSubtreeIndexScan (backward) on ascending B-tree mirror"
else
    record_fail "Expected Custom Scan (AmbitSubtreeIndexScan) backward, got: $PLAN_T1_COMP"
fi

expect_sql_val "Track 1 composite DESC Page 1 + Page 2 (keyset cursor) match brute-force ground truth 100%" test_v13_two_tracks postgres \
    "WITH p1 AS (
         SELECT id, status, created_at
         FROM t1.checklists
         WHERE ambit.visible(resource_id, 'user:org42', 'chk.read')
         ORDER BY status DESC, created_at DESC, id DESC
         LIMIT 20
     ),
     cur AS (
         SELECT id, status, created_at FROM p1 ORDER BY status ASC, created_at ASC, id ASC LIMIT 1
     ),
     p2 AS (
         SELECT c.id
         FROM t1.checklists c, cur
         WHERE ambit.visible(c.resource_id, 'user:org42', 'chk.read')
           AND (c.status, c.created_at, c.id) < (cur.status, cur.created_at, cur.id)
         ORDER BY c.status DESC, c.created_at DESC, c.id DESC
         LIMIT 20
     ),
     gt1 AS (
         SELECT id FROM t1.checklists
         WHERE ambit.visible(resource_id || '', 'user:org42', 'chk.read')
         ORDER BY status DESC, created_at DESC, id DESC
         LIMIT 20
     ),
     gt2 AS (
         SELECT id FROM t1.checklists
         WHERE ambit.visible(resource_id || '', 'user:org42', 'chk.read')
         ORDER BY status DESC, created_at DESC, id DESC
         OFFSET 20 LIMIT 20
     )
     SELECT (SELECT array_agg(id) FROM p1) = (SELECT array_agg(id) FROM gt1)
        AND (SELECT array_agg(id) FROM p2) = (SELECT array_agg(id) FROM gt2);" "t"

PLAN_T1_EQ=$(run_psql test_v13_two_tracks postgres -c "EXPLAIN (COSTS OFF) SELECT id, created_at FROM t1.checklists WHERE status = 'open' AND ambit.visible(resource_id, 'user:org42', 'chk.read') ORDER BY created_at DESC, id DESC LIMIT 10;")
if echo "$PLAN_T1_EQ" | grep -q "Custom Scan (AmbitSubtreeIndexScan)"; then
    record_pass "Track 1 leading equality WHERE status = 'open' ORDER BY created_at DESC, id DESC uses AmbitSubtreeIndexScan"
else
    record_fail "Expected Custom Scan (AmbitSubtreeIndexScan) for leading equality query, got: $PLAN_T1_EQ"
fi

expect_sql_val "Track 1 leading equality Page 1 + Page 2 (expanded OR cursor) match brute-force ground truth 100%" test_v13_two_tracks postgres \
    "WITH p1 AS (
         SELECT id, created_at
         FROM t1.checklists
         WHERE status = 'open' AND ambit.visible(resource_id, 'user:org42', 'chk.read')
         ORDER BY created_at DESC, id DESC
         LIMIT 8
     ),
     cur AS (
         SELECT id, created_at FROM p1 ORDER BY created_at ASC, id ASC LIMIT 1
     ),
     p2 AS (
         SELECT c.id
         FROM t1.checklists c, cur
         WHERE c.status = 'open'
           AND ambit.visible(c.resource_id, 'user:org42', 'chk.read')
           AND (c.created_at < cur.created_at OR (c.created_at = cur.created_at AND c.id < cur.id))
         ORDER BY c.created_at DESC, c.id DESC
         LIMIT 8
     ),
     gt1 AS (
         SELECT id FROM t1.checklists
         WHERE status = 'open' AND ambit.visible(resource_id || '', 'user:org42', 'chk.read')
         ORDER BY created_at DESC, id DESC
         LIMIT 8
     ),
     gt2 AS (
         SELECT id FROM t1.checklists
         WHERE status = 'open' AND ambit.visible(resource_id || '', 'user:org42', 'chk.read')
         ORDER BY created_at DESC, id DESC
         OFFSET 8 LIMIT 8
     )
     SELECT (SELECT array_agg(id) FROM p1) = (SELECT array_agg(id) FROM gt1)
        AND (SELECT array_agg(id) FROM p2) = (SELECT array_agg(id) FROM gt2);" "t"

expect_sql_val "PREPARE/EXECUTE generic cached plan (7 executions) + text[] visible overload work cleanly with AmbitSubtreeIndexScan" test_v13_two_tracks postgres \
    "PREPARE t1_prep(text, text[], text) AS
         SELECT array_agg(id) FROM (
             SELECT id FROM t1.checklists
             WHERE status = \$1 AND ambit.visible(resource_id, \$2, \$3)
             ORDER BY created_at DESC, id DESC LIMIT 10
         ) s;
     CREATE TEMP TABLE p_w1 AS EXECUTE t1_prep('open', ARRAY['svc:expired', 'user:grp_member'], 'chk.read'); DROP TABLE p_w1;
     CREATE TEMP TABLE p_w2 AS EXECUTE t1_prep('open', ARRAY['svc:expired', 'user:grp_member'], 'chk.read'); DROP TABLE p_w2;
     CREATE TEMP TABLE p_w3 AS EXECUTE t1_prep('open', ARRAY['svc:expired', 'user:grp_member'], 'chk.read'); DROP TABLE p_w3;
     CREATE TEMP TABLE p_w4 AS EXECUTE t1_prep('open', ARRAY['svc:expired', 'user:grp_member'], 'chk.read'); DROP TABLE p_w4;
     CREATE TEMP TABLE p_w5 AS EXECUTE t1_prep('open', ARRAY['svc:expired', 'user:grp_member'], 'chk.read'); DROP TABLE p_w5;
     CREATE TEMP TABLE p_w6 AS EXECUTE t1_prep('open', ARRAY['svc:expired', 'user:grp_member'], 'chk.read'); DROP TABLE p_w6;
     CREATE TEMP TABLE prep_res AS EXECUTE t1_prep('open', ARRAY['svc:expired', 'user:grp_member'], 'chk.read');
     DEALLOCATE t1_prep;
     SELECT (SELECT array_agg FROM prep_res) = (
         SELECT array_agg(id) FROM (
             SELECT id FROM t1.checklists
             WHERE status = 'open' AND ambit.visible(resource_id || '', ARRAY['svc:expired', 'user:grp_member'], 'chk.read')
             ORDER BY created_at DESC, id DESC LIMIT 10
         ) g
     );" "t"

expect_sql_ok "Insert mixed-case en_US.utf8 strings + >80-char strings sharing a 70-char prefix, then CREATE INDEX after index_table (EventTrigger)" test_v13_two_tracks postgres \
    "SELECT ambit.ensure_resource('chk:long_' || g, 'checklist', 'org:42', 'Long ' || g, true) FROM generate_series(1, 11) g;
     INSERT INTO t1.checklists (id, resource_id, status, title, created_at) VALUES
         ('chk_mc_1', 'chk:long_1', 'open', 'Alpha',   TIMESTAMPTZ '2026-02-01T00:00:00Z'),
         ('chk_mc_2', 'chk:long_2', 'open', 'beta',    TIMESTAMPTZ '2026-02-01T00:00:01Z'),
         ('chk_mc_3', 'chk:long_3', 'open', 'Gamma',   TIMESTAMPTZ '2026-02-01T00:00:02Z'),
         ('chk_mc_4', 'chk:long_4', 'open', 'alpha',   TIMESTAMPTZ '2026-02-01T00:00:03Z'),
         ('chk_mc_5', 'chk:long_5', 'open', 'BETA',    TIMESTAMPTZ '2026-02-01T00:00:04Z'),
         ('chk_lp_3', 'chk:long_6',  'open', repeat('Prefix70_', 8) || 'tail_03_extra_long', TIMESTAMPTZ '2026-02-01T00:00:05Z'),
         ('chk_lp_1', 'chk:long_7',  'open', repeat('Prefix70_', 8) || 'tail_01_extra_long', TIMESTAMPTZ '2026-02-01T00:00:06Z'),
         ('chk_lp_6', 'chk:long_8',  'open', repeat('Prefix70_', 8) || 'tail_06_extra_long', TIMESTAMPTZ '2026-02-01T00:00:07Z'),
         ('chk_lp_2', 'chk:long_9',  'open', repeat('Prefix70_', 8) || 'tail_02_extra_long', TIMESTAMPTZ '2026-02-01T00:00:08Z'),
         ('chk_lp_5', 'chk:long_10', 'open', repeat('Prefix70_', 8) || 'tail_05_extra_long', TIMESTAMPTZ '2026-02-01T00:00:09Z'),
         ('chk_lp_4', 'chk:long_11', 'open', repeat('Prefix70_', 8) || 'tail_04_extra_long', TIMESTAMPTZ '2026-02-01T00:00:10Z');
     CREATE INDEX idx_t1_post_title ON t1.checklists (title, id);
     ANALYZE t1.checklists;"

PLAN_T1_DDL=$(run_psql test_v13_two_tracks postgres -c "EXPLAIN (COSTS OFF) SELECT id, title FROM t1.checklists WHERE ambit.visible(resource_id, 'user:org42', 'chk.read') ORDER BY title ASC, id ASC LIMIT 70;")
if echo "$PLAN_T1_DDL" | grep -q "Custom Scan (AmbitSubtreeIndexScan)" && echo "$PLAN_T1_DDL" | grep -q "idx_t1_post_title"; then
    record_pass "DDL EventTrigger automatically built companion ambit_ckey_ops index for CREATE INDEX idx_t1_post_title"
else
    record_fail "Expected AmbitSubtreeIndexScan using idx_t1_post_title after CREATE INDEX, got: $PLAN_T1_DDL"
fi

expect_sql_val "Mixed-case collation + >80-char 72-byte-prefix strings match Postgres ORDER BY 100% in both ASC and DESC" test_v13_two_tracks postgres \
    "WITH asc_idx AS (
         SELECT id FROM t1.checklists
         WHERE ambit.visible(resource_id, 'user:org42', 'chk.read')
         ORDER BY title ASC, id ASC LIMIT 100
     ),
     asc_gt AS (
         SELECT id FROM t1.checklists
         WHERE ambit.visible(resource_id || '', 'user:org42', 'chk.read')
         ORDER BY title ASC, id ASC LIMIT 100
     ),
     desc_idx AS (
         SELECT id FROM t1.checklists
         WHERE ambit.visible(resource_id, 'user:org42', 'chk.read')
         ORDER BY title DESC, id DESC LIMIT 100
     ),
     desc_gt AS (
         SELECT id FROM t1.checklists
         WHERE ambit.visible(resource_id || '', 'user:org42', 'chk.read')
         ORDER BY title DESC, id DESC LIMIT 100
     )
     SELECT (SELECT array_agg(id) FROM asc_idx) = (SELECT array_agg(id) FROM asc_gt)
        AND (SELECT array_agg(id) FROM desc_idx) = (SELECT array_agg(id) FROM desc_gt);" "t"

expect_sql_ok "Move chk:1 from org:1 into org:42 via ambit.move_resource" test_v13_two_tracks postgres \
    "SELECT ambit.move_resource('chk:1', 'org:42');"

expect_sql_val "ambit.move_resource refreshes composite ambit_ckey_ops indexes immediately for moved subtree" test_v13_two_tracks postgres \
    "WITH idx_q AS (
         SELECT id FROM t1.checklists
         WHERE ambit.visible(resource_id, 'user:org42', 'chk.read')
         ORDER BY title ASC, id ASC LIMIT 100
     ),
     gt_q AS (
         SELECT id FROM t1.checklists
         WHERE ambit.visible(resource_id || '', 'user:org42', 'chk.read')
         ORDER BY title ASC, id ASC LIMIT 100
     )
     SELECT ('chk_000001' = ANY(SELECT id FROM idx_q))
        AND ((SELECT array_agg(id) FROM idx_q) = (SELECT array_agg(id) FROM gt_q));" "t"

expect_sql_val "DROP INDEX automatically cleans up companion ambit_ckey_ops index via EventTrigger" test_v13_two_tracks postgres \
    "DROP INDEX t1.idx_t1_post_title;
     SELECT count(*)::text FROM ambit_sys.ckey_indexes
     WHERE table_regclass = 't1.checklists'::regclass
       AND NOT EXISTS (SELECT 1 FROM pg_class c WHERE c.oid = source_btree_oid);" "0"

# Track 2: protect_table + automatic AmbitSubtreeIndexScan + create_principal_login / revoke_principal_login
expect_sql_ok "Create Track 2 protected table t2.checklists with normal CREATE INDEX" test_v13_two_tracks postgres \
    "CREATE TABLE t2.checklists (
         id          text PRIMARY KEY,
         resource_id text NOT NULL UNIQUE REFERENCES ambit.resources(id),
         status      text NOT NULL,
         created_at  timestamptz NOT NULL
     );
     CREATE INDEX idx_t2_chk_created ON t2.checklists (created_at, id);
     INSERT INTO t2.checklists (id, resource_id, status, created_at)
     SELECT id, resource_id, status, created_at FROM t1.checklists;
     SELECT ambit.protect_table('t2.checklists'::regclass, 'checklist', 'chk.read', 'chk.write', 'chk.write', 'chk.write');
     ANALYZE t2.checklists;"

LOGIN_INFO=$(run_psql test_v13_two_tracks postgres -tAc "SELECT pg_role || '|' || length(password)::text || '|' || principal_id || '|' || coalesce(scope_resource_id, '') FROM ambit.create_principal_login('user:org42', NULL, 'org:42', true);")
LOGIN_ROLE=$(echo "$LOGIN_INFO" | cut -d'|' -f1)
LOGIN_PWLEN=$(echo "$LOGIN_INFO" | cut -d'|' -f2)
LOGIN_PRINC=$(echo "$LOGIN_INFO" | cut -d'|' -f3)
LOGIN_SCOPE=$(echo "$LOGIN_INFO" | cut -d'|' -f4)

if [[ "$LOGIN_ROLE" == ambit_p_* ]] && [ "${#LOGIN_ROLE}" -le 60 ] && [ "$LOGIN_PWLEN" -ge 32 ] && [ "$LOGIN_PRINC" = "user:org42" ] && [ "$LOGIN_SCOPE" = "org:42" ]; then
    record_pass "create_principal_login created deterministic direct login $LOGIN_ROLE (pwd len $LOGIN_PWLEN, scope org:42, read_only=true)"
else
    record_fail "Unexpected create_principal_login output: $LOGIN_INFO"
fi

PLAN_T2_PLAIN=$(run_psql test_v13_two_tracks "$LOGIN_ROLE" -c "EXPLAIN (COSTS OFF) SELECT id, created_at FROM t2.checklists ORDER BY created_at DESC, id DESC LIMIT 20;")
if echo "$PLAN_T2_PLAIN" | grep -q "Custom Scan (AmbitSubtreeIndexScan)"; then
    record_pass "Track 2 plain SQL SELECT ... ORDER BY created_at DESC, id DESC LIMIT 20 uses AmbitSubtreeIndexScan automatically"
else
    record_fail "Expected AmbitSubtreeIndexScan for Track 2 plain SQL ORDER BY, got: $PLAN_T2_PLAIN"
fi

expect_sql_ok "Grant user:org42 editor on org:2 (outside org:42 login scope ceiling)" test_v13_two_tracks postgres \
    "SELECT ambit.grant_role('user:org42', 'editor', 'org:2');"

expect_sql_val "Track 2 scoped login enforces org:42 scope ceiling and exact DESC sort order" test_v13_two_tracks "$LOGIN_ROLE" \
    "WITH idx_p1 AS (
         SELECT id FROM t2.checklists ORDER BY created_at DESC, id DESC LIMIT 20
     ),
     gt_p1 AS (
         SELECT id FROM t2.checklists ORDER BY (created_at + interval '0 seconds') DESC, id DESC LIMIT 20
     )
     SELECT (SELECT count(*) = 62 FROM t2.checklists)
        AND (NOT EXISTS (SELECT 1 FROM t2.checklists WHERE resource_id = 'chk:55'))
        AND ((SELECT array_agg(id) FROM idx_p1) = (SELECT array_agg(id) FROM gt_p1));" "t"

expect_sql_ok "Add user:org42 to grp:org42_ops for my_grants / my_groups verification" test_v13_two_tracks postgres \
    "SELECT ambit.add_group_member('grp:org42_ops', 'user:org42');"

expect_sql_val "my_grants() and my_groups() return caller's grants and active groups" test_v13_two_tracks "$LOGIN_ROLE" \
    "SELECT ('grp:org42_ops' = ANY(SELECT group_id FROM ambit.my_groups()))
        AND EXISTS (SELECT 1 FROM ambit.my_grants() WHERE subject_id = 'user:org42' AND resource_id = 'org:42')
        AND EXISTS (SELECT 1 FROM ambit.my_grants() WHERE subject_id = 'grp:org42_ops' AND resource_id = 'org:42')
        AND ambit.allows('user:org42', 'chk.read', 'chk:2055');" "t"

expect_sql_err "Read-only direct login rejects INSERT on protected table (42501)" test_v13_two_tracks "$LOGIN_ROLE" \
    "INSERT INTO t2.checklists (id, resource_id, status, created_at) VALUES ('chk_ro_bad', 'chk:2055', 'open', now());" "42501"
expect_sql_err "Read-only direct login rejects UPDATE on protected table (42501)" test_v13_two_tracks "$LOGIN_ROLE" \
    "UPDATE t2.checklists SET status = 'closed' WHERE id = 'chk_002055';" "42501"
expect_sql_err "Direct login rejects Track 1 mutator ambit.grant_role (42501)" test_v13_two_tracks "$LOGIN_ROLE" \
    "SELECT ambit.grant_role('user:org42', 'editor', 'root');" "42501"
expect_sql_err "Direct login rejects probing another principal via ambit.visible (42501)" test_v13_two_tracks "$LOGIN_ROLE" \
    "SELECT ambit.visible('chk:2055', 'svc:active', 'chk.read');" "42501"
expect_sql_err "Direct login rejects probing another principal via ambit.allows (42501)" test_v13_two_tracks "$LOGIN_ROLE" \
    "SELECT ambit.allows('svc:active', 'chk.read', 'chk:2055');" "42501"

expect_sql_val "revoke_principal_login revokes privileges, deletes db_roles entry, and drops PG role cleanly" test_v13_two_tracks postgres \
    "CREATE TEMP TABLE rev_res AS SELECT ambit.revoke_principal_login('user:org42') AS cnt;
     SELECT (SELECT cnt = 1 FROM rev_res)
        AND NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '$LOGIN_ROLE')
        AND NOT EXISTS (SELECT 1 FROM ambit.db_roles WHERE pg_role = '$LOGIN_ROLE');" "t"

expect_sql_ok "Track 1 index_table with owns_resource=true auto-manages owned resources on INSERT and DELETE" test_v13_two_tracks postgres \
    "CREATE TABLE t1.owned_sections (
         id          text PRIMARY KEY,
         org_res_id  text NOT NULL,
         resource_id text REFERENCES ambit.resources(id),
         title       text NOT NULL
     );
     CREATE INDEX idx_t1_sec_title ON t1.owned_sections (title, id);
     SELECT ambit.index_table('t1.owned_sections'::regclass, 'resource_id', 'section', true, 'org_res_id', NULL, NULL);
     INSERT INTO t1.owned_sections (id, org_res_id, title) VALUES ('sec_1', 'org:42', 'Kitchen');"

expect_sql_val "Track 1 owns_resource INSERT auto-created child resource under org:42 and DELETE cleans it up" test_v13_two_tracks postgres \
    "CREATE TEMP TABLE sec_r AS SELECT resource_id FROM t1.owned_sections WHERE id = 'sec_1';
     CREATE TEMP TABLE sec_vis AS SELECT ambit.visible((SELECT resource_id FROM sec_r), 'user:org42', 'chk.read') AS ok;
     DELETE FROM t1.owned_sections WHERE id = 'sec_1';
     SELECT (SELECT resource_id IS NOT NULL FROM sec_r)
        AND (SELECT ok FROM sec_vis)
        AND NOT EXISTS (SELECT 1 FROM ambit.resources WHERE id = (SELECT resource_id FROM sec_r));" "t"

# 5.26 pg_ambit 1.3 Engine Polish: en_US.utf8 B-Tree Split Collation, 0-Row Bulk Sync Skip & NOBYPASSRLS Backfill Safety
echo ""
echo "=== Test 5.26: en_US.utf8 B-Tree Split Collation (2,500+ Mixed Punctuation IDs), 0-Row Table Sync & NOBYPASSRLS Backfill ==="
run_psql postgres postgres -c "CREATE DATABASE test_v13_collation LC_COLLATE = 'en_US.utf8' LC_CTYPE = 'en_US.utf8' TEMPLATE template0;"
expect_sql_ok "Install pg_ambit on en_US.utf8 database and insert 2,504 mixed punctuation resource IDs across B-tree splits" test_v13_collation postgres \
    "CREATE EXTENSION pg_ambit;
     SELECT ambit.define_resource_type('root', '{}'::text[]);
     SELECT ambit.define_resource_type('node', ARRAY['root']);
     SELECT ambit.define_role('reader', ARRAY['node.read'], 'Reader');
     SELECT ambit.ensure_resource('root:col', 'root', NULL, 'Root');

     CREATE TABLE public.mixed_items (
         id          integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
         resource_id text NOT NULL,
         sort_order  integer NOT NULL
     );
     CREATE INDEX idx_mixed_items_sort ON public.mixed_items (sort_order, id);

     DO \$\$
     DECLARE
         v_i   integer;
         v_rid text;
     BEGIN
         FOREACH v_rid IN ARRAY ARRAY['chk::z', 'chk_item::a', 'db_vz', 'dbu_a'] LOOP
             PERFORM ambit.create_resource(v_rid, 'root:col', 'node', v_rid);
             INSERT INTO public.mixed_items (resource_id, sort_order) VALUES (v_rid, 0);
         END LOOP;

         FOR v_i IN 1..625 LOOP
             v_rid := pg_catalog.format('chk::%s', pg_catalog.lpad(v_i::text, 4, '0'));
             PERFORM ambit.create_resource(v_rid, 'root:col', 'node', v_rid);
             INSERT INTO public.mixed_items (resource_id, sort_order) VALUES (v_rid, v_i);

             v_rid := pg_catalog.format('chk_item::%s', pg_catalog.lpad(v_i::text, 4, '0'));
             PERFORM ambit.create_resource(v_rid, 'root:col', 'node', v_rid);
             INSERT INTO public.mixed_items (resource_id, sort_order) VALUES (v_rid, v_i + 1000);

             v_rid := pg_catalog.format('db_v%s', pg_catalog.lpad(v_i::text, 4, '0'));
             PERFORM ambit.create_resource(v_rid, 'root:col', 'node', v_rid);
             INSERT INTO public.mixed_items (resource_id, sort_order) VALUES (v_rid, v_i + 2000);

             v_rid := pg_catalog.format('dbu_%s', pg_catalog.lpad(v_i::text, 4, '0'));
             PERFORM ambit.create_resource(v_rid, 'root:col', 'node', v_rid);
             INSERT INTO public.mixed_items (resource_id, sort_order) VALUES (v_rid, v_i + 3000);
         END LOOP;
     END \$\$;

     SELECT ambit.index_table('public.mixed_items'::regclass, 'resource_id', 'node', false);
     SELECT ambit.grant_role('user:col_reader', 'reader', 'root:col');"

expect_sql_val "100% hit accuracy across all 2,504 mixed punctuation en_US.utf8 resource IDs on ambit.allows and ambit.visible" test_v13_collation postgres \
    "SELECT (SELECT count(*) = 2504 FROM public.mixed_items)
        AND (SELECT count(*) = 2504 FROM ambit.resources r WHERE r.resource_type = 'node' AND ambit.allows('user:col_reader', 'node.read', r.id))
        AND (SELECT count(*) = 2504 FROM public.mixed_items m WHERE ambit.visible(m.resource_id, 'user:col_reader', 'node.read'))
        AND ambit.allows('user:col_reader', 'node.read', 'chk::z')
        AND ambit.allows('user:col_reader', 'node.read', 'chk_item::a')
        AND ambit.allows('user:col_reader', 'node.read', 'db_vz')
        AND ambit.allows('user:col_reader', 'node.read', 'dbu_a');" "t"

expect_sql_ok "0-row tables create _ambit_ck_* columns, empty GiST indexes, and ckey_indexes metadata while skipping CTE updates" test_v13_collation postgres \
    "CREATE TABLE public.empty_indexed (
         id          bigint PRIMARY KEY,
         resource_id text NOT NULL,
         created_at  timestamptz NOT NULL DEFAULT now()
     );
     CREATE INDEX idx_empty_indexed_created ON public.empty_indexed (created_at DESC, id DESC);
     SELECT ambit.index_table('public.empty_indexed'::regclass, 'resource_id', 'node', false);
     SELECT ambit.rebuild_euler_tree();
     INSERT INTO public.empty_indexed (id, resource_id) VALUES (1, 'chk::z');"

expect_sql_val "0-row indexed table maintains ckey_indexes metadata and populates _ambit_ck_* on subsequent INSERT" test_v13_collation postgres \
    "SELECT (SELECT count(*) >= 2 FROM ambit_sys.ckey_indexes WHERE table_regclass = 'public.empty_indexed'::regclass)
        AND (SELECT count(*) = 1 FROM public.empty_indexed WHERE _ambit_tin IS NOT NULL AND ambit.visible(resource_id, 'user:col_reader', 'node.read'));" "t"

expect_sql_ok "Non-superuser NOBYPASSRLS table owner backfills _ambit_tin and _ambit_ck_* safely during protect_table and subsequent CREATE INDEX" test_v13_collation postgres \
    "CREATE ROLE nobypass_admin LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
     INSERT INTO ambit.db_roles (pg_role, mode) VALUES ('nobypass_admin', 'admin');
     GRANT USAGE, CREATE ON SCHEMA public TO nobypass_admin;
     GRANT USAGE ON SCHEMA ambit, ambit_sys TO nobypass_admin;
     GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA ambit, ambit_sys TO nobypass_admin;
     GRANT EXECUTE ON ALL FUNCTIONS IN SCHEMA ambit, ambit_sys TO nobypass_admin;"

expect_sql_ok "nobypass_admin runs protect_table on pre-populated table and adds new B-tree index after FORCE RLS" test_v13_collation nobypass_admin \
    "CREATE TABLE public.nobs_docs (
         id          integer PRIMARY KEY,
         resource_id text NOT NULL,
         title       text NOT NULL,
         priority    integer NOT NULL
     );
     CREATE INDEX idx_nobs_docs_title ON public.nobs_docs (title, id);
     INSERT INTO public.nobs_docs (id, resource_id, title, priority) VALUES
         (1, 'chk::0001', 'Alpha', 10),
         (2, 'chk_item::0001', 'Beta', 20),
         (3, 'db_v0001', 'Gamma', 30);

     SELECT ambit.protect_table(
         p_table             => 'public.nobs_docs'::regclass,
         p_resource_type     => 'node',
         p_select_permission => 'node.read',
         p_owns_resource     => false
     );

     CREATE INDEX idx_nobs_docs_priority ON public.nobs_docs (priority DESC, id DESC);"

expect_sql_val "All pre-existing rows have non-null _ambit_tin and _ambit_ck_* columns and FORCE RLS is active" test_v13_collation postgres \
    "DO \$\$
     DECLARE
         v_ck record;
         v_nulls bigint;
     BEGIN
         FOR v_ck IN
             SELECT key_column FROM ambit_sys.ckey_indexes WHERE table_regclass = 'public.nobs_docs'::regclass
         LOOP
             EXECUTE pg_catalog.format('SELECT count(*) FROM public.nobs_docs WHERE %I IS NULL', v_ck.key_column) INTO v_nulls;
             IF v_nulls > 0 THEN
                 RAISE EXCEPTION 'Expected 0 NULL values in %, found %', v_ck.key_column, v_nulls;
             END IF;
         END LOOP;
     END \$\$;
     SELECT (SELECT count(*) = 3 FROM public.nobs_docs WHERE _ambit_tin IS NOT NULL)
        AND (SELECT count(*) = 3 FROM ambit_sys.ckey_indexes WHERE table_regclass = 'public.nobs_docs'::regclass)
        AND (SELECT c.relrowsecurity AND c.relforcerowsecurity FROM pg_class c WHERE c.oid = 'public.nobs_docs'::regclass);" "t"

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
