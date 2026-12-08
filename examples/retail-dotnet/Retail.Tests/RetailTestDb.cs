using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AmbitDb.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Retail.Api.Data;
using Retail.Api.Domain;

namespace Retail.Tests;

public sealed class RetailTestDb : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _adminServerConnStr;
    private readonly string _adminDbConnStr;
    private readonly string _delegateDbConnStr;
    private readonly string _dbName;
    private readonly WebApplicationFactory<Program> _factory;

    public long Store1Id { get; private set; } = 1;
    public long Store2Id { get; private set; } = 2;
    public long Store3Id { get; private set; } = 3;
    public long SharedProductId { get; private set; } = 1;
    public string SharedProductResourceId { get; private set; } = string.Empty;

    private RetailTestDb(
        string adminServerConnStr,
        string adminDbConnStr,
        string delegateDbConnStr,
        string dbName,
        WebApplicationFactory<Program> factory)
    {
        _adminServerConnStr = adminServerConnStr;
        _adminDbConnStr = adminDbConnStr;
        _delegateDbConnStr = delegateDbConnStr;
        _dbName = dbName;
        _factory = factory;
    }

    public static async Task<RetailTestDb> CreateAsync(CancellationToken ct = default)
    {
        var host = Environment.GetEnvironmentVariable("AMBIT_PG_HOST") ?? "localhost";
        var port = Environment.GetEnvironmentVariable("AMBIT_PG_PORT") ?? "5432";
        var dbName = $"retail_test_{Guid.NewGuid():N}"[..28];

        var adminServerConnStr = $"Host={host};Port={port};Database=postgres;Username=postgres;Pooling=false";
        var adminDbConnStr = $"Host={host};Port={port};Database={dbName};Username=postgres;Pooling=false";
        var delegateDbConnStr = AmbitDbConnectionString.NormalizeForDelegate(
            $"Host={host};Port={port};Database={dbName};Username=retail_api;Pooling=true;Maximum Pool Size=20");

        await using (var conn = new NpgsqlConnection(adminServerConnStr))
        {
            await conn.OpenAsync(ct);

            await using var tplCheck = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = 'ambit_template' AND datistemplate)", conn);
            var hasTemplate = (bool)(await tplCheck.ExecuteScalarAsync(ct))!;

            var createSql = hasTemplate
                ? $"CREATE DATABASE \"{dbName}\" TEMPLATE ambit_template"
                : $"CREATE DATABASE \"{dbName}\"";

            await using var createCmd = new NpgsqlCommand(createSql, conn);
            await createCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var dbConn = new NpgsqlConnection(adminDbConnStr))
        {
            await dbConn.OpenAsync(ct);
            await RetailSchema.ApplyAsync(dbConn, ct);
        }

        var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:RetailDb"] = delegateDbConnStr
                    });
                });
            });

        return new RetailTestDb(adminServerConnStr, adminDbConnStr, delegateDbConnStr, dbName, factory);
    }

    public async Task SeedRetailAsync(CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(_adminDbConnStr);
        await conn.OpenAsync(ct);

        // 6-level hierarchy: root -> division -> chain -> region -> store -> product
        await AmbitDbAdmin.CreateResourceAsync(conn, "root:1", null, "root", "Global Retail", ct);
        await AmbitDbAdmin.CreateResourceAsync(conn, "div:north", "root:1", "division", "North America", ct);
        await AmbitDbAdmin.CreateResourceAsync(conn, "chain:fresh", "div:north", "chain", "FreshMart", ct);
        await AmbitDbAdmin.CreateResourceAsync(conn, "region:west", "chain:fresh", "region", "West Region", ct);
        await AmbitDbAdmin.CreateResourceAsync(conn, "region:east", "chain:fresh", "region", "East Region", ct);
        await AmbitDbAdmin.CreateResourceAsync(conn, "store:1", "region:west", "store", "West Flagship", ct);
        await AmbitDbAdmin.CreateResourceAsync(conn, "store:2", "region:west", "store", "West Express", ct);
        await AmbitDbAdmin.CreateResourceAsync(conn, "store:3", "region:east", "store", "East Downtown", ct);

        await using (var storeCmd = new NpgsqlCommand("""
            INSERT INTO retail.stores (id, resource_id, name, region_code) VALUES
                (1, 'store:1', 'West Flagship', 'WEST'),
                (2, 'store:2', 'West Express',  'WEST'),
                (3, 'store:3', 'East Downtown', 'EAST');
            SELECT setval(pg_get_serial_sequence('retail.stores', 'id'), 10);
            """, conn))
        {
            await storeCmd.ExecuteNonQueryAsync(ct);
        }

        // Store 1: 5 products, Store 2: 3 products, Store 3: 4 products (12 total)
        await using (var prodCmd = new NpgsqlCommand("""
            INSERT INTO retail.products (id, store_id, sku, name, description, price) VALUES
                (1,  1, 'W1-001', 'Organic Apples',    'Crisp local apples',    3.50),
                (2,  1, 'W1-002', 'Sourdough Loaf',    'Fresh baked bread',     6.25),
                (3,  1, 'W1-003', 'Espresso Beans',    'Dark roast 1lb',       14.99),
                (4,  1, 'W1-004', 'Almond Milk',       'Unsweetened carton',    4.75),
                (5,  1, 'W1-005', 'Olive Oil',         'Cold pressed 750ml',   18.50),
                (6,  2, 'W2-001', 'Sparkling Water',   '12-pack lime',          5.99),
                (7,  2, 'W2-002', 'Greek Yogurt',      'Plain 32oz',            7.49),
                (8,  2, 'W2-003', 'Granola Crunch',    'Honey oat clusters',    8.25),
                (9,  3, 'E3-001', 'Maple Syrup',       'Grade A amber',        12.00),
                (10, 3, 'E3-002', 'Cheddar Block',     'Aged 2 years',          9.75),
                (11, 3, 'E3-003', 'Blueberry Jam',     'Small batch preserve',  6.80),
                (12, 3, 'E3-004', 'Smoked Salmon',     'Wild caught 8oz',      16.40);
            SELECT setval(pg_get_serial_sequence('retail.products', 'id'), 100);
            """, conn))
        {
            await prodCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var resCmd = new NpgsqlCommand("SELECT resource_id FROM retail.products WHERE id = 1", conn))
        {
            SharedProductResourceId = (string)(await resCmd.ExecuteScalarAsync(ct))!;
        }

        await AmbitDbAdmin.UpsertPrincipalAsync(conn, "admin_1", "user", "Global Admin", true, ct);
        await AmbitDbAdmin.UpsertPrincipalAsync(conn, "region_mgr_west", "user", "West Region Manager", true, ct);
        await AmbitDbAdmin.UpsertPrincipalAsync(conn, "store_mgr_1", "user", "Store 1 Manager", true, ct);
        await AmbitDbAdmin.UpsertPrincipalAsync(conn, "store_mgr_3", "user", "Store 3 Manager", true, ct);
        await AmbitDbAdmin.UpsertPrincipalAsync(conn, "guest_shared", "user", "Direct Product Guest", true, ct);
        await AmbitDbAdmin.UpsertPrincipalAsync(conn, "expired_user", "user", "Expired Contractor", true, ct);

        await AmbitDbAdmin.GrantAsync(conn, "admin_1", "admin", "root:1", cancellationToken: ct);
        await AmbitDbAdmin.GrantAsync(conn, "region_mgr_west", "region_manager", "region:west", cancellationToken: ct);
        await AmbitDbAdmin.GrantAsync(conn, "store_mgr_1", "store_manager", "store:1", cancellationToken: ct);
        await AmbitDbAdmin.GrantAsync(conn, "store_mgr_3", "store_manager", "store:3", cancellationToken: ct);
        await AmbitDbAdmin.GrantAsync(conn, "guest_shared", "product_viewer", SharedProductResourceId, cancellationToken: ct);
        await AmbitDbAdmin.GrantAsync(
            conn,
            "expired_user",
            "product_viewer",
            "store:1",
            validFrom: DateTimeOffset.UtcNow.AddDays(-7),
            validUntil: DateTimeOffset.UtcNow.AddMinutes(-5),
            cancellationToken: ct);
    }

    public RetailPersonaClient As(string principalId)
    {
        var httpClient = _factory.CreateClient();
        httpClient.DefaultRequestHeaders.Add("X-Principal-Id", principalId);
        return new RetailPersonaClient(httpClient, JsonOptions);
    }

    public async Task RevokeGrantAsync(string subjectId, string roleId, string resourceId, CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(_adminDbConnStr);
        await conn.OpenAsync(ct);
        await AmbitDbAdmin.RevokeAsync(conn, subjectId, roleId, resourceId, ct);
    }

    public async Task SetResourceActiveAsync(string resourceId, bool isActive, CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(_adminDbConnStr);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "UPDATE ambit.resources SET is_active = $1 WHERE id = $2", conn);
        cmd.Parameters.AddWithValue(isActive);
        cmd.Parameters.AddWithValue(resourceId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> ExecuteNonQueryAsPrincipalAsync(
        string principalId,
        string sql,
        CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(_delegateDbConnStr);
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var bind = new NpgsqlCommand("SELECT ambit.set_principal($1)", conn, tx))
        {
            bind.Parameters.AddWithValue(principalId);
            await bind.ExecuteNonQueryAsync(ct);
        }

        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        var affected = await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return affected;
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
    public async Task<List<Product>> GetProductsAsync(CancellationToken ct = default)
    {
        var resp = await http.GetAsync("/api/products", ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<List<Product>>(jsonOptions, ct))!;
    }

    public async Task<AmbitPage<Product>> GetProductsPageAsync(
        int pageSize,
        AmbitCursor? cursor = null,
        bool descending = false,
        CancellationToken ct = default)
    {
        var url = $"/api/products?pageSize={pageSize}&desc={descending.ToString().ToLowerInvariant()}";
        if (cursor is not null)
            url += $"&cursorPrice={cursor.SortValue.ToString(System.Globalization.CultureInfo.InvariantCulture)}&cursorId={cursor.TieId}";

        var resp = await http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<AmbitPage<Product>>(jsonOptions, ct))!;
    }

    public async Task<List<Product>> GetStoreProductsAsync(long storeId, CancellationToken ct = default)
    {
        var resp = await http.GetAsync($"/api/stores/{storeId}/products", ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<List<Product>>(jsonOptions, ct))!;
    }

    public async Task<(HttpStatusCode Status, Product? Product, string RawBody)> CreateProductAsync(
        long storeId, string sku, string name, double price, string? description = null, CancellationToken ct = default)
    {
        var resp = await http.PostAsJsonAsync(
            $"/api/stores/{storeId}/products",
            new CreateProductRequest(sku, name, price, description),
            ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);
        var product = resp.IsSuccessStatusCode ? JsonSerializer.Deserialize<Product>(raw, jsonOptions) : null;
        return (resp.StatusCode, product, raw);
    }

    public async Task<(HttpStatusCode Status, Product? Product, string RawBody)> UpdatePriceAsync(
        long productId, double newPrice, CancellationToken ct = default)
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
        long productId, string name, string? description = null, CancellationToken ct = default)
    {
        var resp = await http.PatchAsJsonAsync(
            $"/api/products/{productId}",
            new UpdateProductRequest(name, description),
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
}
