using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AmbitDb.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Retail.Api.Data;
using Retail.Api.Domain;

namespace Retail.Tests;

public sealed class SetPrincipalCallCounter : DbCommandInterceptor
{
    private int _setPrincipalCount;

    public int SetPrincipalCount => Volatile.Read(ref _setPrincipalCount);

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        Track(command);
        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Track(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result)
    {
        Track(command);
        return base.NonQueryExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Track(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    private void Track(DbCommand command)
    {
        if (command.CommandText.Contains("set_principal", StringComparison.OrdinalIgnoreCase))
            Interlocked.Increment(ref _setPrincipalCount);
    }
}

public sealed class RetailTestDb : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _adminServerConnStr;
    private readonly string _appDbConnStr;
    private readonly string _dbName;
    private readonly WebApplicationFactory<Program> _factory;

    public string ConnectionString => _appDbConnStr;
    public SetPrincipalCallCounter SqlCounter { get; }

    public long Store1Id { get; private set; } = 1;
    public long Store2Id { get; private set; } = 2;
    public long Store3Id { get; private set; } = 3;
    public long SharedProductId { get; private set; } = 1;
    public string SharedProductResourceId { get; private set; } = string.Empty;

    private RetailTestDb(
        string adminServerConnStr,
        string appDbConnStr,
        string dbName,
        WebApplicationFactory<Program> factory,
        SetPrincipalCallCounter sqlCounter)
    {
        _adminServerConnStr = adminServerConnStr;
        _appDbConnStr = appDbConnStr;
        _dbName = dbName;
        _factory = factory;
        SqlCounter = sqlCounter;
    }

    public static async Task<RetailTestDb> CreateAsync(CancellationToken ct = default)
    {
        var host = Environment.GetEnvironmentVariable("AMBIT_PG_HOST") ?? "localhost";
        var port = Environment.GetEnvironmentVariable("AMBIT_PG_PORT") ?? "5432";
        var dbName = $"retail_test_{Guid.NewGuid():N}"[..28];

        var adminServerConnStr = $"Host={host};Port={port};Database=postgres;Username=postgres;Pooling=false";
        // Track 1: ONE standard PostgreSQL connection string — no separate delegate DB role required!
        var appDbConnStr = $"Host={host};Port={port};Database={dbName};Username=postgres;Pooling=true;Maximum Pool Size=20";

        await using (var conn = new NpgsqlConnection(adminServerConnStr))
        {
            await conn.OpenAsync(ct);

            await using var tplCheck = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = 'ambit_template' AND datistemplate)",
                conn);
            var hasTemplate = (bool)(await tplCheck.ExecuteScalarAsync(ct))!;

            var createSql = hasTemplate
                ? $"CREATE DATABASE \"{dbName}\" TEMPLATE ambit_template"
                : $"CREATE DATABASE \"{dbName}\"";

            await using var createCmd = new NpgsqlCommand(createSql, conn);
            await createCmd.ExecuteNonQueryAsync(ct);
        }

        var sqlCounter = new SetPrincipalCallCounter();

        var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:RetailDb"] = appDbConnStr
                    });
                });

                builder.ConfigureServices(services =>
                {
                    var existing = services.SingleOrDefault(
                        d => d.ServiceType == typeof(DbContextOptions<RetailDbContext>));
                    if (existing is not null)
                        services.Remove(existing);

                    services.AddDbContext<RetailDbContext>(options =>
                        options
                            .UseNpgsql(appDbConnStr)
                            .UseAmbitDb()
                            .AddInterceptors(sqlCounter));
                });
            });

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RetailDbContext>();
            await RetailSchema.ApplyAsync(db, ct);
        }

        return new RetailTestDb(adminServerConnStr, appDbConnStr, dbName, factory, sqlCounter);
    }

    public RetailDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<RetailDbContext>()
            .UseNpgsql(_appDbConnStr)
            .UseAmbitDb()
            .AddInterceptors(SqlCounter)
            .Options;
        return new RetailDbContext(options);
    }

    public async Task SeedRetailAsync(CancellationToken ct = default)
    {
        await using var db = CreateDbContext();

        // 6-level hierarchy: root -> division -> chain -> region -> store -> product
        db.EnsureResource("root:1", "root", parentId: null, name: "Global Retail");
        db.EnsureResource("div:north", "division", parentId: "root:1", name: "North America");
        db.EnsureResource("chain:fresh", "chain", parentId: "div:north", name: "FreshMart");
        db.EnsureResource("region:west", "region", parentId: "chain:fresh", name: "West Region");
        db.EnsureResource("region:east", "region", parentId: "chain:fresh", name: "East Region");
        db.EnsureResource("store:1", "store", parentId: "region:west", name: "West Flagship");
        db.EnsureResource("store:2", "store", parentId: "region:west", name: "West Express");
        db.EnsureResource("store:3", "store", parentId: "region:east", name: "East Downtown");

        db.Stores.AddRange(
            new Store { Id = 1, ResourceId = "store:1", Name = "West Flagship", RegionCode = "WEST" },
            new Store { Id = 2, ResourceId = "store:2", Name = "West Express", RegionCode = "WEST" },
            new Store { Id = 3, ResourceId = "store:3", Name = "East Downtown", RegionCode = "EAST" });

        await db.SaveChangesAsync(ct);

        // Store 1: 5 products, Store 2: 3 products, Store 3: 4 products (12 total).
        // Because Product has HasAmbitResource(..., ownsResource: true, parentColumn: e => e.StoreId),
        // inserting products automatically creates child ambit.resources nodes under each store!
        var products = new[]
        {
            new Product { Id = 1,  StoreId = 1, Sku = "W1-001", Category = "Produce",   Name = "Organic Apples",  Description = "Crisp local apples",   Price = 3.50 },
            new Product { Id = 2,  StoreId = 1, Sku = "W1-002", Category = "Bakery",    Name = "Sourdough Loaf",  Description = "Fresh baked bread",    Price = 6.25 },
            new Product { Id = 3,  StoreId = 1, Sku = "W1-003", Category = "Beverages", Name = "Espresso Beans",  Description = "Dark roast 1lb",       Price = 14.99 },
            new Product { Id = 4,  StoreId = 1, Sku = "W1-004", Category = "Dairy",     Name = "Almond Milk",     Description = "Unsweetened carton",   Price = 4.75 },
            new Product { Id = 5,  StoreId = 1, Sku = "W1-005", Category = "Pantry",    Name = "Olive Oil",       Description = "Cold pressed 750ml",   Price = 18.50 },
            new Product { Id = 6,  StoreId = 2, Sku = "W2-001", Category = "Beverages", Name = "Sparkling Water", Description = "12-pack lime",         Price = 5.99 },
            new Product { Id = 7,  StoreId = 2, Sku = "W2-002", Category = "Dairy",     Name = "Greek Yogurt",    Description = "Plain 32oz",           Price = 7.49 },
            new Product { Id = 8,  StoreId = 2, Sku = "W2-003", Category = "Pantry",    Name = "Granola Crunch",  Description = "Honey oat clusters",   Price = 8.25 },
            new Product { Id = 9,  StoreId = 3, Sku = "E3-001", Category = "Pantry",    Name = "Maple Syrup",     Description = "Grade A amber",        Price = 12.00 },
            new Product { Id = 10, StoreId = 3, Sku = "E3-002", Category = "Dairy",     Name = "Cheddar Block",   Description = "Aged 2 years",         Price = 9.75 },
            new Product { Id = 11, StoreId = 3, Sku = "E3-003", Category = "Pantry",    Name = "Blueberry Jam",   Description = "Small batch preserve", Price = 6.80 },
            new Product { Id = 12, StoreId = 3, Sku = "E3-004", Category = "Seafood",   Name = "Smoked Salmon",   Description = "Wild caught 8oz",      Price = 16.40 }
        };

        db.Products.AddRange(products);
        await db.SaveChangesAsync(ct);

        SharedProductResourceId = products[0].ResourceId
            ?? throw new InvalidOperationException("Expected Product 1 ResourceId to be populated.");

        // Seed Track 2A opted-in inventory_snapshots (sharing the exact same product resource_ids)
        var t0 = new DateTimeOffset(2026, 9, 1, 8, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < products.Length; i++)
        {
            var p = products[i];
            db.InventorySnapshots.Add(new StoreInventorySnapshot
            {
                Id = p.Id,
                StoreId = p.StoreId,
                ResourceId = p.ResourceId!,
                Sku = p.Sku,
                ProductName = p.Name,
                OnHandQuantity = ((i * 17 + 11) % 90) + 5,
                RecordedAt = t0.AddMinutes(i * 5)
            });
        }

        // Stage grants and group memberships in the same SaveChangesAsync transaction —
        // zero pre-registration of user/group principals required!
        db.GrantRole("admin_1", "root:1", "admin");
        db.GrantRole("region_mgr_west", "region:west", "region_manager");
        db.GrantRole("store_mgr_1", "store:1", "store_manager");
        db.GrantRole("store_mgr_3", "store:3", "store_manager");
        db.GrantRole("guest_shared", SharedProductResourceId, "product_viewer");
        db.GrantRole(
            "expired_user",
            "store:1",
            "product_viewer",
            validFrom: DateTimeOffset.UtcNow.AddDays(-7),
            validUntil: DateTimeOffset.UtcNow.AddMinutes(-5));

        // Group inheritance with zero IdP user-sync boilerplate:
        // Add store_staff_maya to grp:store_2_staff and grant product_viewer on store:2 to the group.
        db.AddGroupMember("grp:store_2_staff", "store_staff_maya");
        db.GrantRole("grp:store_2_staff", "store:2", "product_viewer");

        await db.SaveChangesAsync(ct);

        await db.Database.ExecuteSqlRawAsync(
            """
            SELECT setval(pg_get_serial_sequence('retail.stores', 'id'), 10);
            SELECT setval(pg_get_serial_sequence('retail.products', 'id'), 100);
            SELECT setval(pg_get_serial_sequence('retail.inventory_snapshots', 'id'), 100);
            ANALYZE retail.stores;
            ANALYZE retail.products;
            ANALYZE retail.inventory_snapshots;
            ANALYZE ambit.resources;
            ANALYZE ambit.grants;
            """,
            ct);
    }

    public RetailPersonaClient As(string principalId)
    {
        var httpClient = _factory.CreateClient();
        if (!string.IsNullOrWhiteSpace(principalId))
            httpClient.DefaultRequestHeaders.Add("X-Principal-Id", principalId);
        return new RetailPersonaClient(httpClient, JsonOptions);
    }

    public async Task RevokeGrantAsync(string subjectId, string roleId, string resourceId, CancellationToken ct = default)
    {
        await using var db = CreateDbContext();
        db.RevokeRole(subjectId, resourceId, roleId);
        await db.SaveChangesAsync(ct);
    }

    public async Task SetResourceActiveAsync(string resourceId, bool isActive, CancellationToken ct = default)
    {
        await using var db = CreateDbContext();
        db.SetResourceActive(resourceId, isActive);
        await db.SaveChangesAsync(ct);
    }

    public async Task<string> ExplainQueryableAsync<T>(IQueryable<T> queryable, CancellationToken ct = default)
    {
        await using var cmd = queryable.CreateDbCommand();
        await using var conn = new NpgsqlConnection(_appDbConnStr);
        await conn.OpenAsync(ct);

        await using var explainCmd = new NpgsqlCommand("EXPLAIN (COSTS OFF) " + cmd.CommandText, conn);
        foreach (DbParameter param in cmd.Parameters)
        {
            if (param is NpgsqlParameter npg)
                explainCmd.Parameters.Add(npg.Clone());
        }

        var lines = new List<string>();
        await using var reader = await explainCmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            lines.Add(reader.GetString(0));

        return string.Join(Environment.NewLine, lines);
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        NpgsqlConnection.ClearAllPools();

        await using var conn = new NpgsqlConnection(_adminServerConnStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_dbName}\" WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
    }
}

public sealed class RetailPersonaClient(HttpClient http, JsonSerializerOptions jsonOptions)
{
    public async Task<List<Product>> GetProductsAsync(string? category = null, CancellationToken ct = default)
    {
        var url = string.IsNullOrWhiteSpace(category)
            ? "/api/products"
            : $"/api/products?category={Uri.EscapeDataString(category)}";
        var resp = await http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<List<Product>>(jsonOptions, ct))!;
    }

    public async Task<AmbitKeysetPage<Product>> GetProductsPageAsync(
        int pageSize,
        string? cursor = null,
        bool descending = false,
        string? category = null,
        CancellationToken ct = default)
    {
        var url = $"/api/products?pageSize={pageSize}&desc={descending.ToString().ToLowerInvariant()}";
        if (!string.IsNullOrWhiteSpace(category))
            url += $"&category={Uri.EscapeDataString(category)}";
        if (!string.IsNullOrWhiteSpace(cursor))
            url += $"&cursor={Uri.EscapeDataString(cursor)}";

        var resp = await http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<AmbitKeysetPage<Product>>(jsonOptions, ct))!;
    }

    public async Task<List<Product>> GetStoreProductsAsync(long storeId, CancellationToken ct = default)
    {
        var resp = await http.GetAsync($"/api/stores/{storeId}/products", ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<List<Product>>(jsonOptions, ct))!;
    }

    public async Task<(HttpStatusCode Status, Product? Product, string RawBody)> CreateProductAsync(
        long storeId,
        string sku,
        string name,
        double price,
        string? description = null,
        string? category = null,
        CancellationToken ct = default)
    {
        var resp = await http.PostAsJsonAsync(
            $"/api/stores/{storeId}/products",
            new CreateProductRequest(sku, name, price, description, category),
            ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);
        var product = resp.IsSuccessStatusCode ? JsonSerializer.Deserialize<Product>(raw, jsonOptions) : null;
        return (resp.StatusCode, product, raw);
    }

    public async Task<(HttpStatusCode Status, Product? Product, string RawBody)> UpdatePriceAsync(
        long productId,
        double newPrice,
        CancellationToken ct = default)
    {
        var resp = await http.PatchAsJsonAsync(
            $"/api/products/{productId}/price",
            new UpdatePriceRequest(newPrice),
            ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);
        var product = resp.IsSuccessStatusCode ? JsonSerializer.Deserialize<Product>(raw, jsonOptions) : null;
        return (resp.StatusCode, product, raw);
    }

    public async Task<(HttpStatusCode Status, Product? Product, string RawBody)> UpdateDetailsAsync(
        long productId,
        string name,
        string? description = null,
        string? category = null,
        CancellationToken ct = default)
    {
        var resp = await http.PatchAsJsonAsync(
            $"/api/products/{productId}",
            new UpdateProductRequest(name, description, category),
            ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);
        var product = resp.IsSuccessStatusCode ? JsonSerializer.Deserialize<Product>(raw, jsonOptions) : null;
        return (resp.StatusCode, product, raw);
    }

    public async Task<HttpStatusCode> DeleteProductAsync(long productId, CancellationToken ct = default)
    {
        var resp = await http.DeleteAsync($"/api/products/{productId}", ct);
        return resp.StatusCode;
    }

    public async Task<(HttpStatusCode Status, GrantRoleResponse? Grant)> GrantRoleAsync(
        string subjectId,
        string roleKey,
        string resourceId,
        CancellationToken ct = default)
    {
        var resp = await http.PostAsJsonAsync(
            "/api/grants",
            new GrantRoleRequest(subjectId, roleKey, resourceId),
            ct);
        var grant = resp.IsSuccessStatusCode
            ? await resp.Content.ReadFromJsonAsync<GrantRoleResponse>(jsonOptions, ct)
            : null;
        return (resp.StatusCode, grant);
    }

    public async Task<HttpStatusCode> RevokeRoleAsync(
        string subjectId,
        string roleKey,
        string resourceId,
        CancellationToken ct = default)
    {
        var url = $"/api/grants?subjectId={Uri.EscapeDataString(subjectId)}&roleKey={Uri.EscapeDataString(roleKey)}&resourceId={Uri.EscapeDataString(resourceId)}";
        var resp = await http.DeleteAsync(url, ct);
        return resp.StatusCode;
    }

    public async Task<List<AmbitGrant>> GetResourceGrantsAsync(string resourceId, CancellationToken ct = default)
    {
        var resp = await http.GetAsync($"/api/grants?resourceId={Uri.EscapeDataString(resourceId)}", ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<List<AmbitGrant>>(jsonOptions, ct))!;
    }

    public async Task<HttpStatusCode> AddGroupMemberAsync(
        string groupId,
        string memberId,
        CancellationToken ct = default)
    {
        var resp = await http.PostAsJsonAsync(
            $"/api/groups/{Uri.EscapeDataString(groupId)}/members",
            new AddGroupMemberRequest(memberId),
            ct);
        return resp.StatusCode;
    }

    public async Task<(HttpStatusCode Status, MintedPrincipalLoginResponse? Login)> MintPrincipalLoginAsync(
        string targetPrincipalId,
        string? scopeResourceId = null,
        bool readOnly = true,
        CancellationToken ct = default)
    {
        var resp = await http.PostAsJsonAsync(
            $"/api/principals/{Uri.EscapeDataString(targetPrincipalId)}/db-login",
            new MintPrincipalLoginRequest(scopeResourceId, readOnly),
            ct);
        var login = resp.IsSuccessStatusCode
            ? await resp.Content.ReadFromJsonAsync<MintedPrincipalLoginResponse>(jsonOptions, ct)
            : null;
        return (resp.StatusCode, login);
    }

    public async Task<(HttpStatusCode Status, RevokedPrincipalLoginResponse? Result)> RevokePrincipalLoginAsync(
        string targetPrincipalId,
        CancellationToken ct = default)
    {
        var resp = await http.DeleteAsync(
            $"/api/principals/{Uri.EscapeDataString(targetPrincipalId)}/db-login",
            ct);
        var result = resp.IsSuccessStatusCode
            ? await resp.Content.ReadFromJsonAsync<RevokedPrincipalLoginResponse>(jsonOptions, ct)
            : null;
        return (resp.StatusCode, result);
    }
}
