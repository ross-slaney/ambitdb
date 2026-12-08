using AmbitDb.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Retail.Api.Data;
using Retail.Api.Domain;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpContextAccessor();
builder.Services.AddDbContext<RetailDbContext>((sp, options) =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var connectionString = config.GetConnectionString("RetailDb")
        ?? "Host=localhost;Port=5432;Database=ambit_retail;Username=retail_api";
    var httpContextAccessor = sp.GetRequiredService<IHttpContextAccessor>();
    options
        .UseNpgsql(connectionString)
        .UseAmbitDb(() =>
        {
            var header = httpContextAccessor.HttpContext?.Request.Headers["X-Principal-Id"].ToString();
            return string.IsNullOrWhiteSpace(header) ? null : header.Trim();
        });
});

var app = builder.Build();

// Translate PostgreSQL 42501 (permission denied from AmbitDB) to a safe HTTP 403
// without leaking raw Postgres error text, and map 23503 FK violations to HTTP 404.
app.UseAmbitExceptionHandling(mapForeignKeyViolationToNotFound: true);

app.MapGet("/api/products", async (
    RetailDbContext db,
    int? pageSize,
    double? cursorPrice,
    long? cursorId,
    bool? desc,
    CancellationToken ct) =>
{
    if (pageSize is > 0)
    {
        AmbitCursor? cursor = cursorPrice.HasValue && cursorId.HasValue
            ? new AmbitCursor(cursorPrice.Value, cursorId.Value)
            : null;

        var page = await db.Products.ToAmbitPageAsync(
            permission: "products.read",
            keyColumn: RetailSchema.PriceSortKeyColumn,
            tieColumn: "id",
            sortValueSelector: p => p.Price,
            tieIdSelector: p => p.Id,
            pageSize: pageSize.Value,
            cursor: cursor,
            descending: desc ?? false,
            cancellationToken: ct);

        return Results.Ok(page);
    }

    var products = await db.Products
        .AsNoTracking()
        .OrderBy(p => p.Price)
        .ThenBy(p => p.Id)
        .ToListAsync(ct);

    return Results.Ok(products);
});

app.MapGet("/api/stores/{storeId:long}/products", async (
    long storeId,
    RetailDbContext db,
    CancellationToken ct) =>
{
    var products = await db.Products
        .AsNoTracking()
        .Where(p => p.StoreId == storeId)
        .OrderBy(p => p.Price)
        .ThenBy(p => p.Id)
        .ToListAsync(ct);

    return Results.Ok(products);
});

app.MapPost("/api/stores/{storeId:long}/products", async (
    long storeId,
    CreateProductRequest request,
    RetailDbContext db,
    CancellationToken ct) =>
{
    var product = new Product
    {
        StoreId = storeId,
        Sku = request.Sku,
        Name = request.Name,
        Description = request.Description ?? string.Empty,
        Price = request.Price
    };

    db.Products.Add(product);
    await db.SaveChangesAsync(ct);

    return Results.Created($"/api/products/{product.Id}", product);
});

app.MapPatch("/api/products/{id:long}/price", async (
    long id,
    UpdatePriceRequest request,
    RetailDbContext db,
    CancellationToken ct) =>
{
    var updated = await db.Products
        .Where(p => p.Id == id)
        .ExecuteUpdateAsync(s => s.SetProperty(p => p.Price, request.Price), ct);

    if (updated == 0)
        return Results.NotFound();

    var product = await db.Products.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);
    return product is null ? Results.NotFound() : Results.Ok(product);
});

app.MapPatch("/api/products/{id:long}", async (
    long id,
    UpdateProductRequest request,
    RetailDbContext db,
    CancellationToken ct) =>
{
    var updated = await db.Products
        .Where(p => p.Id == id)
        .ExecuteUpdateAsync(s => s
            .SetProperty(p => p.Name, request.Name)
            .SetProperty(p => p.Description, request.Description ?? string.Empty), ct);

    if (updated == 0)
        return Results.NotFound();

    var product = await db.Products.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);
    return product is null ? Results.NotFound() : Results.Ok(product);
});

app.MapDelete("/api/products/{id:long}", async (
    long id,
    RetailDbContext db,
    CancellationToken ct) =>
{
    var deleted = await db.Products
        .Where(p => p.Id == id)
        .ExecuteDeleteAsync(ct);

    return deleted == 0 ? Results.NotFound() : Results.NoContent();
});

app.Run();

public sealed record CreateProductRequest(string Sku, string Name, double Price, string? Description = null);
public sealed record UpdatePriceRequest(double Price);
public sealed record UpdateProductRequest(string Name, string? Description = null);

public partial class Program;
