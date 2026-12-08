# AmbitDB Multi-Tenant To-Do (Stock PostgREST + OIDC)

A minimal, multi-tenant React to-do app with **zero custom backend code** and **zero AmbitDB client SDKs**.

- **Auth (who you are):** Standard OAuth 2.1 + PKCE via [`oidc-client-ts`](https://github.com/authts/oidc-client-ts) (`src/auth.ts`, ~20 lines) — works out of the box with **AmbitDB Cloud OIDC**, Clerk, Auth0, Entra ID, Keycloak, or the optional `local/dev-oidc` stub.
- **HTTP API:** Stock, unmodified open-source **PostgREST** (`postgrest/postgrest:v12.2.8`) — hosted automatically for every database in AmbitDB Cloud, or run locally via `npm run dev:local`.
- **Authorization (what you can see & do):** PostgreSQL + **`pg_ambit 0.4.0`** (`schema.sql`) enforcing multi-tenant isolation (`tenant` → `todo_list` → `todo_item`), teammate directory (`tenant_members`), `FORCE ROW LEVEL SECURITY`, built-in `created_by` anti-spoofing, same-tenant sharing guard, and `action_only` item completion — with **zero custom SQL triggers, zero custom RPC wrappers, and zero manual `GRANT`s**.
- **Browser client:** Plain `fetch()` (`src/db.ts`) with `Authorization: Bearer <token>`.

## Repository layout

```text
schema.sql        ← Paste into AmbitDB Cloud (entire multi-tenant schema & policies)
.env.example      ← Copy 3 values from AmbitDB Cloud (REST URL, OIDC Issuer, Client ID)
src/auth.ts       ← ~20 lines of standard oidc-client-ts config
src/db.ts         ← Plain fetch() calls against stock PostgREST
src/App.tsx       ← Multi-tenant React UI (tenant switcher, lists, items, share by email)
local/            ← Optional self-hosted Docker Compose + local OIDC stub + seed data
tests/            ← Automated multi-tenant E2E security suite
```

---

## Option 1 — Deploy against AmbitDB Cloud (zero servers to run)

Every AmbitDB Cloud database automatically comes with a hosted stock PostgREST endpoint (`restUrl`) and an OIDC issuer (`oidcIssuerUrl`). You only deploy static files (Vercel, Cloudflare Pages, Netlify, S3, etc.).

> **How AmbitDB Cloud OIDC maps to app tenants:** In AmbitDB Cloud, **Organization Members** are end-user accounts you invite/provision for your app (via the dashboard, API, or MCP) — ideal for internal apps, B2B apps with invited users, and agent-built apps. Inside your database, the `tenants` table and `tenant:*` resource hierarchy isolate each customer's data. If you need public self-serve sign-up, swap `VITE_OIDC_ISSUER` and `VITE_OIDC_CLIENT_ID` to Clerk, Auth0, Entra ID, or self-hosted SqlOS with zero schema changes.

1. **Create a database** in AmbitDB Cloud (dashboard or MCP `create_database`) and copy its `restUrl` and `oidcIssuerUrl`.
2. **Apply [`schema.sql`](./schema.sql)** verbatim in the SQL editor (or MCP `apply_schema_sql`).
3. **Register an App OAuth Client** on the database (dashboard **Apps & OIDC** tab or MCP `create_database_app`):
   - Redirect URI: `https://<your-app-origin>/callback` (or `http://localhost:5173/callback` for local dev)
   - Copy the generated `clientId`.
4. **Create Organization Members** (dashboard **Members** tab or MCP `create_org_member`) and assign each member to a tenant in SQL:
   ```sql
   SELECT ambit.create_resource('tenant:acme', NULL, 'tenant', 'Acme Corp');
   INSERT INTO public.tenants (resource_id, name) VALUES ('tenant:acme', 'Acme Corp');

   -- Grant tenant_admin or tenant_member in the dashboard/MCP, then add directory entries for email sharing:
   INSERT INTO public.tenant_members (tenant_id, resource_id, user_id, email, display_name)
   SELECT id, 'tenant:acme', '<member-user-id>', 'alice@acme.com', 'Alice Chen'
   FROM public.tenants WHERE resource_id = 'tenant:acme';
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
   # Upload ./dist to any static host, or test locally with `npm run dev`
   ```

---

## Option 2 — Run locally (self-hosted Docker Compose)

Starts `ghcr.io/ross-slaney/ambitdb:0.4.0`, stock `postgrest/postgrest:v12.2.8`, a local OIDC dev stub (`local/dev-oidc`), and Vite with two pre-seeded tenants (**Acme Corp** and **Globex Corp**):

```bash
npm run dev:local
# (equivalent to: docker compose -f local/docker-compose.yml up --build)
```

Open **http://localhost:5173** and try signing in as:
- **Alice Chen (`alice@acme.local`)** — Acme Corp Admin (sees Acme's launch list; can share with Bob or Carol by name/email)
- **Bob Ortiz (`bob@acme.local`)** — Acme Corp Member (starts with 0 lists until Alice shares one or Bob creates his own)
- **Carol Patel (`carol@acme.local`)** — Acme Corp Member (cannot see Alice's or Bob's private lists)
- **Mallory Vance (`mallory@globex.local`)** — Globex Corp Admin (sees only Globex Corp; zero visibility into Acme Corp, and even Alice cannot share an Acme list with Mallory)

## Run the automated E2E tests

```bash
npm install
npm run build
npm run test:e2e
```

## License

Apache-2.0 — see [`LICENSE`](./LICENSE). Copyright Genius Technology, Inc.
