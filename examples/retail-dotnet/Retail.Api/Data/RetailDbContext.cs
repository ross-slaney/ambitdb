using AmbitDb.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Retail.Api.Domain;

namespace Retail.Api.Data;

public sealed class RetailDbContext(DbContextOptions<RetailDbContext> options) : DbContext(options)
{
    public DbSet<Store> Stores => Set<Store>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<StoreInventorySnapshot> InventorySnapshots => Set<StoreInventorySnapshot>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Exposes LINQ-queryable ambit.* catalog sets (db.AmbitGrants(), db.AmbitPrincipals(),
        // db.AmbitGroupMembers(), db.AmbitResources(), db.AmbitRoles()) while excluding them from DDL.
        modelBuilder.AddAmbitCatalog();

        modelBuilder.Entity<Store>(entity =>
        {
            entity.ToTable("stores", "retail");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
            entity.Property(e => e.ResourceId).HasColumnName("resource_id").IsRequired();
            entity.Property(e => e.Name).HasColumnName("name").IsRequired();
            entity.Property(e => e.RegionCode).HasColumnName("region_code").IsRequired();
            entity.HasIndex(e => e.ResourceId).IsUnique();

            entity.HasAmbitResource(
                resourceColumn: e => e.ResourceId,
                resourceType: "store",
                ownsResource: false,
                allowedParents: ["region"]);
        });

        modelBuilder.Entity<Product>(entity =>
        {
            entity.ToTable("products", "retail");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
            entity.Property(e => e.StoreId).HasColumnName("store_id").IsRequired();
            entity.Property(e => e.ResourceId).HasColumnName("resource_id").ValueGeneratedOnAddOrUpdate();
            entity.Property(e => e.Sku).HasColumnName("sku").IsRequired();
            entity.Property(e => e.Category).HasColumnName("category").IsRequired();
            entity.Property(e => e.Name).HasColumnName("name").IsRequired();
            entity.Property(e => e.Description).HasColumnName("description").IsRequired();
            entity.Property(e => e.Price).HasColumnName("price").IsRequired();

            entity.HasOne<Store>()
                .WithMany()
                .HasForeignKey(e => e.StoreId)
                .OnDelete(DeleteBehavior.Cascade);

            // Normal EF Core B-tree indexes — automatically mirrored into single-copy
            // Subtree-Aware Sort+Bloom GiST indexes by EnsureAmbitSchemaAsync() / ambit.index_table().
            entity.HasIndex(e => new { e.Price, e.Id });
            entity.HasIndex(e => new { e.Category, e.Price, e.Id });
            entity.HasIndex(e => new { e.StoreId, e.Price, e.Id });

            entity.HasAmbitResource(
                resourceColumn: e => e.ResourceId,
                resourceType: "product",
                ownsResource: true,
                parentColumn: e => e.StoreId,
                allowedParents: ["store"]);
        });

        modelBuilder.Entity<StoreInventorySnapshot>(entity =>
        {
            entity.ToTable("inventory_snapshots", "retail");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
            entity.Property(e => e.StoreId).HasColumnName("store_id").IsRequired();
            entity.Property(e => e.ResourceId).HasColumnName("resource_id").IsRequired();
            entity.Property(e => e.Sku).HasColumnName("sku").IsRequired();
            entity.Property(e => e.ProductName).HasColumnName("product_name").IsRequired();
            entity.Property(e => e.OnHandQuantity).HasColumnName("on_hand_qty").IsRequired();
            entity.Property(e => e.RecordedAt).HasColumnName("recorded_at").IsRequired();

            entity.HasOne<Store>()
                .WithMany()
                .HasForeignKey(e => e.StoreId)
                .OnDelete(DeleteBehavior.Cascade);

            // Normal B-tree indexes — mirrored automatically when ambit.protect_table() opts this table into Track 2A.
            entity.HasIndex(e => new { e.OnHandQuantity, e.Id });
            entity.HasIndex(e => new { e.RecordedAt, e.Id });
        });
    }
}
