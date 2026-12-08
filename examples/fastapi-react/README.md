# AmbitDB FastAPI and React Example

This example shows how to run a Python FastAPI backend and a React frontend against AmbitDB using plain `psycopg` (psycopg3) and PostgreSQL. There is no custom Python SDK or external package registry required.

## What this example demonstrates

1. **Standard PostgreSQL roles work as expected.** The FastAPI server connects through a pooled delegate role named `app_api`. Operators can also connect directly with `psql` using `support_ro` or `auditor_direct`, which bind to fixed principals inside PostgreSQL and enforce the same policies without going through FastAPI.
2. **One connection pool safely serves every user.** The helper in `backend/ambit.py` wraps a single `psycopg_pool.ConnectionPool`. Each request opens a transaction (`BEGIN READ ONLY` or `BEGIN`), calls `SELECT ambit.set_principal(%s)`, runs plain SQL, and commits or rolls back before returning the connection to the pool.
3. **Route handlers contain plain SQL without tenant filters.** Every handler in `backend/main.py` queries `app.projects` or `app.tasks` directly with no `WHERE org_id = ...` clauses and no application-level role checks.
4. **Row and column permissions live in the database.** The `task.complete` permission lets team members update `status` and `completed_at`, while renaming `title` requires `project.write`. When PostgreSQL rejects an unauthorized update with SQLSTATE `42501`, FastAPI returns HTTP `403`.
5. **Four demo personas make every boundary visible immediately.** You can switch personas in the React UI and inspect the exact SQL executed for each request in the SQL drawer.

## How routes map to database policies

FastAPI connects to PostgreSQL as one pooled `delegate` role (`app_api`). Every request runs inside a transaction that calls `SELECT ambit.set_principal($1)` and executes plain SQL against `app.projects` and `app.tasks` with no tenant filters or role checks in Python.

| FastAPI route | SQL verb & columns | Database policy (`backend/schema.sql`) |
| --- | --- | --- |
| `GET /api/projects` | `SELECT` on `app.projects` | `select_permission => 'project.read'` |
| `GET /api/tasks`, `GET /api/projects/{id}/tasks` | `SELECT` on `app.tasks` | `select_permission => 'task.read'` |
| `POST /api/projects/{id}/tasks` | `INSERT` on `app.tasks` | `insert_permission => 'task.create'` |
| `PATCH /api/tasks/{id}/complete` | `UPDATE status, completed_at` | Column policy `'task.complete'` |
| `PATCH /api/tasks/{id}` | `UPDATE title` | Column policy `'project.write'` |

The policy declarations in `backend/schema.sql` enforce those rules directly inside PostgreSQL:

```sql
SELECT ambit.protect_table(
    p_table                     => 'app.tasks'::regclass,
    p_resource_type             => 'task',
    p_select_permission         => 'task.read',
    p_insert_permission         => 'task.create',
    p_delete_permission         => 'task.delete',
    p_update_default_permission => NULL,
    p_resource_column           => 'resource_id',
    p_owns_resource             => true,
    p_parent_column             => 'project_id',
    p_parent_table              => 'app.projects'::regclass
);

SELECT ambit.set_column_policy('app.tasks'::regclass, 'id',           'immutable');
SELECT ambit.set_column_policy('app.tasks'::regclass, 'resource_id',  'immutable');
SELECT ambit.set_column_policy('app.tasks'::regclass, 'created_at',   'immutable');
SELECT ambit.set_column_policy('app.tasks'::regclass, 'project_id',   'permission', 'project.write');
SELECT ambit.set_column_policy('app.tasks'::regclass, 'title',        'permission', 'project.write');
SELECT ambit.set_column_policy('app.tasks'::regclass, 'status',       'permission', 'task.complete');
SELECT ambit.set_column_policy('app.tasks'::regclass, 'completed_at', 'permission', 'task.complete');
```

Set `AMBIT_DEBUG_SQL=1` (enabled in local `docker-compose.yml`, off by default in production) to emit `X-Ambit-Principal`, `X-Ambit-Tx`, and `X-Ambit-SQL` response headers for the React UI drawer.

## Demo personas

The frontend sends an `X-Demo-User` header as a local stand-in for authentication. In a real application, replace `get_demo_principal` in `backend/main.py` with OIDC or JWT verification that returns the verified subject identifier.

| Persona | Principal ID | Scope and expected behavior |
| --- | --- | --- |
| Alex | `user:alex` | Org Admin for Acme Corp. Sees Launch and Billing projects, sees all Acme tasks, and can create, complete, and rename tasks. |
| Maya | `user:maya` | Team Member on Acme Launch. Sees only the Launch project, can complete Launch tasks (`200`), and gets HTTP `403` (SQLSTATE `42501`) when trying to rename a task. |
| Sam | `user:sam` | External Guest shared on one task (`Finalize launch blog post`). Sees zero projects and only that single task. |
| Jordan | `user:jordan` | Org Admin for Globex. Sees only Globex data and zero Acme rows. |

## Quickstart with Docker Compose

Start AmbitDB, the FastAPI backend, and the Vite React frontend with one command.

```bash
docker compose up --build
```

If you built a local `ambitdb:dev` image from this repository, pass it with `AMBITDB_IMAGE`.

```bash
AMBITDB_IMAGE=ambitdb:dev docker compose up --build
```

Open [http://localhost:5173](http://localhost:5173) in your browser. The API listens on [http://localhost:8000](http://localhost:8000) with a health check at `/health`.

Local Docker Compose configures PostgreSQL with `POSTGRES_HOST_AUTH_METHOD=trust` so the example avoids committing passwords. Production deployments should use SCRAM-SHA-256 authentication, TLS, and a secret manager.

## Try direct `psql` access

While the database container is running, connect directly as `support_ro` or `auditor_direct` without touching FastAPI.

```bash
docker compose exec db psql -U support_ro -d ambit_demo -c "SELECT id, title, status FROM app.tasks;"
docker compose exec db psql -U auditor_direct -d ambit_demo -c "UPDATE app.tasks SET title = 'Blocked';"
```

PostgreSQL returns only Acme rows to both roles and rejects the `UPDATE` with SQLSTATE `42501`.

## Local development without Docker for app services

Install backend dependencies into a virtual environment and start FastAPI against a running AmbitDB instance.

```bash
cd backend
python3 -m venv .venv
source .venv/bin/activate
pip install -r requirements.txt
psql -U postgres -h localhost -d ambit_demo -f schema.sql
uvicorn main:app --reload --port 8000
```

In a second terminal, install frontend dependencies and start Vite.

```bash
cd frontend
npm install
npm run dev
```

## Running the pytest suite

With AmbitDB running on `localhost:5432`, run the integration tests from `backend/`.

```bash
cd backend
pytest -v
```

The test suite creates a clean `ambit_fastapi_test` database, applies `schema.sql`, verifies Alex, Maya, Sam, and Jordan through the HTTP API, runs 40 concurrent pooled requests across all four principals (including rejected writes that roll back), and verifies direct `psql` connections for `support_ro` and `auditor_direct`.

## File layout

- `backend/ambit.py` holds the ~60-line `AmbitPool` helper wrapping `psycopg_pool.ConnectionPool`.
- `backend/schema.sql` defines `app.organizations`, `app.projects`, `app.tasks`, AmbitDB row and column policies, database roles, and seed data.
- `backend/main.py` defines the FastAPI routes and maps PostgreSQL `42501` errors to HTTP `403`.
- `backend/tests/test_api.py` runs end-to-end policy and connection-pool isolation tests.
- `frontend/src/App.tsx` renders the persona switcher, project and task board, inline complete and rename actions, and the executed SQL drawer.
