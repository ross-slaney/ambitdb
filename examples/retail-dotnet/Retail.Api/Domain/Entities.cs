namespace Retail.Api.Domain;

public sealed class Store
{
    public long Id { get; set; }
    public string ResourceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string RegionCode { get; set; } = string.Empty;
}

public sealed class Product
{
    public long Id { get; set; }
    public long StoreId { get; set; }
    public string? ResourceId { get; set; }
    public string Sku { get; set; } = string.Empty;
    public string Category { get; set; } = "General";
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public double Price { get; set; }
}

/// <summary>
/// Opt-in Track 2A table (<c>ambit.protect_table</c>) demonstrating direct per-principal
/// PostgreSQL connection strings (<c>CreatePrincipalLoginAsync</c>) for store managers,
/// BI tools, or read-only analyst agents on the same <c>ambit.*</c> authorization graph.
/// </summary>
public sealed class StoreInventorySnapshot
{
    public long Id { get; set; }
    public long StoreId { get; set; }
    public string ResourceId { get; set; } = string.Empty;
    public string Sku { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public int OnHandQuantity { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
}
