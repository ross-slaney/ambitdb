"""High-level integration tests proving AmbitDB enforces row and column policies."""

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

from main import create_app  # noqa: E402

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
    netloc = f"{user}@{host}{port}"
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
    """Create a fresh test database, seed it from schema.sql, and yield a TestClient."""
    _recreate_and_seed_database()
    app = create_app(_conninfo_for("app_api", TEST_DB_NAME))
    with TestClient(app) as test_client:
        yield test_client


def test_alex_org_admin_sees_all_acme_rows_and_can_write(client: TestClient) -> None:
    projects_resp = client.get("/api/projects", headers=_as_user("user:alex"))
    assert projects_resp.status_code == 200
    assert [p["name"] for p in projects_resp.json()] == ["Billing", "Launch"]

    tasks_resp = client.get("/api/tasks", headers=_as_user("user:alex"))
    assert tasks_resp.status_code == 200
    task_ids = {t["id"] for t in tasks_resp.json()}
    assert task_ids == {
        SAM_SHARED_TASK_ID,
        ACME_LAUNCH_TASK_2_ID,
        ACME_BILLING_TASK_ID,
    }
    assert GLOBEX_TASK_ID not in task_ids

    create_resp = client.post(
        f"/api/projects/{ACME_LAUNCH_PROJECT_ID}/tasks",
        headers=_as_user("user:alex"),
        json={"title": "Verify launch checklist"},
    )
    assert create_resp.status_code == 201
    assert create_resp.json()["title"] == "Verify launch checklist"

    rename_resp = client.patch(
        f"/api/tasks/{ACME_LAUNCH_TASK_2_ID}",
        headers=_as_user("user:alex"),
        json={"title": "Publish updated pricing page"},
    )
    assert rename_resp.status_code == 200
    assert rename_resp.json()["title"] == "Publish updated pricing page"


def test_maya_can_complete_assigned_task_but_rename_raises_403(
    client: TestClient,
) -> None:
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

    rename_resp = client.patch(
        f"/api/tasks/{ACME_LAUNCH_TASK_2_ID}",
        headers=_as_user("user:maya"),
        json={"title": "Maya should not rename this"},
    )
    assert rename_resp.status_code == 403
    assert rename_resp.json()["detail"]["sqlstate"] == "42501"

    check_resp = client.get(
        f"/api/projects/{ACME_LAUNCH_PROJECT_ID}/tasks",
        headers=_as_user("user:maya"),
    )
    by_id = {t["id"]: t for t in check_resp.json()}
    assert by_id[ACME_LAUNCH_TASK_2_ID]["title"] == "Publish pricing page"


def test_sam_external_guest_sees_only_his_single_shared_task(
    client: TestClient,
) -> None:
    projects_resp = client.get("/api/projects", headers=_as_user("user:sam"))
    assert projects_resp.status_code == 200
    assert projects_resp.json() == []

    tasks_resp = client.get("/api/tasks", headers=_as_user("user:sam"))
    assert tasks_resp.status_code == 200
    assert [t["id"] for t in tasks_resp.json()] == [SAM_SHARED_TASK_ID]

    project_tasks_resp = client.get(
        f"/api/projects/{ACME_LAUNCH_PROJECT_ID}/tasks",
        headers=_as_user("user:sam"),
    )
    assert project_tasks_resp.status_code == 200
    assert [t["id"] for t in project_tasks_resp.json()] == [SAM_SHARED_TASK_ID]

    rename_resp = client.patch(
        f"/api/tasks/{SAM_SHARED_TASK_ID}",
        headers=_as_user("user:sam"),
        json={"title": "Guest rename attempt"},
    )
    assert rename_resp.status_code == 403
    assert rename_resp.json()["detail"]["sqlstate"] == "42501"


def test_jordan_other_org_sees_zero_acme_rows(client: TestClient) -> None:
    projects_resp = client.get("/api/projects", headers=_as_user("user:jordan"))
    assert projects_resp.status_code == 200
    assert [p["id"] for p in projects_resp.json()] == [GLOBEX_MIGRATION_PROJECT_ID]

    tasks_resp = client.get("/api/tasks", headers=_as_user("user:jordan"))
    assert tasks_resp.status_code == 200
    assert [t["id"] for t in tasks_resp.json()] == [GLOBEX_TASK_ID]

    acme_tasks_resp = client.get(
        f"/api/projects/{ACME_LAUNCH_PROJECT_ID}/tasks",
        headers=_as_user("user:jordan"),
    )
    assert acme_tasks_resp.status_code == 200
    assert acme_tasks_resp.json() == []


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


def test_direct_psql_roles_enforce_same_policy_without_app_layer(
    client: TestClient,
) -> None:
    """Direct psql roles enforce Acme read-only scope even outside FastAPI."""
    _ = client  # ensures test DB is freshly seeded
    for pg_role in ("support_ro", "auditor_direct"):
        with psycopg.connect(_conninfo_for(pg_role, TEST_DB_NAME)) as conn:
            rows = conn.execute("SELECT id FROM app.tasks ORDER BY id").fetchall()
            task_ids = {str(row[0]) for row in rows}
            assert task_ids == {
                SAM_SHARED_TASK_ID,
                ACME_LAUNCH_TASK_2_ID,
                ACME_BILLING_TASK_ID,
            }

            with pytest.raises(psycopg.errors.InsufficientPrivilege) as exc_info:
                conn.execute(
                    "UPDATE app.tasks SET title = 'Blocked direct edit' WHERE id = %s",
                    (ACME_LAUNCH_TASK_2_ID,),
                )
            assert exc_info.value.sqlstate == "42501"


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
    assert "FROM app.projects" in debug_resp.headers["x-ambit-sql"]
    assert debug_resp.headers["x-ambit-tx"] == "BEGIN READ ONLY"
