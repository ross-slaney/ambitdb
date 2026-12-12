# AmbitDB (`v0.7.0`)

**AmbitDB** is PostgreSQL 17 with native hierarchical fine-grained authorization (**`pg_ambit 1.3`**, written in C11) compiled in and preloaded.

You run AmbitDB **as your application's primary PostgreSQL database**—not as an external authorization sidecar. Your domain tables (`organizations`, `projects`, `tasks`, `products`, `pgvector` embeddings) and your hierarchical permission graph (`ambit.*`) live in the exact same PostgreSQL database, commit in the exact same ACID transactions, and share single-copy **Subtree-Aware Sort+Bloom indexes** that return authorized, sorted pages from 1,000,000+ rows in **~1 ms**.

- **100% authentication-provider agnostic:** AmbitDB handles *authorization* (`AuthZ`), not login screens or password storage. Pass verified subject IDs from **Auth0, Clerk, Microsoft Entra ID, WorkOS, Okta, ASP.NET Core Identity, custom OIDC/JWTs, or SqlOS** (when pairing with SqlOS for OAuth/SSO/SCIM AuthN, set `options.Fga.Enabled = false` in SqlOS and let AmbitDB power all hierarchical AuthZ and ~1 ms sorted queries).
- **Zero shadow tables, zero synthetic index explosion:** Declare standard SQL `CREATE INDEX` (or EF Core `HasIndex(...)`) on your tables. `pg_ambit` automatically mirrors them into single-copy Subtree-Aware Sort+Bloom GiST indexes (`146.8 MB` at 1M rows vs. `706 MB` for ancestor shadow projections) and keeps them synced across future `CREATE INDEX` / `DROP INDEX` migrations via a DDL `EventTrigger`.
- **Plain, unmodified SQL:** Developers and ORMs write normal `ORDER BY ... LIMIT P` queries—zero custom GiST operators (`@>` / `<->`) in application code. `pg_ambit`'s C planner hook (`CustomScan` `AmbitSubtreeIndexScan`) intercepts authorized sorted queries automatically.

---

## One Engine, Two Clean Product Tracks

AmbitDB's C engine (`64`-bit Euler tour interval algebra + `64`-byte composite `ambit_ckey_ops` Sort+Bloom GiST indexes) powers two distinct workflows—without forcing backend engineering teams through Row-Level Security ceremony:

| Capability | **Track 1: Stateless Backend Mode** *(Default for App Servers)* | **Track 2: Scoped Connections & Backendless Mode** *(Opt-In)* |
| :--- | :--- | :--- |
| **Best for** | `.NET 10`, Python, TypeScript, and Go backends | Per-user/agent Postgres connection strings, BI tools, Stock PostgREST, MCP & ChatGPT Actions |
| **Database connection** | **1 standard `CONNECTION_STRING`** (normal connection pool) | Per-principal login (`ambit.create_principal_login`) or pooled `delegate` role (`ambit.set_principal`) |
| **RLS / session state** | **Zero RLS**, zero `set_principal`, pool-bleed impossible | Mandatory `FORCE ROW LEVEL SECURITY` + verb, column, and action guards |
| **Table setup** | `ambit.index_table(...)` / EF Core `HasAmbitResource(...)` + normal `CREATE INDEX` | `ambit.protect_table(...)` + normal `CREATE INDEX` |
| **Sorted list query** | `WHERE ambit.visible(resource_id, @principalId, @perm) ORDER BY ... LIMIT P` | `SELECT ... ORDER BY ... LIMIT P` (filter auto-injected by RLS) |
| **Planner execution** | `Custom Scan (AmbitSubtreeIndexScan)` (~1–2 ms at 1M rows) | `Custom Scan (AmbitSubtreeIndexScan)` (~0.5–1.2 ms at 1M rows) |

> **Composable on the same database:** Because both tracks share one `ambit.*` graph and the same auto-mirrored Sort+Bloom indexes, you can run your SaaS backend in **Track 1** while minting read-only **Track 2** per-customer or per-agent PostgreSQL connection strings on the exact same database.

---

## Quick Start

```bash
# Pull or build AmbitDB locally (PostgreSQL 17 + pg_ambit 1.3 preloaded)
docker pull ghcr.io/ross-slaney/ambitdb:0.7.0
docker run -d --name ambitdb \
  -e POSTGRES_PASSWORD=postgres \
  -p 5432:5432 \
  ghcr.io/ross-slaney/ambitdb:0.7.0
```

Every cluster initializes an `ambit_template` database with `pg_ambit` pre-installed so test suites can spin up isolated databases in `<300 ms` via `CREATE DATABASE app_test TEMPLATE ambit_template`.

---

## Track 1 — Stateless Backend Mode *(Default for `.NET`, Python, TypeScript & Go)*

In Track 1, your backend connects with **one normal `CONNECTION_STRING`**. Every subject in `ambit.principals` (`user`, `group`, `service`, or `agent`, with optional `expires_at`) is referenced by `principalId`:

- **Automatic group expansion in C (~50 µs, 1 round-trip):** Passing `principalId` to `ambit.visible(...)` or `ambit.allows(...)` expands `principalId` + all active nested groups in `ambit.group_members`, unions active time-valid grants (`valid_from` / `valid_until`), and subtracts deactivated resource subtrees (`is_active = false`) inside C before driving `AmbitSubtreeIndexScan`.
- **Zero IdP user-sync webhooks:** `ambit.grant_role` and `ambit.add_group_member` automatically ensure referenced principal and group rows exist (`ON CONFLICT DO NOTHING`), so you can pass Auth0 / Clerk / Entra subject IDs directly on first grant.

### `.NET 10` & Entity Framework Core (`AmbitDb.EntityFrameworkCore` `0.7.0`)

```csharp
using AmbitDb.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

// 1. Implement IAmbitResourceEntity — EF Core SaveChangesAsync automatically syncs Added,
//    Modified (rename / reparenting Euler rebalance!), and Deleted resources in topological order!
public sealed class Checklist : IAmbitResourceEntity
{
    public string Id { get; set; } = string.Empty;
    public string OrganizationId { get; set; } = string.Empty;
    public string ResourceId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public ChecklistStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public string ResourceType => "checklist";
    public string? ParentResourceId => $"org::{OrganizationId}";
    public string ResourceName => Title;
}

// 2. Standard Npgsql pool — works identically with Auth0, Clerk, Entra ID, or SqlOS (options.Fga.Enabled = false)
builder.Services.AddDbContext<AppDbContext>(db =>
    db.UseNpgsql(connectionString).UseAmbitDb());

// 3. Declare ordinary EF Core indexes + mark entity as an Ambit resource table
protected override void OnModelCreating(ModelBuilder model)
{
    model.AddAmbitCatalog();

    model.Entity<Checklist>(c =>
    {
        c.HasIndex(x => new { x.Status, x.CreatedAt, x.Id }).IsDescending(true, true, true);
        c.HasAmbitResource(x => x.ResourceId, resourceType: "checklist", allowedParents: ["org"]);
    });
}

// 4. Fluent idempotent startup seeding (resource types, typed permissions, roles, root resource, & indexes)
await db.SeedAmbitAsync(seed =>
{
    seed.ResourceType("root").ResourceType("org", ["root"]).ResourceType("checklist", ["org"]);
    seed.Permission("CHECKLIST_VIEW", resourceType: "checklist")
        .Permission("CHECKLIST_ASSIGN", resourceType: "checklist");
    seed.Role("checklist_assignee", "Checklist Assignee").Can("CHECKLIST_VIEW");
    seed.EnsureRootResource("root", "root", "Global Root");
});

// 5. Stateless point checks, capability checks, rich access traces & atomic SaveChangesAsync staging
if (!await db.AllowsAsync(caller.PrincipalId, "CHECKLIST_ASSIGN", checklist.ResourceId, ct))
{
    var trace = await db.TraceAccessAsync(caller.PrincipalId, "CHECKLIST_ASSIGN", checklist.ResourceId, ct);
    // trace.DenialReason, trace.EffectiveGroups, trace.AncestorChain, trace.MatchingGrants
    return Results.Forbid();
}

db.AddGroupMember("grp::squad_kitchen", assigneeId);
var staged = db.GrantRole("grp::squad_kitchen", checklist.ResourceId, "checklist_assignee");
staged.ValidUntil = DateTimeOffset.UtcNow.AddDays(30);
await db.SaveChangesAsync(ct); // Commits domain entities + resource tree + grants in one ACID transaction

// 6. ~1 ms authorized sorted keyset pagination via AmbitSubtreeIndexScan
var page = await db.Checklists
    .AsNoTracking()
    .Where(x => x.Status == ChecklistStatus.InProgress)
    .OrderByDescending(x => x.CreatedAt)
    .ThenByDescending(x => x.Id)
    .ToAmbitPageAsync(caller.PrincipalId, "CHECKLIST_VIEW", pageSize: 20, cursor, ct);

// 7. Mount the embedded zero-CDN, CSP-nonce /ambit console (Development-only by default; iframe-ready)
app.MapAmbitDashboard<AppDbContext>("/ambit", opts =>
{
    opts.Title = "AmbitDB Security Console";
    opts.FrameAncestors = "'self'";
    opts.AuthorizationCallback = async http =>
        http.User.Identity?.IsAuthenticated == true &&
        await http.RequestServices.GetRequiredService<AppDbContext>()
            .HasCapabilityAsync(http.User.FindFirst("sub")!.Value, "ADMIN_ACCESS", "root", http.RequestAborted);
});
```

### Python (`sdks/python` — `ambitdb` `0.7.0` for `psycopg` v3)

```python
import ambitdb as ambit
from fastapi import HTTPException

# One-time setup: mirror normal B-tree indexes on app.tasks without enabling RLS
await ambit.index_table(pool, "app.tasks", resource_column="resource_id", resource_type="task")

# 1. Stateless permission check & grant/group mutation (zero IdP user-sync webhooks required)
if not await ambit.allows(pool, principal_id, "project.manage", project_res_id):
    raise HTTPException(status_code=403, detail="Forbidden")

await ambit.add_group_member(pool, "grp::squad_ops", target_principal_id)
await ambit.grant_role(pool, "grp::squad_ops", "task_assignee", task_res_id)

# 2. Stateless authorized sorted query — resolves principal + active groups in C (~1 ms)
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

### TypeScript (`sdks/typescript` — `@ambitdb/client` `0.7.0` for `node-postgres`)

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

// 1. Mirror normal CREATE INDEX definitions on app.tasks into Sort+Bloom GiST indexes
await indexTable(pool, "app.tasks", { resourceColumn: "resource_id", resourceType: "task" });

// 2. Stateless permission check & role assignment
if (!(await allows(pool, callerId, "project.manage", projectResId))) {
  throw new Error("Forbidden");
}
await addGroupMember(pool, "grp::squad_ops", targetUserId);
await grantRole(pool, "grp::squad_ops", "task_assignee", taskResId);

// 3. ~1 ms authorized sorted keyset page via AmbitSubtreeIndexScan
const cur = cursor ? decodeCursor<{ createdAt: string; id: string }>(cursor) : null;
const { rows } = await pool.query<{ id: string; title: string; created_at: string }>(
  `SELECT id, title, created_at
   FROM app.tasks
   WHERE status = 'open'
     AND ${visibleSql("resource_id", 1, 2)}
     AND ($3::timestamptz IS NULL OR (created_at, id) < ($3::timestamptz, $4::text))
   ORDER BY created_at DESC, id DESC
   LIMIT $5`,
  [callerId, "task.view", cur?.createdAt ?? null, cur?.id ?? null, 21],
);

const page = sliceKeysetPage(rows, 20, (last) => ({ createdAt: last.created_at, id: last.id }));
```

---

## Track 2 — Opt-In Scoped Connections & Backendless Apps

When untrusted callers connect directly to PostgreSQL—such as AI analyst/coding agents, customer BI tools (Metabase, DataGrip), or zero-backend frontends over **Stock PostgREST + OIDC**—call `ambit.protect_table(...)`. It builds the exact same auto-mirrored Sort+Bloom GiST indexes as `ambit.index_table`, plus enables `FORCE ROW LEVEL SECURITY` and per-verb/per-column triggers.

### Track 2A: Per-Principal PostgreSQL Connection Strings

Mint a revocable PostgreSQL login pinned 1-to-1 to any principal in `ambit.principals` (optionally capped to a subtree ceiling such as one customer organization or store):

```sql
-- 1. Enable mandatory FORCE RLS + automatic B-tree index mirroring on app.tasks
SELECT ambit.protect_table(
    p_table             => 'app.tasks'::regclass,
    p_resource_type     => 'task',
    p_select_permission => 'task.view',
    p_insert_permission => 'task.create'
);

-- 2. Mint a dedicated, read-only Postgres login for 'usr_alice' capped to 'org::acme'
SELECT * FROM ambit.create_principal_login(
    p_principal_id      => 'usr_alice',
    p_scope_resource_id => 'org::acme',
    p_read_only         => true
);
-- Returns (pg_role, password, principal_id, scope_resource_id) for:
--   postgres://ambit_p_usr_alice_...:...@db.example.com:5432/app

-- 3. When Alice (or an AI agent) connects and runs plain, unmodified SQL:
SELECT id, title, created_at
FROM app.tasks
ORDER BY created_at DESC, id DESC
LIMIT 20;
-- pg_ambit enforces (Grants(usr_alice) ∩ org::acme) \ Deactivated and accelerates
-- the query in ~0.75 ms via Custom Scan (AmbitSubtreeIndexScan).
```

Revoke access at any time with `SELECT ambit.revoke_principal_login('usr_alice');`.

### Track 2B: Zero-Backend PostgREST + OIDC + MCP / ChatGPT Actions

For backendless apps and AI app builders (Claude/Cursor via MCP or ChatGPT Actions via OpenAPI):

1. Protect tables and sensitive columns (`ambit.protect_table`, `ambit.set_column_policy`, `ambit.register_action`).
2. Expose safe RPC wrappers (`run_action`, `can_batch`) to Stock PostgREST with `SELECT ambit.enable_postgrest('public');` and `db-pre-request = "ambit.postgrest_pre_request"`.
3. Active delegate identity is stored in **backend C process memory** (never in a forgeable SQL `SET` GUC) and cleared unconditionally on `COMMIT` / `ROLLBACK`.

See [`examples/todo-react`](examples/todo-react) for a complete zero-backend React + Stock PostgREST + OIDC application.

---

## 1,000,000-Row Plain-SQL Benchmark (`pg_ambit 1.3` vs. Native PostgreSQL RLS)

Measured on PostgreSQL 17.12 (`ambitdb:v060`, Apple M1 Max, `shared_buffers=512MB`) over a 6-level hierarchy of **`1,010,556` resources** (`1` root → `5` divisions → `50` chains → `500` regions → `10,000` stores → `1,000,000` products). Every query executes **plain unmodified SQL** (`ORDER BY price ASC, id ASC LIMIT 20`), asserts `Custom Scan (AmbitSubtreeIndexScan)` in `EXPLAIN`, and verifies 100% exact row equality against ground truth (full multi-axis snapshot: [`benchmarks/snapshots/04_two_track_v060.json`](benchmarks/snapshots/04_two_track_v060.json); summary: [`benchmarks/RESULTS.md`](benchmarks/RESULTS.md)).

| Caller / Tree Position | Visible Rows | Track 1 Stateless (ms) | Track 2 `FORCE RLS` (ms) | Plain Postgres RLS (ms) | Native SQL RLS (ms) | Ancestor Shadow Projections (ms) |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: |
| **Administrator** (broad root, 100%) | 1,000,000 | **1.53** | **0.54** | 1.08 | 1,493.54 | 14.0 |
| **Region manager** (group-inherited, 0.2%) | 2,000 | **1.51** | **0.65** | 70.01 | 1,664.79 | 18.6 |
| **Uniform store manager** (0.01%) | 100 | **1.50** | **0.68** | 1,283.69 | 1,213.14 | 22.6 |
| **Far-end mid-tree store** (`store:5000`, far tail) | 100 | **2.20** | **1.21** | 6,797.00 | 2,050.73 | — |
| **Far-end store** (`store:200`, far tail) | 100 | **2.10** | **1.09** | 6,750.56 | 2,131.19 | — |
| **Far-end tail chain** (`chain:50`, 20k rows at far tail) | 20,000 | **1.54** | **0.55** | 6,675.47 | 2,061.57 | 16.4 |
| **Sparse single product leaf** (`1` row) | 1 | **2.11** | **1.19** | — | 2,046.71 | — |
| **Deactivated subtree** (`0` rows, Bloom pruned) | 0 | **0.79** | **0.49** | — | 1,705.33 | — |
| **Per-principal DB login** (`create_principal_login`) | 100 | — | **0.75** | — | — | — |
| **Deep keyset cursor** (page 100, `P = 20`) | 2,000 | **1.77** | **0.70** | — | — | — |

- **Single-copy storage & fast builds:** One auto-mirrored `(price, id)` Sort+Bloom GiST index occupies **`146.8 MB`** (**4.8x smaller** than a `706 MB` 6-level ancestor shadow projection table) and builds via sorted bottom-up `REINDEX` in **`4.03 s`** (**13.6x faster** than `55 s` projection population).
- **Instant `$O(1)$` subtree deactivation:** Closing a store or suspending an organization updates **1 row** in `ambit.resources` (`is_active = false`) and rewrites **zero** application rows.

---

## Built-In `ambit.*` Catalog & SQL Reference

### Core Catalog Tables

| Table | Purpose |
| :--- | :--- |
| `ambit.principals` | Subjects (`user`, `group`, `service`, `agent`) with `is_active` and optional `expires_at timestamptz` |
| `ambit.group_members` | Directed group memberships (`(group_id, member_id)`), traversed transitively in C |
| `ambit.resource_types` | Hierarchy schema (`id`, `allowed_parents text[]`) |
| `ambit.resources` | Resource tree nodes (`id`, `parent_id`, `resource_type`, `is_active`, sparse 62-bit Euler `tin`/`tout`) |
| `ambit.roles` / `ambit.permissions` / `ambit.role_permissions` | Named roles mapped to permission keys |
| `ambit.grants` | Role assignments (`subject_id`, `role_id`, `resource_id`, optional `valid_from` / `valid_until`) |
| `ambit.db_roles` | PostgreSQL role bindings (`admin`, `direct` per-principal logins, and `delegate` pools) |
| `ambit.table_policies` / `ambit.column_policies` / `ambit.actions` | Track 2 declarative `FORCE RLS`, per-column write rules, and audited actions |

### Key SQL Functions (`pg_ambit 1.3`)

| Function | Track | Description |
| :--- | :---: | :--- |
| `ambit.index_table(table, resource_column, ...)` | **Track 1** | Auto-mirrors normal B-tree indexes on `table` into Sort+Bloom GiST indexes (zero RLS) |
| `ambit.visible(resource_id, principal_id, perm)` | **Track 1** | Stateless `STABLE LEAKPROOF` C predicate (also accepts `text[]` principals); drives `AmbitSubtreeIndexScan` |
| `ambit.allows(principal_id, perm, resource_id)` | **Track 1** | Stateless point authorization check in C (`ambit.allows_batch` for `(perm × resource)` matrices) |
| `ambit.grant_role` / `ambit.revoke_role` / `ambit.revoke_grants` | **Both** | Stateless grant management (auto-upserts missing principal rows for zero-webhook IdP integration) |
| `ambit.add_group_member` / `ambit.remove_group_member` | **Both** | Group/squad membership management (auto-upserts group & member principal rows) |
| `ambit.upsert_principal` / `ambit.define_role` / `ambit.ensure_resource` / `ambit.move_resource` / `ambit.set_resource_active` | **Both** | Declarative principal, role, and Euler hierarchy lifecycle helpers |
| `ambit.protect_table(table, resource_type, select_perm, ...)` | **Track 2** | Enables `FORCE ROW LEVEL SECURITY`, verb/column triggers, and auto-mirrored Sort+Bloom GiST indexes |
| `ambit.create_principal_login(principal_id, ...)` / `ambit.revoke_principal_login` | **Track 2** | Mints or revokes a `NOSUPERUSER NOBYPASSRLS` Postgres login pinned to a principal & optional scope ceiling |
| `ambit.set_principal(principal_id)` / `ambit.enable_postgrest(schema)` | **Track 2** | Binds unforgeable C-memory transaction identity for `delegate` pools and Stock PostgREST |

---

## Repository Layout & Running Tests

- [`pg_ambit/`](pg_ambit) — PostgreSQL 17 C11 extension (`pg_ambit 1.3`), live `1.0 → 1.3` upgrade scripts, and security/planner test suite ([`pg_ambit/tests/run_tests.sh`](pg_ambit/tests/run_tests.sh)).
- [`sdks/dotnet/AmbitDb.EntityFrameworkCore/`](sdks/dotnet/AmbitDb.EntityFrameworkCore) — `.NET 10` EF Core `0.7.0` package (`IAmbitResourceEntity`, `SeedAmbitAsync`, `TraceAccessAsync`, `HasCapabilityAsync`, `UpsertRoleAsync`, `MapAmbitDashboard`, `ToAmbitPageAsync`, `CreatePrincipalLoginAsync`).
- [`sdks/python/`](sdks/python) — Python `ambitdb` `0.7.0` client for `psycopg` v3 (sync & async pools).
- [`sdks/typescript/`](sdks/typescript) — TypeScript `@ambitdb/client` `0.7.0` package for `node-postgres` (`pg`).
- [`examples/retail-dotnet/`](examples/retail-dotnet) — `.NET 10` Minimal API showcasing Track 1 stateless backend queries + Track 2A per-principal Postgres connection strings.
- [`examples/fastapi-react/`](examples/fastapi-react) — Python FastAPI + React application in Track 1 stateless mode.
- [`examples/todo-react/`](examples/todo-react) — Zero-backend React + Stock PostgREST + OIDC application in Track 2B mode.
- [`benchmarks/`](benchmarks) — Deterministic multi-axis Big-O benchmark suite ([`benchmarks/suite.py`](benchmarks/suite.py)) and snapshots.
- [`paper/`](paper) — IEEE technical paper and vector figure generator ([`paper/subtree-gist-rls-2026.pdf`](paper/subtree-gist-rls-2026.pdf)).

```bash
# 1. Run pg_ambit 1.3 C extension security, planner & upgrade tests
AMBIT_IMAGE=ambitdb:v070 bash pg_ambit/tests/run_tests.sh

# 2. Run multi-axis plain-SQL benchmark suite (quick or full 1M mode)
AMBIT_IMAGE=ambitdb:v070 bash benchmarks/run_suite.sh --mode quick --label dev --out /tmp/bench.json
```

---

## License

Copyright © 2026 **Genius Technology, Inc.**

- **AmbitDB Server & `pg_ambit` C Extension (`pg_ambit/`, `docker/`, `Dockerfile`, `benchmarks/`):** Dual-licensed under the **GNU Affero General Public License v3.0 (`AGPL-3.0-only`)** (see [`LICENSE`](LICENSE)) or a separate **Commercial License** from Genius Technology, Inc.
- **Client SDKs & Examples (`sdks/`, `examples/`):** Licensed under the **Apache License, Version 2.0** (see [`sdks/LICENSE`](sdks/LICENSE) and [`examples/LICENSE`](examples/LICENSE)).

### Commercial & Enterprise Licensing

To deploy AmbitDB or `pg_ambit` in a proprietary production environment, managed service, or commercial product without the copyleft obligations of the GNU AGPL-3.0, commercial and enterprise licenses (as well as managed **AmbitDB Cloud**) are available from **Genius Technology, Inc.** Contact `me@rossslaney.com` for licensing inquiries.
