# AmbitDB FastAPI + React Example (`v0.6.0` / Track 1 Stateless Backend Mode)

This example shows a **Python FastAPI** backend and **React** frontend running against AmbitDB (`pg_ambit 1.3`) in **Track 1 — Stateless Backend Mode** using plain `psycopg` (psycopg3) and `psycopg_pool`.

## What this example demonstrates

1. **One standard `DATABASE_URL` pool, zero RLS ceremony:** FastAPI connects with one normal `psycopg_pool.ConnectionPool` (`postgresql://postgres@db:5432/ambit_demo`). There are **zero** PostgreSQL Row-Level Security (`RLS`) policies on `app.organizations`, `app.projects`, or `app.tasks`, **zero** separate delegate logins, and **zero** per-transaction `ambit.set_principal()` calls — making connection-pool principal bleed structurally impossible.
2. **Normal `CREATE INDEX` + `ambit.index_table(...)`:** `backend/schema.sql` declares ordinary B-tree indexes (`CREATE INDEX ON app.tasks (created_at, id)`, `(status, created_at, id)`, etc.) and calls `ambit.index_table(...)`. `pg_ambit 1.3` automatically mirrors those B-tree indexes into single-copy **Subtree-Aware Sort+Bloom GiST indexes**.
3. **~1 ms sorted queries via `ambit.visible(...)` & `AmbitSubtreeIndexScan`:**
   ```python
   rows = conn.execute(
       """
       SELECT id, project_id, resource_id, title, status, completed_at, created_at
       FROM app.tasks
       WHERE status = %(status)s
         AND ambit.visible(resource_id, %(principal_id)s, 'task.read')
       ORDER BY created_at DESC, id DESC
       LIMIT %(limit)s
       """,
       {"status": "open", "principal_id": principal, "limit": 20},
   ).fetchall()
   ```
   `pg_ambit`'s C planner hook automatically intercepts `WHERE ambit.visible(...) ORDER BY ... LIMIT ...` and executes **`Custom Scan (AmbitSubtreeIndexScan)`** (verified via `EXPLAIN` in `backend/tests/test_api.py`).
4. **Automatic C-level group expansion & zero-webhook grant management:**
   - `ambit.allows(conn, principal_id, permission, resource_id)` and `ambit.visible(...)` expand `principal_id` and all active groups (`ambit.group_members`) in C once per statement (~50 µs).
   - `ambit.add_group_member(...)` and `ambit.grant_role(...)` automatically register missing principal/group IDs in `ambit.principals`, so external IdPs (Clerk, Auth0, Entra ID, Okta, SqlOS) work without user-sync webhooks.

## Demo personas

The React UI sends an `X-Demo-User` header as a local stand-in for authentication. In production, replace `get_demo_principal` in `backend/main.py` with JWT/OIDC verification returning the verified `sub` claim.

| Persona | Principal ID | Grant / Group Membership | Expected behavior |
| --- | --- | --- | --- |
| **Alex** | `user:alex` | Direct `org_admin` on `org:acme` | Sees Launch and Billing projects, sees all Acme tasks, can create, complete, rename, and manage grants/groups. |
| **Maya** | `user:maya` | Member of `grp:acme-launch-squad` (`project_member` on `project:acme-launch`) | Zero direct grants; inherits Launch access via group membership in C. Can complete Launch tasks (`200`), gets `403` when renaming or creating tasks. |
| **Sam** | `user:sam` | Direct `task_guest` on 1 task | Sees zero projects and only that single shared task (`Finalize launch blog post`). |
| **Jordan** | `user:jordan` | Direct `org_admin` on `org:globex` | Sees only Globex rows, zero Acme rows, and gets `404` on cross-org task IDs. |

## Quickstart with Docker Compose

Start AmbitDB `0.6.0`, the FastAPI backend, and the Vite React frontend with one command:

```bash
docker compose up --build
```

To test against a local AmbitDB image tag, set `AMBIT_IMAGE`:

```bash
AMBIT_IMAGE=ambitdb:v060 docker compose up --build
```

Open [http://localhost:5173](http://localhost:5173) in your browser. The API listens on [http://localhost:8000](http://localhost:8000) (`/health`).

## Running the `pytest` suite & frontend build

With AmbitDB `0.6.0` listening on `localhost:5432` (or override `ADMIN_SERVER_URL`):

```bash
cd examples/fastapi-react/backend
pip install -r requirements.txt
ADMIN_SERVER_URL="postgresql://postgres@localhost:5432/postgres" pytest -v
```

Build the React frontend:

```bash
cd examples/fastapi-react/frontend
npm ci
npm run build
```

## File layout

- `backend/ambit.py` — ~130-line stateless Track 1 helper wrapping `psycopg_pool.ConnectionPool` (`allows`, `allows_batch`, `grant_role`, `revoke_role`, `add_group_member`, `index_table`).
- `backend/schema.sql` — `org -> project -> task` resource hierarchy, normal B-tree indexes, `ambit.index_table(...)`, group memberships, and seed grants.
- `backend/main.py` — Stateless FastAPI routes using `ambit.visible(...)` and `ambit.allows(...)`.
- `backend/tests/test_api.py` — End-to-end integration tests verifying tenant isolation, group inheritance, dynamic grant/revoke, 40-thread pool concurrency, and `EXPLAIN` `AmbitSubtreeIndexScan` plans.
- `frontend/src/App.tsx` — Persona switcher, project/task board, and live Track 1 SQL drawer.
