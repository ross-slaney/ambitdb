using AmbitDb.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Retail.Api.Data;

public static class RetailSchema
{
    /// <summary>
    /// Bootstraps the 6-level retail hierarchy (<c>root -&gt; division -&gt; chain -&gt; region -&gt; store -&gt; product</c>),
    /// creates normal EF Core tables and B-tree indexes, registers <c>retail.stores</c> and <c>retail.products</c>
    /// in <b>Track 1 Stateless Mode</b> (<c>EnsureAmbitSchemaAsync</c> / <c>ambit.index_table</c>, zero RLS),
    /// and opts <c>retail.inventory_snapshots</c> into <b>Track 2A</b> (<c>ambit.protect_table</c>) for direct
    /// per-principal PostgreSQL connection strings.
    /// </summary>
    public static async Task ApplyAsync(RetailDbContext db, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);

        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE EXTENSION IF NOT EXISTS pg_ambit;
            CREATE SCHEMA IF NOT EXISTS retail;
            """,
            ct);

        // 1. 6-level resource hierarchy types: root -> division -> chain -> region -> store -> product
        await db.DefineResourceTypeAsync("root", [], ct);
        await db.DefineResourceTypeAsync("division", ["root"], ct);
        await db.DefineResourceTypeAsync("chain", ["division"], ct);
        await db.DefineResourceTypeAsync("region", ["chain"], ct);
        await db.DefineResourceTypeAsync("store", ["region"], ct);
        await db.DefineResourceTypeAsync("product", ["store"], ct);

        // 2. Create domain tables + normal B-tree indexes from RetailDbContext, then register
        //    Track 1 resource tables (retail.stores & retail.products) via ambit.index_table() (ZERO RLS).
        await db.Database.EnsureCreatedAsync(ct);
        await db.EnsureAmbitSchemaAsync(ct);

        // Add resource_id FK constraints to ambit.resources(id) idempotently for referential integrity.
        await db.Database.ExecuteSqlRawAsync(
            """
            DO $$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM pg_constraint WHERE conname = 'fk_retail_stores_resource'
                ) THEN
                    ALTER TABLE retail.stores
                        ADD CONSTRAINT fk_retail_stores_resource
                        FOREIGN KEY (resource_id) REFERENCES ambit.resources(id);
                END IF;

                IF NOT EXISTS (
                    SELECT 1 FROM pg_constraint WHERE conname = 'fk_retail_products_resource'
                ) THEN
                    ALTER TABLE retail.products
                        ADD CONSTRAINT fk_retail_products_resource
                        FOREIGN KEY (resource_id) REFERENCES ambit.resources(id);
                END IF;

                IF NOT EXISTS (
                    SELECT 1 FROM pg_constraint WHERE conname = 'fk_retail_inv_snapshots_resource'
                ) THEN
                    ALTER TABLE retail.inventory_snapshots
                        ADD CONSTRAINT fk_retail_inv_snapshots_resource
                        FOREIGN KEY (resource_id) REFERENCES ambit.resources(id) ON DELETE CASCADE;
                END IF;
            END $$;
            """,
            ct);

        // 3. Roles & permissions
        await db.DefineRoleAsync(
            "admin",
            [
                "stores.read",
                "products.read",
                "products.create",
                "products.update_price",
                "products.update_details",
                "products.delete",
                "grants.manage",
                "groups.manage",
                "logins.manage"
            ],
            "Global Administrator",
            ct);

        await db.DefineRoleAsync(
            "region_manager",
            [
                "stores.read",
                "products.read",
                "products.create",
                "products.update_price",
                "products.update_details",
                "products.delete",
                "grants.manage"
            ],
            "Region Manager",
            ct);

        await db.DefineRoleAsync(
            "store_manager",
            [
                "stores.read",
                "products.read",
                "products.create",
                "products.update_price"
            ],
            "Store Manager",
            ct);

        await db.DefineRoleAsync(
            "product_viewer",
            ["products.read"],
            "Product Viewer",
            ct);

        // 4. Opt ONLY retail.inventory_snapshots into Track 2A (ambit.protect_table) so store managers,
        //    BI tools, or analyst agents given a per-principal connection string (CreatePrincipalLoginAsync)
        //    can query it directly over Npgsql/psql with FORCE RLS + AmbitSubtreeIndexScan.
        await db.Database.ExecuteSqlRawAsync(
            """
            SELECT ambit.protect_table(
                p_table             => 'retail.inventory_snapshots'::regclass,
                p_resource_type     => 'product',
                p_select_permission => 'products.read',
                p_resource_column   => 'resource_id',
                p_owns_resource     => false
            );
            """,
            ct);
    }
}
