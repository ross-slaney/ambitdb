using Microsoft.EntityFrameworkCore;
using Retail.Api.Domain;

namespace Retail.Api.Data;

public sealed class RetailDbContext(DbContextOptions<RetailDbContext> options) : DbContext(options)
{
    public DbSet<Store> Stores => Set<Store>();
    public DbSet<Product> Products => Set<Product>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Store>(entity =>
        {
            entity.ToTable("stores", "retail");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
            entity.Property(e => e.ResourceId).HasColumnName("resource_id").IsRequired();
            entity.Property(e => e.Name).HasColumnName("name").IsRequired();
            entity.Property(e => e.RegionCode).HasColumnName("region_code").IsRequired();
        });

        modelBuilder.Entity<Product>(entity =>
        {
            entity.ToTable("products", "retail");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
            entity.Property(e => e.StoreId).HasColumnName("store_id").IsRequired();
            entity.Property(e => e.ResourceId).HasColumnName("resource_id").ValueGeneratedOnAdd();
            entity.Property(e => e.Sku).HasColumnName("sku").IsRequired();
            entity.Property(e => e.Name).HasColumnName("name").IsRequired();
            entity.Property(e => e.Description).HasColumnName("description").IsRequired();
            entity.Property(e => e.Price).HasColumnName("price").IsRequired();
        });
    }
}
