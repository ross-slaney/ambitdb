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

        // 1. Create domain tables + normal B-tree indexes from RetailDbContext, then idempotently seed
        //    the 6-level resource hierarchy types, permissions, roles, root resource, and Track 1
        //    Subtree-Aware Sort+Bloom GiST indexes via SeedAmbitAsync() (ZERO RLS on primary tables).
        await db.Database.EnsureCreatedAsync(ct);

        await db.SeedAmbitAsync(seed =>
        {
            seed.ResourceType("root", "Global Retail Root", [])
                .ResourceType("division", "Retail Division", ["root"])
                .ResourceType("chain", "Store Chain", ["division"])
                .ResourceType("region", "Geographic Region", ["chain"])
                .ResourceType("store", "Retail Store", ["region"])
                .ResourceType("product", "Store Product", ["store"]);

            seed.Permission("stores.read", "View store metadata", resourceType: "store")
                .Permission("products.read", "View products", resourceType: "product")
                .Permission("products.create", "Create products in a store", resourceType: "store")
                .Permission("products.update_price", "Update product price", resourceType: "product")
                .Permission("products.update_details", "Update product details", resourceType: "product")
                .Permission("products.delete", "Delete products", resourceType: "product")
                .Permission("grants.manage", "Manage role grants on a resource")
                .Permission("groups.manage", "Manage global group memberships", resourceType: "root")
                .Permission("logins.manage", "Mint or revoke per-principal Postgres logins", resourceType: "root");

            seed.Role("admin", "Global Administrator").Can(
                "stores.read",
                "products.read",
                "products.create",
                "products.update_price",
                "products.update_details",
                "products.delete",
                "grants.manage",
                "groups.manage",
                "logins.manage");

            seed.Role("region_manager", "Region Manager").Can(
                "stores.read",
                "products.read",
                "products.create",
                "products.update_price",
                "products.update_details",
                "products.delete",
                "grants.manage");

            seed.Role("store_manager", "Store Manager").Can(
                "stores.read",
                "products.read",
                "products.create",
                "products.update_price");

            seed.Role("product_viewer", "Product Viewer").Can("products.read");

            seed.EnsureRootResource(rootId: "root:1", rootType: "root", name: "Global Retail");
        }, ct);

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
