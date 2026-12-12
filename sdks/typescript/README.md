# `@ambitdb/client` (`0.7.0`)

Thin, zero-dependency TypeScript/JavaScript client for **AmbitDB** (`pg_ambit 1.3+`), compatible with `node-postgres` (`pg.Pool`, `pg.PoolClient`, `pg.Client`) and any `{ query(text, values) }` driver.

## Track 1: Stateless Backend Mode (1 Normal Connection Pool, Zero RLS Ceremony)

```ts
import { Pool } from "pg";
import {
  allows,
  addGroupMember,
  grantRole,
  indexTable,
  visibleSql,
  decodeCursor,
  sliceKeysetPage,
} from "@ambitdb/client";

const pool = new Pool({ connectionString: process.env.DATABASE_URL });

// 1. One-time table indexing (mirrors normal B-tree indexes into Subtree-Aware Sort+Bloom indexes)
await indexTable(pool, "app.tasks", {
  resourceColumn: "resource_id",
  resourceType: "task",
});

// 2. Point check & graph mutation (auto-creates principals; resolves active groups in C)
if (!(await allows(pool, callerId, "project.manage", projectResId))) {
  throw new Error("Forbidden");
}

await addGroupMember(pool, "grp::squad_ops", targetUserId);
await grantRole(pool, "grp::squad_ops", "task_assignee", taskResId);

// 3. ~1 ms authorized sorted keyset pagination via AmbitSubtreeIndexScan
type TaskCursor = { createdAt: string; id: string };
const cur = cursor ? decodeCursor<TaskCursor>(cursor) : null;
const pageSize = 20;

const { rows } = await pool.query<{ id: string; title: string; created_at: string }>(
  `SELECT id, title, created_at
   FROM app.tasks
   WHERE status = 'open'
     AND ${visibleSql("resource_id", 1, 2)}
     AND ($3::timestamptz IS NULL OR (created_at, id) < ($3::timestamptz, $4::text))
   ORDER BY created_at DESC, id DESC
   LIMIT $5`,
  [callerId, "task.view", cur?.createdAt ?? null, cur?.id ?? null, pageSize + 1],
);

const page = sliceKeysetPage(rows, pageSize, (last) => ({
  createdAt: last.created_at,
  id: last.id,
}));
```

## Track 2: Per-Principal Scoped Postgres Logins

```ts
import { createPrincipalLogin, revokePrincipalLogin } from "@ambitdb/client";

const login = await createPrincipalLogin(pool, "usr_alice", {
  scopeResourceId: "org::acme",
  readOnly: true,
});

const scopedUrl = login.buildConnectionString(process.env.DATABASE_URL!);
// Hand `scopedUrl` to an AI agent, BI tool, or customer integration!
```

## License

Apache-2.0
