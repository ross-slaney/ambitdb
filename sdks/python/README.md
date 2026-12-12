# `ambitdb` (`0.7.0`)

Thin, typed Python client for **AmbitDB** (`pg_ambit 1.3+`) supporting both synchronous (`psycopg.Connection` / `ConnectionPool`) and asynchronous (`psycopg.AsyncConnection` / `AsyncConnectionPool`) `psycopg` v3 drivers with zero runtime bloat.

## Track 1: Stateless Backend Mode (1 Normal `psycopg` Pool, Zero RLS Ceremony)

```python
import ambitdb as ambit
from fastapi import FastAPI, HTTPException

# 1. Permission check & graph mutation (principal_id can be user, group, service, or agent)
if not await ambit.allows(pool, principal_id, "project.manage", project_res_id):
    raise HTTPException(status_code=403, detail="Forbidden")

await ambit.add_group_member(pool, "grp::squad_ops", target_principal_id)
await ambit.grant_role(pool, "grp::squad_ops", "task_assignee", task_res_id)

# 2. Stateless ~1 ms authorized sorted query via AmbitSubtreeIndexScan
async with pool.connection() as conn:
    cur = await conn.execute(
        """
        SELECT id, project_id, title, status, created_at
        FROM app.tasks
        WHERE status = 'open'
          AND ambit.visible(resource_id, %(principal_id)s, 'task.view')
        ORDER BY created_at DESC, id DESC
        LIMIT 21
        """,
        {"principal_id": principal_id},
    )
    rows = await cur.fetchall()

page = ambit.slice_keyset_page(rows, 20, lambda r: {"created_at": str(r[4]), "id": r[0]})
```

## Track 2: Per-Principal Scoped Logins & `as_principal` Transactions

```python
# Mint a revocable per-user / per-agent PostgreSQL login capped to a subtree:
login = await ambit.create_principal_login(
    pool,
    "usr_alice",
    scope_resource_id="org::acme",
    read_only=True,
)
scoped_url = login.build_connection_string(DATABASE_URL)

# Or run a connection-bound delegate transaction:
async with ambit.as_principal(delegate_pool, "usr_alice", read_only=True) as conn:
    cur = await conn.execute("SELECT id, title FROM app.tasks ORDER BY created_at DESC LIMIT 20")
    rows = await cur.fetchall()
```

## License

Apache-2.0
