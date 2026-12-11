"""Integration tests for AmbitDB v0.6.0 Track 1 Stateless FastAPI backend."""

from __future__ import annotations

import os
import sys
from collections.abc import Iterator
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from urllib.parse import urlparse, urlunparse

import psycopg
import pytest
from fastapi.testclient import TestClient

BACKEND_DIR = Path(__file__).resolve().parents[1]
if str(BACKEND_DIR) not in sys.path:
    sys.path.insert(0, str(BACKEND_DIR))

from main import (  # noqa: E402
    SQL_LIST_PROJECTS,
    SQL_LIST_TASKS,
    SQL_LIST_TASKS_BY_STATUS,
    create_app,
)

ADMIN_SERVER_URL = os.getenv(
    "ADMIN_SERVER_URL",
    "postgresql://postgres@localhost:5432/postgres",
)
TEST_DB_NAME = os.getenv("AMBIT_TEST_DB", "ambit_fastapi_test")
SCHEMA_PATH = BACKEND_DIR / "schema.sql"

ACME_LAUNCH_PROJECT_ID = "aaaaaaaa-1111-4111-8111-111111111111"
ACME_BILLING_PROJECT_ID = "aaaaaaaa-2222-4222-8222-222222222222"
GLOBEX_MIGRATION_PROJECT_ID = "bbbbbbbb-1111-4111-8111-111111111111"

SAM_SHARED_TASK_ID = "10000000-0000-4000-8000-000000000001"
ACME_LAUNCH_TASK_2_ID = "10000000-0000-4000-8000-000000000002"
ACME_BILLING_TASK_ID = "10000000-0000-4000-8000-000000000003"
GLOBEX_TASK_ID = "20000000-0000-4000-8000-000000000001"


def _conninfo_for(user: str, dbname: str) -> str:
    parsed = urlparse(ADMIN_SERVER_URL)
    host = parsed.hostname or "localhost"
    port = f":{parsed.port}" if parsed.port else ""
    userinfo = user
    if parsed.password:
        userinfo = f"{user}:{parsed.password}"
    netloc = f"{userinfo}@{host}{port}"
    return urlunparse((parsed.scheme or "postgresql", netloc, f"/{dbname}", "", "", ""))


def _as_user(principal: str) -> dict[str, str]:
    return {"X-Demo-User": principal}


def _recreate_and_seed_database() -> None:
    schema_sql = SCHEMA_PATH.read_text(encoding="utf-8")

    with psycopg.connect(ADMIN_SERVER_URL, autocommit=True) as admin_conn:
        admin_conn.execute(
            f'DROP DATABASE IF EXISTS "{TEST_DB_NAME}" WITH (FORCE)'
        )
        has_template = admin_conn.execute(
            "SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = 'ambit_template' AND datistemplate)"
        ).fetchone()
        if has_template and has_template[0]:
            admin_conn.execute(
                f'CREATE DATABASE "{TEST_DB_NAME}" TEMPLATE ambit_template'
            )
        else:
            admin_conn.execute(f'CREATE DATABASE "{TEST_DB_NAME}"')

    with psycopg.connect(
        _conninfo_for("postgres", TEST_DB_NAME), autocommit=True
    ) as db_conn:
        db_conn.execute(schema_sql)


@pytest.fixture()
def client() -> Iterator[TestClient]:
    """Create a fresh test database, seed Track 1 schema.sql, and yield a TestClient."""
    _recreate_and_seed_database()
    # Track 1 uses ONE standard PostgreSQL DATABASE_URL connection pool (no separate delegate role).
    app = create_app(_conninfo_for("postgres", TEST_DB_NAME))
    with TestClient(app) as test_client:
        yield test_client


def test_track1_tables_have_zero_rls_and_auto_mirrored_ckey_indexes(
    client: TestClient,
) -> None:
    _ = client
    with psycopg.connect(_conninfo_for("postgres", TEST_DB_NAME)) as conn:
        rls_count = conn.execute(
            """
            SELECT count(*)
            FROM pg_class
            WHERE oid IN (
                'app.organizations'::regclass,
                'app.projects'::regclass,
                'app.tasks'::regclass
            )
              AND (relrowsecurity OR relforcerowsecurity)
            """
        ).fetchone()[0]
        assert rls_count == 0, "Track 1 tables must have zero RLS policies enabled."

        ckey_count = conn.execute(
            """
            SELECT count(*)
            FROM ambit_sys.ckey_indexes
            WHERE table_regclass IN ('app.projects'::regclass, 'app.tasks'::regclass)
            """
        ).fetchone()[0]
        assert ckey_count >= 4


def test_alex_org_admin_sees_all_acme_rows_and_can_write(client: TestClient) -> None:
    projects_resp = client.get("/api/projects", headers=_as_user("user:alex"))
    assert projects_resp.status_code == 200
    assert [p["name"] for p in projects_resp.json()] == ["Billing", "Launch"]

    tasks_resp = client.get("/api/tasks", headers=_as_user("user:alex"))
    assert tasks_resp.status_code == 200
    task_ids = [t["id"] for t in tasks_resp.json()]
    # Ordered by created_at DESC, id DESC
    assert task_ids == [
        ACME_BILLING_TASK_ID,
        ACME_LAUNCH_TASK_2_ID,
        SAM_SHARED_TASK_ID,
    ]
    assert GLOBEX_TASK_ID not in task_ids

    create_resp = client.post(
        f"/api/projects/{ACME_LAUNCH_PROJECT_ID}/tasks",
        headers=_as_user("user:alex"),
        json={"title": "Verify launch checklist"},
    )
    assert create_resp.status_code == 201
    created = create_resp.json()
    assert created["title"] == "Verify launch checklist"
    assert created["resource_id"]

    rename_resp = client.patch(
        f"/api/tasks/{ACME_LAUNCH_TASK_2_ID}",
        headers=_as_user("user:alex"),
        json={"title": "Publish updated pricing page"},
    )
    assert rename_resp.status_code == 200
    assert rename_resp.json()["title"] == "Publish updated pricing page"


def test_maya_group_inheritance_completes_task_but_rename_and_create_raise_403(
    client: TestClient,
) -> None:
    # Confirm Maya holds ZERO direct grants in ambit.grants — her access comes 100% from grp:acme-launch-squad!
    with psycopg.connect(_conninfo_for("postgres", TEST_DB_NAME)) as conn:
        direct_count = conn.execute(
            "SELECT count(*) FROM ambit.grants WHERE subject_id = 'user:maya'"
        ).fetchone()[0]
        assert direct_count == 0

    projects_resp = client.get("/api/projects", headers=_as_user("user:maya"))
    assert projects_resp.status_code == 200
    assert [p["id"] for p in projects_resp.json()] == [ACME_LAUNCH_PROJECT_ID]

    complete_resp = client.patch(
        f"/api/tasks/{ACME_LAUNCH_TASK_2_ID}/complete",
        headers=_as_user("user:maya"),
    )
    assert complete_resp.status_code == 200
    completed = complete_resp.json()
    assert completed["status"] == "completed"
    assert completed["completed_at"] is not None

    # Status filter query returns only remaining open tasks for Maya
    open_tasks = client.get(
        "/api/tasks?status=open", headers=_as_user("user:maya")
    ).json()
    assert [t["id"] for t in open_tasks] == [SAM_SHARED_TASK_ID]

    rename_resp = client.patch(
        f"/api/tasks/{ACME_LAUNCH_TASK_2_ID}",
        headers=_as_user("user:maya"),
        json={"title": "Maya should not rename this"},
    )
    assert rename_resp.status_code == 403
    assert rename_resp.json()["detail"]["sqlstate"] == "42501"

    create_resp = client.post(
        f"/api/projects/{ACME_LAUNCH_PROJECT_ID}/tasks",
        headers=_as_user("user:maya"),
        json={"title": "Maya should not create tasks"},
    )
    assert create_resp.status_code == 403


def test_dynamic_group_membership_and_grant_revoke_without_user_pre_sync(
    client: TestClient,
) -> None:
    # Brand-new external IdP user (user:priya_okta) never pre-inserted in ambit.principals
    assert client.get("/api/projects", headers=_as_user("user:priya_okta")).json() == []
    assert client.get("/api/tasks", headers=_as_user("user:priya_okta")).json() == []

    # Jordan (Globex Admin) cannot manage groups or grants on org:acme
    denied_group = client.post(
        "/api/groups/grp:acme-billing-ops/members",
        headers=_as_user("user:jordan"),
        json={"member_id": "user:priya_okta", "org_resource_id": "org:acme"},
    )
    assert denied_group.status_code == 403

    # Alex (Acme Admin) adds user:priya_okta to grp:acme-billing-ops and grants project_member on Billing
    add_member_resp = client.post(
        "/api/groups/grp:acme-billing-ops/members",
        headers=_as_user("user:alex"),
        json={"member_id": "user:priya_okta", "org_resource_id": "org:acme"},
    )
    assert add_member_resp.status_code == 200

    grant_resp = client.post(
        "/api/grants",
        headers=_as_user("user:alex"),
        json={
            "subject_id": "grp:acme-billing-ops",
            "role_key": "project_member",
            "resource_id": "project:acme-billing",
        },
    )
    assert grant_resp.status_code == 200
    assert grant_resp.json()["grant_id"]

    # Priya immediately inherits access to Billing project & Billing task
    priya_projects = client.get(
        "/api/projects", headers=_as_user("user:priya_okta")
    ).json()
    assert [p["id"] for p in priya_projects] == [ACME_BILLING_PROJECT_ID]

    priya_tasks = client.get("/api/tasks", headers=_as_user("user:priya_okta")).json()
    assert [t["id"] for t in priya_tasks] == [ACME_BILLING_TASK_ID]

    # Revoking the group grant immediately removes Priya's inherited access
    revoke_resp = client.delete(
        "/api/grants",
        headers=_as_user("user:alex"),
        params={
            "subject_id": "grp:acme-billing-ops",
            "role_key": "project_member",
            "resource_id": "project:acme-billing",
        },
    )
    assert revoke_resp.status_code == 200
    assert revoke_resp.json()["revoked"] == 1

    assert client.get("/api/projects", headers=_as_user("user:priya_okta")).json() == []
    assert client.get("/api/tasks", headers=_as_user("user:priya_okta")).json() == []


def test_sam_external_guest_and_jordan_tenant_isolation(client: TestClient) -> None:
    assert client.get("/api/projects", headers=_as_user("user:sam")).json() == []
    assert [
        t["id"] for t in client.get("/api/tasks", headers=_as_user("user:sam")).json()
    ] == [SAM_SHARED_TASK_ID]

    rename_resp = client.patch(
        f"/api/tasks/{SAM_SHARED_TASK_ID}",
        headers=_as_user("user:sam"),
        json={"title": "Guest rename attempt"},
    )
    assert rename_resp.status_code == 403

    # Jordan sees only Globex rows and gets 404 (anti-oracle) on unseen Acme task IDs
    assert [
        p["id"]
        for p in client.get("/api/projects", headers=_as_user("user:jordan")).json()
    ] == [GLOBEX_MIGRATION_PROJECT_ID]
    assert [
        t["id"]
        for t in client.get("/api/tasks", headers=_as_user("user:jordan")).json()
    ] == [GLOBEX_TASK_ID]
    assert (
        client.get(
            f"/api/projects/{ACME_LAUNCH_PROJECT_ID}/tasks",
            headers=_as_user("user:jordan"),
        ).json()
        == []
    )
    cross_patch = client.patch(
        f"/api/tasks/{ACME_LAUNCH_TASK_2_ID}",
        headers=_as_user("user:jordan"),
        json={"title": "Cross-org probe"},
    )
    assert cross_patch.status_code == 404


def test_explain_proves_ambit_subtree_index_scan_on_track1_visible_queries(
    client: TestClient,
) -> None:
    _ = client
    with psycopg.connect(_conninfo_for("postgres", TEST_DB_NAME)) as conn:
        tasks_plan_rows = conn.execute(
            f"EXPLAIN (COSTS OFF) {SQL_LIST_TASKS}",
            {"principal_id": "user:maya", "limit": 20},
        ).fetchall()
        tasks_plan = "\n".join(str(r[0]) for r in tasks_plan_rows)
        assert "Custom Scan (AmbitSubtreeIndexScan)" in tasks_plan, (
            f"Expected Custom Scan (AmbitSubtreeIndexScan) for Track 1 tasks query, got:\n{tasks_plan}"
        )

        status_plan_rows = conn.execute(
            f"EXPLAIN (COSTS OFF) {SQL_LIST_TASKS_BY_STATUS}",
            {"status": "open", "principal_id": "user:maya", "limit": 20},
        ).fetchall()
        status_plan = "\n".join(str(r[0]) for r in status_plan_rows)
        assert "Custom Scan (AmbitSubtreeIndexScan)" in status_plan, (
            f"Expected Custom Scan (AmbitSubtreeIndexScan) for Track 1 status-prefixed query, got:\n{status_plan}"
        )

        projects_plan_rows = conn.execute(
            f"EXPLAIN (COSTS OFF) {SQL_LIST_PROJECTS}",
            {"principal_id": "user:alex", "limit": 20},
        ).fetchall()
        projects_plan = "\n".join(str(r[0]) for r in projects_plan_rows)
        assert "Custom Scan (AmbitSubtreeIndexScan)" in projects_plan, (
            f"Expected Custom Scan (AmbitSubtreeIndexScan) for Track 1 projects query, got:\n{projects_plan}"
        )


def test_concurrent_pooled_requests_never_leak_principals(client: TestClient) -> None:
    expected_by_user = {
        "user:alex": {
            SAM_SHARED_TASK_ID,
            ACME_LAUNCH_TASK_2_ID,
            ACME_BILLING_TASK_ID,
        },
        "user:maya": {SAM_SHARED_TASK_ID, ACME_LAUNCH_TASK_2_ID},
        "user:sam": {SAM_SHARED_TASK_ID},
        "user:jordan": {GLOBEX_TASK_ID},
    }

    def run_check(step: int) -> None:
        if step % 5 == 0:
            denied = client.patch(
                f"/api/tasks/{ACME_LAUNCH_TASK_2_ID}",
                headers=_as_user("user:maya"),
                json={"title": f"Denied attempt {step}"},
            )
            assert denied.status_code == 403
            return

        users = list(expected_by_user.keys())
        principal = users[step % len(users)]
        resp = client.get("/api/tasks", headers=_as_user(principal))
        assert resp.status_code == 200
        actual_ids = {row["id"] for row in resp.json()}
        assert actual_ids == expected_by_user[principal], (
            f"Principal leak detected for {principal}: got {actual_ids}"
        )

    with ThreadPoolExecutor(max_workers=8) as executor:
        futures = [executor.submit(run_check, i) for i in range(40)]
        for future in futures:
            future.result()


def test_debug_sql_headers_are_off_by_default_and_enabled_by_env(
    client: TestClient,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.delenv("AMBIT_DEBUG_SQL", raising=False)
    prod_resp = client.get("/api/projects", headers=_as_user("user:alex"))
    assert prod_resp.status_code == 200
    assert "x-ambit-sql" not in prod_resp.headers
    assert "x-ambit-tx" not in prod_resp.headers

    monkeypatch.setenv("AMBIT_DEBUG_SQL", "1")
    debug_resp = client.get("/api/projects", headers=_as_user("user:alex"))
    assert debug_resp.status_code == 200
    assert "ambit.visible" in debug_resp.headers["x-ambit-sql"]
    assert debug_resp.headers["x-ambit-tx"] == "STATELESS (AUTOCOMMIT)"
