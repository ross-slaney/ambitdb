# AmbitDB Retail .NET 10 Example (`v0.7.0` / `pg_ambit 1.3`)

This example demonstrates a **.NET 10 Minimal API + EF Core 10** backend (`Retail.Api`) using `AmbitDb.EntityFrameworkCore` against a 6-level retail resource hierarchy (`root -> division -> chain -> region -> store -> product`).

It showcases how **Track 1 (Stateless Backend Mode)** and **Track 2A (Per-Principal PostgreSQL Connection Strings)** compose cleanly on top of a single `ambit.*` authorization graph inside PostgreSQL 17.

## Track 1 — Stateless Backend Mode (Default for Application Backends)

`Retail.Api` runs its primary domain tables (`retail.stores` and `retail.products`) in **Track 1 Stateless Mode**:

1. **One normal `CONNECTION_STRING`, zero RLS ceremony:**
   ```csharp
   builder.Services.AddDbContext<RetailDbContext>((sp, options) =>
       options.UseNpgsql(connectionString).UseAmbitDb());
   ```
   There is no separate `delegate` database role, no Row-Level Security on `retail.stores` or `retail.products`, and zero per-transaction `ambit.set_principal()` round-trips.
2. **Normal EF Core `HasIndex(...)` + 1-line `HasAmbitResource(...)`:**
   ```csharp
   modelBuilder.AddAmbitCatalog();

   modelBuilder.Entity<Product>(entity =>
   {
       entity.HasIndex(e => new { e.Price, e.Id });
       entity.HasIndex(e => new { e.Category, e.Price, e.Id });

       entity.HasAmbitResource(
           resourceColumn: e => e.ResourceId,
           resourceType: "product",
           ownsResource: true,
           parentColumn: e => e.StoreId,
           allowedParents: ["store"]);
   });
   ```
   Calling `await db.EnsureAmbitSchemaAsync()` invokes `ambit.index_table(...)`, which automatically mirrors those standard B-tree indexes into single-copy **Subtree-Aware Sort+Bloom GiST indexes** (and keeps future `CREATE INDEX` / `DROP INDEX` migrations synced via a DDL `EventTrigger`).
3. **~1 ms authorized sorted pagination & point checks in C:**
   - `orderedQuery.ToAmbitPageAsync(principalId, "products.read", pageSize, cursor, ct)` emits `WHERE ambit.visible(resource_id, @principalId, 'products.read')` with composite keyset bounds, which `pg_ambit`'s C planner hook executes via **`Custom Scan (AmbitSubtreeIndexScan)`**.
   - `await db.AllowsAsync(principalId, "products.update_price", product.ResourceId, ct)` evaluates direct grants, **nested group memberships** (`ambit.group_members`), principal/grant expirations, and deactivated ancestor subtrees in a single SQL round-trip.
4. **Same-transaction grants & group memberships with zero IdP user-sync:**
   - `db.AddGroupMember(groupId, memberId)` and `db.GrantRole(subjectId, resourceId, roleKey)` flush inside the exact same ACID transaction as `await db.SaveChangesAsync(ct)` and automatically register missing principal/group rows in `ambit.principals` (`ON CONFLICT DO NOTHING`) — so apps using Clerk, Auth0, Entra ID, Okta, or SqlOS never need an IdP user-sync webhook before assigning roles.

## Track 2A — Per-Principal PostgreSQL Connection Strings (Opt-In Direct SQL / BI / Agents)

On the exact same database and `ambit.*` hierarchy, `RetailSchema` opts `retail.inventory_snapshots` into **Track 2A** via `ambit.protect_table(...)`:

- `POST /api/principals/{targetPrincipalId}/db-login` calls `await db.CreatePrincipalLoginAsync(targetPrincipalId, scopeResourceId, readOnly: true)` to mint a real, least-privilege PostgreSQL login (`ambit_p_...`) bound 1-to-1 to that principal and optional subtree ceiling (for example, `store:1`).
- When that store manager, BI tool (Metabase, DataGrip), or AI analyst agent connects directly with `NpgsqlConnection` or `psql` and runs plain SQL:
  ```sql
  SELECT id, sku, on_hand_qty
  FROM retail.inventory_snapshots
  ORDER BY on_hand_qty ASC, id ASC
  LIMIT 20;
  ```
  PostgreSQL automatically filters rows to `(store_mgr_1 ∩ store:1)`, executes via **`Custom Scan (AmbitSubtreeIndexScan)`**, and rejects writes or queries against Track 1-only tables with SQLSTATE `42501`.
- `DELETE /api/principals/{targetPrincipalId}/db-login` calls `await db.RevokePrincipalLoginAsync(targetPrincipalId)` to drop the PostgreSQL login immediately.

## Running the tests

Start AmbitDB `0.7.0` (for example `docker run -d --name ambitdb -e POSTGRES_HOST_AUTH_METHOD=trust -p 5432:5432 ghcr.io/ross-slaney/ambitdb:0.7.0`) and run MSTest 4:

```bash
dotnet test --project examples/retail-dotnet/Retail.Tests/Retail.Tests.csproj
```

Set `AMBIT_PG_HOST` and `AMBIT_PG_PORT` if PostgreSQL listens on a custom host or port (for example `AMBIT_PG_PORT=15434`).
