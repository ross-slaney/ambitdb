# AmbitDB To-Do (`v0.6.0` · Track 2B — Stock PostgREST + OIDC, Zero Backend)

A multi-org React to-do application with **zero custom backend code**, **zero AmbitDB client SDKs**, and **zero `tenant_id` / `org_id` columns**.

- **Auth (who you are):** Standard OAuth 2.1 + PKCE via [`oidc-client-ts`](https://github.com/authts/oidc-client-ts) (`src/auth.ts`) — works out of the box with **AmbitDB Cloud OIDC**, Clerk, Auth0, Entra ID, Keycloak, or the local `local/dev-oidc` stub.
- **HTTP API:** Stock, unmodified open-source **PostgREST** (`postgrest/postgrest:v12.2.8`) — hosted automatically for every database in AmbitDB Cloud, or run locally via `npm run dev:local`.
- **Authorization & ~1 ms Indexed Sorting (`pg_ambit 1.3`):** [`schema.sql`](./schema.sql) enforces the **`org → list → item`** resource tree directly in `ambit.resources` via `ambit.protect_table(...)` — combining `FORCE ROW LEVEL SECURITY`, `created_by` anti-spoofing, same-org sharing guards (`p_require_same_ancestor_type => 'org'`), `action_only` item completion, and **automatic B-tree index mirroring** so standard PostgREST `ORDER BY ... LIMIT` queries execute via **`Custom Scan (AmbitSubtreeIndexScan)`** with zero manual `create_sort_index` calls.
- **Browser client:** Plain `fetch()` (`src/db.ts`) with `Authorization: Bearer <token>`.

## Resource tree & data model

```text
org            ← lives only in ambit.resources (no shadow orgs/tenants table)
 └── list      ← public.lists (id, resource_id, title, created_by, created_at)
      └── item ← public.items (id, list_id, resource_id, title, completed, completed_by, completed_at, created_by, created_at)
```

- Organizational nodes (`org:acme`, `org:globex`) live solely in `ambit.resources` and are surfaced read-only via the `public.orgs` view.
- Domain tables carry `resource_id` (and genuine domain FKs like `items.list_id`), never a duplicated `tenant_id` or `org_id` column.
- Standard `CREATE INDEX` declarations (`lists (created_at, id)`, `items (list_id, id)`, `items (created_at, id)`) are automatically mirrored by `ambit.protect_table(...)` into single-copy **Subtree-Aware Sort+Bloom (`ambit_ckey_ops`) GiST indexes**.
- Creating a list runs the `list.create` action (`ambit.action_create_resource` + `ambit.action_grant(..., 'list_owner')` + `INSERT INTO public.lists`), attaching the list under an authorized `org:*` node atomically.

## Repository layout

```text
schema.sql        ← Paste into AmbitDB Cloud (resource tree, roles, tables, normal indexes, protect_table, actions)
.env.example      ← Copy 3 values from AmbitDB Cloud (REST URL, OIDC Issuer, Client ID)
src/auth.ts       ← Standard oidc-client-ts config
src/db.ts         ← Plain fetch() calls against stock PostgREST
src/App.tsx       ← React UI (org switcher, lists, items, share by email)
local/            ← Optional self-hosted Docker Compose + local OIDC stub + seed data
tests/            ← Automated E2E, EXPLAIN AmbitSubtreeIndexScan check, & adversarial security suite
```

---

## Option 1 — Deploy against AmbitDB Cloud (zero servers to run)

Every AmbitDB Cloud database automatically comes with a hosted stock PostgREST endpoint (`restUrl`) and an OIDC issuer (`oidcIssuerUrl`) — and can also be provisioned end-to-end by ChatGPT, Claude, or Cursor via AmbitDB Cloud's MCP / OpenAPI tools. You only deploy static files (Vercel, Cloudflare Pages, Netlify, S3, etc.).

1. **Create a database** in AmbitDB Cloud (dashboard or MCP `create_database`) and copy its `restUrl` and `oidcIssuerUrl`.
2. **Apply [`schema.sql`](./schema.sql)** verbatim in the SQL editor (or MCP `apply_schema_sql`).
3. **Register an App OAuth Client** on the database (dashboard **Apps & OIDC** tab or MCP `create_database_app`):
   - Redirect URI: `https://<your-app-origin>/callback` (or `http://localhost:5173/callback` for local dev)
   - Copy the generated `clientId`.
4. **Create org resources & Organization Members** (dashboard **Members** tab or MCP):
   ```sql
   SELECT ambit.ensure_resource('org:acme', 'org', NULL, 'Acme Corp');
   SELECT ambit.grant_role('<member-user-id>', 'org_admin', 'org:acme');

   INSERT INTO public.org_directory (resource_id, user_id, email, display_name)
   VALUES ('org:acme', '<member-user-id>', 'alice@acme.com', 'Alice Chen');
   ```
5. **Configure `.env`** (see [`.env.example`](./.env.example)):
   ```env
   VITE_REST_URL=https://<your-ambitdb-rest-host>/db/<your-database-id>
   VITE_OIDC_ISSUER=https://<your-ambitdb-api-host>/sqlos/auth
   VITE_OIDC_CLIENT_ID=<your-app-client-id>
   ```
6. **Build and deploy static files:**
   ```bash
   npm install && npm run build
   ```

---

## Option 2 — Run locally (self-hosted Docker Compose)

Starts `ghcr.io/ross-slaney/ambitdb:0.6.0`, stock `postgrest/postgrest:v12.2.8`, a local OIDC dev stub (`local/dev-oidc`), and Vite with two pre-seeded organizations (**Acme Corp** and **Globex Corp**):

```bash
npm run dev:local
# (or against a local image tag: AMBIT_IMAGE=ambitdb:v060 npm run dev:local)
```

Open **http://localhost:5173** and try signing in as:
- **Alice Chen (`alice@acme.local`)** — Acme Corp Admin (`org_admin` on `org:acme`; sees Acme lists and can share with Bob or Carol)
- **Bob Ortiz (`bob@acme.local`)** — Acme Corp Member (`org_member` on `org:acme`; starts with 0 lists until Alice shares one or Bob creates his own)
- **Carol Patel (`carol@acme.local`)** — Acme Corp Member (`org_member` on `org:acme`; cannot see Alice's or Bob's private lists)
- **Mallory Vance (`mallory@globex.local`)** — Globex Corp Admin (`org_admin` on `org:globex`; zero visibility into Acme Corp, and even Alice cannot share an Acme list with Mallory)

## Run the automated E2E tests

The E2E suite uses isolated container names and ephemeral ports (`127.0.0.1:0`) so it never collides with running local services:

```bash
npm ci
npm run build
AMBIT_IMAGE=ambitdb:v060 npm run test:e2e
```

## License

Apache-2.0 — see [`LICENSE`](./LICENSE). Copyright Genius Technology, Inc.
