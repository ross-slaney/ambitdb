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
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public double Price { get; set; }
}
