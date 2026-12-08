# AmbitDB To-Do Lists (Stock PostgREST + Standard OIDC PKCE)

A multi-user, shareable To-Do List application built with **zero app backend code** and **zero custom browser SDK**:

- **Plain browser `fetch()`** calls stock, unmodified open-source [PostgREST](https://postgrest.org/) (`GET /todo_lists`, `POST /todo_lists`, `PATCH /todo_items?id=eq.X`, `DELETE /todo_lists?id=eq.X`, `POST /rpc/run_action`, `POST /rpc/list_capabilities`).
- **Standard OAuth 2.1 + PKCE (S256)** (`src/lib/oidc.ts`) uses Web Crypto `SHA-256` and `/.well-known/openid-configuration` discovery to sign users in with any OIDC provider.
- **`pg_ambit` inside PostgreSQL** binds the authenticated JWT `sub` via `ambit.postgrest_pre_request()` and enforces all row, column, verb, `action_only`, creator-ownership, and role-grant policies inside the database.

---

## Mode 1: Hosted AmbitDB Cloud (or Bring-Your-Own OIDC + PostgREST)

`schema.sql` is 100% idempotent and contains no hardcoded PostgreSQL role names — it runs verbatim on Hosted AmbitDB Cloud databases (where `ambit_pgrst_*` has default privileges granted automatically).

1. Apply [`schema.sql`](./schema.sql) to your Hosted AmbitDB database.
2. Grant your users the `todo_user` role on resource `app:todos` in the AmbitDB dashboard (or via admin SQL).
3. Copy `.env.example` to `.env` and configure your endpoints:

```bash
cp .env.example .env
```

```env
VITE_REST_URL=https://ambitdb-rest.example.com/db/<databaseId>
VITE_OIDC_ISSUER=https://ambitdb-api.example.com/sqlos/auth
VITE_OIDC_CLIENT_ID=ambit_app_<your_client_id>
# Optional RFC 8707 audience/resource param (SqlOS mints the client's seeded Audience automatically):
# VITE_OIDC_AUDIENCE=ambitdb:db:<databaseId>
```

4. Register `http://localhost:5173/callback` (or your deployed origin's `/callback`) as an allowed redirect URI on your OIDC client (AmbitDB Cloud OIDC / SqlOS, Clerk, Auth0, Entra ID, or Keycloak).
5. Start the React app:

```bash
npm install
npm run dev
```

Open `http://localhost:5173` and click **Sign in with OIDC**.

---

## Mode 2: Self-Hosted Local One-Command (`docker compose up`)

Starts four containers on your machine:

1. `db` — AmbitDB (`ghcr.io/ross-slaney/ambitdb:0.3.0`, or override `AMBITDB_IMAGE=ambitdb:dev`) initialized with `schema.sql` + `seed_local.sql`.
2. `oidc` — `dev-oidc/` (**Local Dev OIDC Stub — in production use AmbitDB Cloud OIDC, SqlOS, Clerk, Auth0, or Entra ID**), serving real `/.well-known/openid-configuration`, `/.well-known/jwks.json`, `/authorize` (Alice / Bob / Carol picker), and `/token` with ephemeral 2048-bit RS256 keys.
3. `rest` — Stock, unmodified `postgrest/postgrest:v12.2.8` using `PGRST_DB_PRE_REQUEST=ambit.postgrest_pre_request` and `PGRST_JWT_SECRET=@/shared/jwks.json`.
4. `web` — Vite React app at `http://localhost:5173`.

```bash
# If testing a locally built AmbitDB image:
# AMBITDB_IMAGE=ambitdb:dev docker compose up --build

docker compose up --build
```

Then open `http://localhost:5173`, click **Sign in with OIDC**, and pick **Alice**, **Bob**, or **Carol**.

### Self-Hosted with Your Own OIDC Provider

Replace the `oidc` service in `docker-compose.yml` with your real OIDC provider (SqlOS, Clerk, Auth0, Entra ID, Keycloak):

- Point `PGRST_JWT_SECRET` at your provider's JWKS JSON (or file) and set `PGRST_JWT_AUD` to your API audience.
- Set `VITE_OIDC_ISSUER`, `VITE_OIDC_CLIENT_ID`, and (if needed) `VITE_OIDC_AUDIENCE` in `web`.
- Ensure your `ambit.principals` rows match your OIDC JWT `sub` claims.

---

## Automated E2E + Attacker Security Test Suite

Runs the full OIDC PKCE flow (`src/lib/oidc.ts` against `dev-oidc/`), normal CRUD/sharing/cascade-delete journeys, and adversarial attacker scenarios (fail-closed anonymous access, wrong-audience JWT rejection, cross-tenant isolation, `created_by` forgery, `action_only` bypass on `INSERT` and `UPDATE`, `list_editor` sharing escalation, `list_owner` grant escalation, and missing `resource_id` rejection) against real AmbitDB + stock `postgrest/postgrest:v12.2.8`:

```bash
npm ci
npm run build
AMBIT_IMAGE=ambitdb:dev npm run test:e2e
```
