using AmbitDb.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Retail.Api.Data;
using Retail.Api.Domain;

var builder = WebApplication.CreateBuilder(args);

// Track 1 Stateless Backend Mode:
// One standard Npgsql connection string (normal app DB owner login), zero RLS policies on
// primary domain queries, and zero per-transaction ambit.set_principal() callbacks.
builder.Services.AddDbContext<RetailDbContext>((sp, options) =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var connectionString = config.GetConnectionString("RetailDb")
        ?? "Host=localhost;Port=5432;Database=ambit_retail;Username=postgres";

    options
        .UseNpgsql(connectionString)
        .UseAmbitDb();
});

var app = builder.Build();

static bool TryGetPrincipalId(HttpContext http, out string principalId)
{
    // Demo stand-in for any AuthN middleware (Clerk, Auth0, Entra ID, Okta, ASP.NET Identity, SqlOS)
    // that validates a JWT/session and exposes the caller's verified principal ID.
    var raw = http.Request.Headers["X-Principal-Id"].ToString();
    if (string.IsNullOrWhiteSpace(raw))
    {
        principalId = string.Empty;
        return false;
    }

    principalId = raw.Trim();
    return true;
}

static IResult ForbiddenResult() =>
    Results.Json(
        new { error = "forbidden", message = "Access denied." },
        statusCode: StatusCodes.Status403Forbidden);

// ============================================================================
// Track 1 — Stateless Authorized Queries & Mutations (Zero RLS Ceremony)
// ============================================================================

app.MapGet("/api/products", async (
    HttpContext http,
    RetailDbContext db,
    int? pageSize,
    string? cursor,
    bool? desc,
    string? category,
    CancellationToken ct) =>
{
    if (!TryGetPrincipalId(http, out var principalId))
        return Results.Unauthorized();

    IQueryable<Product> query = db.Products.AsNoTracking();
    if (!string.IsNullOrWhiteSpace(category))
    {
        var trimmedCategory = category.Trim();
        query = query.Where(p => p.Category == trimmedCategory);
    }

    var isDesc = desc ?? false;
    var ordered = isDesc
        ? query.OrderByDescending(p => p.Price).ThenByDescending(p => p.Id)
        : query.OrderBy(p => p.Price).ThenBy(p => p.Id);

    if (pageSize is > 0)
    {
        // Stateless keyset page: emits WHERE ambit.visible(resource_id, @principalId, 'products.read')
        // and executes via Custom Scan (AmbitSubtreeIndexScan) in ~1 ms.
        var page = await ordered.ToAmbitPageAsync(
            principalId: principalId,
            permission: "products.read",
            pageSize: pageSize.Value,
            cursor: cursor,
            cancellationToken: ct);

        return Results.Ok(page);
    }

    var products = await query
        .WhereAmbitVisible(principalId, "products.read")
        .OrderBy(p => p.Price)
        .ThenBy(p => p.Id)
        .ToListAsync(ct);

    return Results.Ok(products);
});

app.MapGet("/api/stores/{storeId:long}/products", async (
    long storeId,
    HttpContext http,
    RetailDbContext db,
    CancellationToken ct) =>
{
    if (!TryGetPrincipalId(http, out var principalId))
        return Results.Unauthorized();

    var products = await db.Products
        .AsNoTracking()
        .Where(p => p.StoreId == storeId)
        .WhereAmbitVisible(principalId, "products.read")
        .OrderBy(p => p.Price)
        .ThenBy(p => p.Id)
        .ToListAsync(ct);

    return Results.Ok(products);
});

app.MapPost("/api/stores/{storeId:long}/products", async (
    long storeId,
    CreateProductRequest request,
    HttpContext http,
    RetailDbContext db,
    CancellationToken ct) =>
{
    if (!TryGetPrincipalId(http, out var principalId))
        return Results.Unauthorized();

    var store = await db.Stores.AsNoTracking().SingleOrDefaultAsync(s => s.Id == storeId, ct);
    if (store is null || !await db.AllowsAsync(principalId, "stores.read", store.ResourceId, ct))
        return Results.NotFound();

    if (!await db.AllowsAsync(principalId, "products.create", store.ResourceId, ct))
        return ForbiddenResult();

    var product = new Product
    {
        StoreId = storeId,
        Sku = request.Sku,
        Category = string.IsNullOrWhiteSpace(request.Category) ? "General" : request.Category.Trim(),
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
    HttpContext http,
    RetailDbContext db,
    CancellationToken ct) =>
{
    if (!TryGetPrincipalId(http, out var principalId))
        return Results.Unauthorized();

    var product = await db.Products.SingleOrDefaultAsync(p => p.Id == id, ct);
    if (product?.ResourceId is null || !await db.AllowsAsync(principalId, "products.read", product.ResourceId, ct))
        return Results.NotFound();

    if (!await db.AllowsAsync(principalId, "products.update_price", product.ResourceId, ct))
        return ForbiddenResult();

    product.Price = request.Price;
    await db.SaveChangesAsync(ct);
    return Results.Ok(product);
});

app.MapPatch("/api/products/{id:long}", async (
    long id,
    UpdateProductRequest request,
    HttpContext http,
    RetailDbContext db,
    CancellationToken ct) =>
{
    if (!TryGetPrincipalId(http, out var principalId))
        return Results.Unauthorized();

    var product = await db.Products.SingleOrDefaultAsync(p => p.Id == id, ct);
    if (product?.ResourceId is null || !await db.AllowsAsync(principalId, "products.read", product.ResourceId, ct))
        return Results.NotFound();

    if (!await db.AllowsAsync(principalId, "products.update_details", product.ResourceId, ct))
        return ForbiddenResult();

    product.Name = request.Name;
    product.Description = request.Description ?? string.Empty;
    if (!string.IsNullOrWhiteSpace(request.Category))
        product.Category = request.Category.Trim();

    await db.SaveChangesAsync(ct);
    return Results.Ok(product);
});

app.MapDelete("/api/products/{id:long}", async (
    long id,
    HttpContext http,
    RetailDbContext db,
    CancellationToken ct) =>
{
    if (!TryGetPrincipalId(http, out var principalId))
        return Results.Unauthorized();

    var product = await db.Products.SingleOrDefaultAsync(p => p.Id == id, ct);
    if (product?.ResourceId is null || !await db.AllowsAsync(principalId, "products.read", product.ResourceId, ct))
        return Results.NotFound();

    if (!await db.AllowsAsync(principalId, "products.delete", product.ResourceId, ct))
        return ForbiddenResult();

    db.Products.Remove(product);
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
});

// ============================================================================
// Track 1 — Same-Transaction Grants, Group Memberships & LINQ Catalog Queries
// ============================================================================

app.MapGet("/api/grants", async (
    string resourceId,
    HttpContext http,
    RetailDbContext db,
    CancellationToken ct) =>
{
    if (!TryGetPrincipalId(http, out var principalId))
        return Results.Unauthorized();

    if (!await db.AllowsAsync(principalId, "grants.manage", resourceId, ct))
        return ForbiddenResult();

    var grants = await db.AmbitGrants()
        .Where(g => g.ResourceId == resourceId)
        .OrderBy(g => g.SubjectId)
        .ThenBy(g => g.RoleId)
        .ToListAsync(ct);

    return Results.Ok(grants);
});

app.MapPost("/api/grants", async (
    GrantRoleRequest request,
    HttpContext http,
    RetailDbContext db,
    CancellationToken ct) =>
{
    if (!TryGetPrincipalId(http, out var principalId))
        return Results.Unauthorized();

    if (!await db.AllowsAsync(principalId, "grants.manage", request.ResourceId, ct))
        return ForbiddenResult();

    // Auto-creates missing user/group principals in ambit.principals — zero IdP user-sync webhook needed!
    var staged = db.GrantRole(
        subjectId: request.SubjectId,
        resourceId: request.ResourceId,
        roleKey: request.RoleKey,
        validFrom: request.ValidFrom,
        validUntil: request.ValidUntil);

    await db.SaveChangesAsync(ct);

    return Results.Ok(new GrantRoleResponse(
        staged.GrantId ?? string.Empty,
        request.SubjectId,
        request.RoleKey,
        request.ResourceId));
});

app.MapDelete("/api/grants", async (
    string subjectId,
    string roleKey,
    string resourceId,
    HttpContext http,
    RetailDbContext db,
    CancellationToken ct) =>
{
    if (!TryGetPrincipalId(http, out var principalId))
        return Results.Unauthorized();

    if (!await db.AllowsAsync(principalId, "grants.manage", resourceId, ct))
        return ForbiddenResult();

    db.RevokeRole(subjectId, resourceId, roleKey);
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
});

app.MapPost("/api/groups/{groupId}/members", async (
    string groupId,
    AddGroupMemberRequest request,
    HttpContext http,
    RetailDbContext db,
    CancellationToken ct) =>
{
    if (!TryGetPrincipalId(http, out var principalId))
        return Results.Unauthorized();

    if (!await db.AllowsAsync(principalId, "groups.manage", "root:1", ct))
        return ForbiddenResult();

    // Auto-creates both the group principal and member principal if not yet present in ambit.principals!
    db.AddGroupMember(groupId, request.MemberId);
    await db.SaveChangesAsync(ct);

    return Results.Ok(new GroupMemberResponse(groupId, request.MemberId));
});

// ============================================================================
// Track 2A — Per-Principal Postgres Connection Strings (CreatePrincipalLoginAsync)
// ============================================================================

app.MapPost("/api/principals/{targetPrincipalId}/db-login", async (
    string targetPrincipalId,
    MintPrincipalLoginRequest? request,
    HttpContext http,
    RetailDbContext db,
    CancellationToken ct) =>
{
    if (!TryGetPrincipalId(http, out var principalId))
        return Results.Unauthorized();

    var scopeResourceId = string.IsNullOrWhiteSpace(request?.ScopeResourceId)
        ? null
        : request.ScopeResourceId.Trim();
    var readOnly = request?.ReadOnly ?? true;
    var checkTarget = scopeResourceId ?? "root:1";

    if (!await db.AllowsAsync(principalId, "logins.manage", checkTarget, ct))
        return ForbiddenResult();

    var login = await db.CreatePrincipalLoginAsync(
        principalId: targetPrincipalId,
        scopeResourceId: scopeResourceId,
        readOnly: readOnly,
        cancellationToken: ct);

    var baseConnectionString = db.Database.GetConnectionString()
        ?? throw new InvalidOperationException("Database connection string is not configured.");
    var mintedConnectionString = login.BuildConnectionString(baseConnectionString);

    return Results.Ok(new MintedPrincipalLoginResponse(
        login.PrincipalId,
        login.PgRole,
        login.ScopeResourceId,
        readOnly,
        mintedConnectionString));
});

app.MapDelete("/api/principals/{targetPrincipalId}/db-login", async (
    string targetPrincipalId,
    HttpContext http,
    RetailDbContext db,
    CancellationToken ct) =>
{
    if (!TryGetPrincipalId(http, out var principalId))
        return Results.Unauthorized();

    if (!await db.AllowsAsync(principalId, "logins.manage", "root:1", ct))
        return ForbiddenResult();

    var revokedCount = await db.RevokePrincipalLoginAsync(targetPrincipalId, ct);
    return Results.Ok(new RevokedPrincipalLoginResponse(targetPrincipalId, revokedCount));
});

// ============================================================================
// Access Trace Diagnostics & Embedded /ambit Admin Console
// ============================================================================

app.MapGet("/api/access-trace", async (
    string permission,
    string resourceId,
    string? targetPrincipalId,
    HttpContext http,
    RetailDbContext db,
    CancellationToken ct) =>
{
    if (!TryGetPrincipalId(http, out var callerId))
        return Results.Unauthorized();

    var subjectToTrace = string.IsNullOrWhiteSpace(targetPrincipalId) ? callerId : targetPrincipalId.Trim();
    if (!string.Equals(subjectToTrace, callerId, StringComparison.Ordinal)
        && !await db.AllowsAsync(callerId, "grants.manage", resourceId, ct))
    {
        return ForbiddenResult();
    }

    var trace = await db.TraceAccessAsync(subjectToTrace, permission, resourceId, ct);
    return Results.Ok(trace);
});

app.MapAmbitDashboard<RetailDbContext>("/ambit", options =>
{
    options.Title = "Retail AmbitDB Console";
    options.AuthorizationCallback = async http =>
    {
        if (!TryGetPrincipalId(http, out var callerId))
            return false;

        var db = http.RequestServices.GetRequiredService<RetailDbContext>();
        return await db.AllowsAsync(callerId, "grants.manage", "root:1", http.RequestAborted);
    };
});

app.Run();

public sealed record CreateProductRequest(
    string Sku,
    string Name,
    double Price,
    string? Description = null,
    string? Category = null);

public sealed record UpdatePriceRequest(double Price);

public sealed record UpdateProductRequest(
    string Name,
    string? Description = null,
    string? Category = null);

public sealed record GrantRoleRequest(
    string SubjectId,
    string RoleKey,
    string ResourceId,
    DateTimeOffset? ValidFrom = null,
    DateTimeOffset? ValidUntil = null);

public sealed record GrantRoleResponse(
    string GrantId,
    string SubjectId,
    string RoleKey,
    string ResourceId);

public sealed record AddGroupMemberRequest(string MemberId);

public sealed record GroupMemberResponse(string GroupId, string MemberId);

public sealed record MintPrincipalLoginRequest(
    string? ScopeResourceId = null,
    bool ReadOnly = true);

public sealed record MintedPrincipalLoginResponse(
    string PrincipalId,
    string PgRole,
    string? ScopeResourceId,
    bool ReadOnly,
    string ConnectionString);

public sealed record RevokedPrincipalLoginResponse(
    string PrincipalId,
    int RevokedCount);

public partial class Program;
