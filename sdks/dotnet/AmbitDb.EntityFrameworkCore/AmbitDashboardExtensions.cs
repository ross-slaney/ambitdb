using System.Net;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using NpgsqlTypes;

namespace AmbitDb.EntityFrameworkCore;

/// <summary>
/// Configuration options for the embedded AmbitDB Administration &amp; Access-Trace Console
/// mounted via <see cref="AmbitDashboardEndpointRouteBuilderExtensions.MapAmbitDashboard{TDbContext}"/>.
/// </summary>
public sealed class AmbitDashboardOptions
{
    /// <summary>
    /// Console title displayed in the browser tab and top navigation bar.
    /// </summary>
    public string Title { get; set; } = "AmbitDB Console";

    /// <summary>
    /// Asynchronous authorization predicate evaluated on every dashboard HTML and JSON API request.
    /// When <see langword="null"/> (default), access is permitted <b>only</b> when
    /// <see cref="HostEnvironmentEnvExtensions.IsDevelopment"/> is <see langword="true"/> and fails closed with
    /// <c>403 Forbidden</c> in all non-Development environments.
    /// </summary>
    public Func<HttpContext, Task<bool>>? AuthorizationCallback { get; set; }

    /// <summary>
    /// Optional CSP <c>frame-ancestors</c> value (for example <c>'self' https://admin.example.com</c>) allowing
    /// authorized host admin shells to embed <c>/ambit</c> inside an <c>&lt;iframe&gt;</c>. When <see langword="null"/>
    /// or empty, defaults to <c>'self'</c>.
    /// </summary>
    public string? FrameAncestors { get; set; }

    /// <summary>
    /// When <see langword="true"/>, emits <c>Cross-Origin-Embedder-Policy: require-corp</c> and
    /// <c>Cross-Origin-Resource-Policy: same-site</c> headers so cross-origin isolated host shells can embed
    /// the console inside an <c>&lt;iframe&gt;</c>.
    /// </summary>
    public bool EnableCrossOriginIsolationHeaders { get; set; }
}

public static class AmbitDashboardEndpointRouteBuilderExtensions
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal sealed class DashboardStatsRow
    {
        public long TotalResources { get; set; }
        public long TotalPrincipals { get; set; }
        public long TotalRoles { get; set; }
        public long TotalActiveGrants { get; set; }
    }

    internal sealed class TreeNodeRow
    {
        public string Id { get; set; } = string.Empty;
        public string? ParentId { get; set; }
        public string ResourceType { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool IsActive { get; set; }
        public long ChildCount { get; set; }
        public long ActiveGrantCount { get; set; }
    }

    internal sealed class ResourceDetailRow
    {
        public string Id { get; set; } = string.Empty;
        public string? ParentId { get; set; }
        public string ResourceType { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool IsActive { get; set; }
        public long Tin { get; set; }
        public long Tout { get; set; }
        public long ChildCount { get; set; }
        public long DescendantCount { get; set; }
    }

    internal sealed class ResourceGrantRow
    {
        public string Id { get; set; } = string.Empty;
        public string SubjectId { get; set; } = string.Empty;
        public string SubjectType { get; set; } = string.Empty;
        public string SubjectDisplayName { get; set; } = string.Empty;
        public bool SubjectIsActive { get; set; }
        public string RoleId { get; set; } = string.Empty;
        public string RoleName { get; set; } = string.Empty;
        public string GrantedOnResourceId { get; set; } = string.Empty;
        public string GrantedOnResourceType { get; set; } = string.Empty;
        public bool IsInherited { get; set; }
        public bool IsActiveNow { get; set; }
        public DateTimeOffset? ValidFrom { get; set; }
        public DateTimeOffset? ValidUntil { get; set; }
    }

    internal sealed class PrincipalListItemRow
    {
        public string Id { get; set; } = string.Empty;
        public string PrincipalType { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public bool IsActive { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public bool IsExpired { get; set; }
        public long GroupCount { get; set; }
        public long MemberCount { get; set; }
        public long DirectGrantCount { get; set; }
    }

    internal sealed class PrincipalSummaryRow
    {
        public string Id { get; set; } = string.Empty;
        public string PrincipalType { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public bool IsActive { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public bool IsExpired { get; set; }
    }

    internal sealed class PrincipalGrantRow
    {
        public string Id { get; set; } = string.Empty;
        public string SubjectId { get; set; } = string.Empty;
        public string RoleId { get; set; } = string.Empty;
        public string RoleName { get; set; } = string.Empty;
        public string ResourceId { get; set; } = string.Empty;
        public string ResourceType { get; set; } = string.Empty;
        public string ResourceName { get; set; } = string.Empty;
        public bool IsActiveNow { get; set; }
        public DateTimeOffset? ValidFrom { get; set; }
        public DateTimeOffset? ValidUntil { get; set; }
    }

    internal sealed class RoleSummaryRow
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public long ActiveGrantCount { get; set; }
        public long TotalGrantCount { get; set; }
    }

    internal sealed class RolePermissionJoinRow
    {
        public string RoleId { get; set; } = string.Empty;
        public string PermissionId { get; set; } = string.Empty;
        public string? ResourceType { get; set; }
    }

    internal sealed class PermissionSummaryRow
    {
        public string Id { get; set; } = string.Empty;
        public string? ResourceType { get; set; }
        public long RoleCount { get; set; }
    }

    internal sealed class ResourceTypeSummaryRow
    {
        public string Id { get; set; } = string.Empty;
        public string[] AllowedParents { get; set; } = [];
        public long ResourceCount { get; set; }
    }

    /// <summary>
    /// Mounts the self-contained AmbitDB Administration &amp; Access-Trace Console (HTML + JSON inspection endpoints)
    /// under <paramref name="pathPrefix"/> (default <c>/ambit</c>).
    /// </summary>
    public static RouteGroupBuilder MapAmbitDashboard<TDbContext>(
        this IEndpointRouteBuilder endpoints,
        string pathPrefix = "/ambit",
        Action<AmbitDashboardOptions>? configure = null)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var normalizedPrefix = NormalizePrefix(pathPrefix);
        var options = new AmbitDashboardOptions();
        configure?.Invoke(options);

        var group = endpoints.MapGroup(normalizedPrefix);
        group.ExcludeFromDescription();

        group.AddEndpointFilter(async (invocationContext, next) =>
        {
            var http = invocationContext.HttpContext;
            ApplyCommonHeaders(http, options);

            if (!await IsAuthorizedAsync(http, options).ConfigureAwait(false))
            {
                return Results.Json(
                    new
                    {
                        error = "forbidden",
                        message = "Access to AmbitDB Console is forbidden."
                    },
                    options: JsonOptions,
                    statusCode: StatusCodes.Status403Forbidden);
            }

            return await next(invocationContext).ConfigureAwait(false);
        });

        Func<HttpContext, IResult> serveIndex = (HttpContext http) =>
        {
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            var frameAncestors = string.IsNullOrWhiteSpace(options.FrameAncestors)
                ? "'self'"
                : options.FrameAncestors.Trim();

            http.Response.Headers["Content-Security-Policy"] =
                $"default-src 'self'; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'; img-src 'self' data:; connect-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors {frameAncestors}";

            var apiBase = (http.Request.PathBase.Value ?? string.Empty) + normalizedPrefix;
            var html = BuildConsoleHtml(options.Title, apiBase, nonce);
            return Results.Content(html, "text/html; charset=utf-8");
        };

        group.MapGet("", serveIndex);

        group.MapGet("/api/tree", async (HttpContext http, CancellationToken ct) =>
        {
            var db = http.RequestServices.GetRequiredService<TDbContext>();
            var parentId = http.Request.Query["parentId"].ToString();
            var search = http.Request.Query["search"].ToString();
            var limitRaw = http.Request.Query["limit"].ToString();
            var limit = int.TryParse(limitRaw, out var parsedLimit) ? Math.Clamp(parsedLimit, 1, 500) : 200;

            DashboardStatsRow? stats = null;
            if (string.IsNullOrWhiteSpace(parentId) && string.IsNullOrWhiteSpace(search))
            {
                var statRows = await db.Database
                    .SqlQueryRaw<DashboardStatsRow>(
                        """
                        SELECT
                            (SELECT count(*) FROM ambit.resources) AS "TotalResources",
                            (SELECT count(*) FROM ambit.principals) AS "TotalPrincipals",
                            (SELECT count(*) FROM ambit.roles) AS "TotalRoles",
                            (SELECT count(*) FROM ambit.grants g
                             WHERE (g.valid_from IS NULL OR g.valid_from <= pg_catalog.now())
                               AND (g.valid_until IS NULL OR g.valid_until > pg_catalog.now())) AS "TotalActiveGrants"
                        """)
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                stats = statRows.FirstOrDefault() ?? new DashboardStatsRow();
            }

            List<TreeNodeRow> nodes;
            if (!string.IsNullOrWhiteSpace(search))
            {
                var pattern = $"%{search.Trim()}%";
                nodes = await db.Database
                    .SqlQueryRaw<TreeNodeRow>(
                        """
                        SELECT
                            r.id AS "Id",
                            r.parent_id AS "ParentId",
                            r.resource_type AS "ResourceType",
                            r.name AS "Name",
                            r.is_active AS "IsActive",
                            (SELECT count(*) FROM ambit.resources c WHERE c.parent_id = r.id) AS "ChildCount",
                            (SELECT count(*) FROM ambit.grants g
                             WHERE g.resource_id = r.id
                               AND (g.valid_from IS NULL OR g.valid_from <= pg_catalog.now())
                               AND (g.valid_until IS NULL OR g.valid_until > pg_catalog.now())) AS "ActiveGrantCount"
                        FROM ambit.resources r
                        WHERE r.id ILIKE @p_q
                           OR r.name ILIKE @p_q
                           OR r.resource_type ILIKE @p_q
                        ORDER BY r.tin ASC
                        LIMIT @p_limit
                        """,
                        new NpgsqlParameter("p_q", NpgsqlDbType.Text) { Value = pattern },
                        new NpgsqlParameter("p_limit", NpgsqlDbType.Integer) { Value = limit })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
            }
            else if (string.IsNullOrWhiteSpace(parentId))
            {
                nodes = await db.Database
                    .SqlQueryRaw<TreeNodeRow>(
                        """
                        SELECT
                            r.id AS "Id",
                            r.parent_id AS "ParentId",
                            r.resource_type AS "ResourceType",
                            r.name AS "Name",
                            r.is_active AS "IsActive",
                            (SELECT count(*) FROM ambit.resources c WHERE c.parent_id = r.id) AS "ChildCount",
                            (SELECT count(*) FROM ambit.grants g
                             WHERE g.resource_id = r.id
                               AND (g.valid_from IS NULL OR g.valid_from <= pg_catalog.now())
                               AND (g.valid_until IS NULL OR g.valid_until > pg_catalog.now())) AS "ActiveGrantCount"
                        FROM ambit.resources r
                        WHERE r.parent_id IS NULL
                        ORDER BY r.tin ASC
                        LIMIT @p_limit
                        """,
                        new NpgsqlParameter("p_limit", NpgsqlDbType.Integer) { Value = limit })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
            }
            else
            {
                nodes = await db.Database
                    .SqlQueryRaw<TreeNodeRow>(
                        """
                        SELECT
                            r.id AS "Id",
                            r.parent_id AS "ParentId",
                            r.resource_type AS "ResourceType",
                            r.name AS "Name",
                            r.is_active AS "IsActive",
                            (SELECT count(*) FROM ambit.resources c WHERE c.parent_id = r.id) AS "ChildCount",
                            (SELECT count(*) FROM ambit.grants g
                             WHERE g.resource_id = r.id
                               AND (g.valid_from IS NULL OR g.valid_from <= pg_catalog.now())
                               AND (g.valid_until IS NULL OR g.valid_until > pg_catalog.now())) AS "ActiveGrantCount"
                        FROM ambit.resources r
                        WHERE r.parent_id = @p_parent
                        ORDER BY r.tin ASC
                        LIMIT @p_limit
                        """,
                        new NpgsqlParameter("p_parent", NpgsqlDbType.Text) { Value = parentId.Trim() },
                        new NpgsqlParameter("p_limit", NpgsqlDbType.Integer) { Value = limit })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
            }

            return Results.Json(new { stats, nodes }, JsonOptions);
        });

        group.MapGet("/api/resource", async (HttpContext http, CancellationToken ct) =>
        {
            var db = http.RequestServices.GetRequiredService<TDbContext>();
            var id = http.Request.Query["id"].ToString();
            if (string.IsNullOrWhiteSpace(id))
                return Results.Json(new { error = "Missing required 'id' query parameter." }, JsonOptions, statusCode: 400);

            var targetId = id.Trim();
            var detailRows = await db.Database
                .SqlQueryRaw<ResourceDetailRow>(
                    """
                    SELECT
                        r.id AS "Id",
                        r.parent_id AS "ParentId",
                        r.resource_type AS "ResourceType",
                        r.name AS "Name",
                        r.is_active AS "IsActive",
                        r.tin AS "Tin",
                        r.tout AS "Tout",
                        (SELECT count(*) FROM ambit.resources c WHERE c.parent_id = r.id) AS "ChildCount",
                        (SELECT count(*) FROM ambit.resources d WHERE d.tin > r.tin AND d.tout <= r.tout) AS "DescendantCount"
                    FROM ambit.resources r
                    WHERE r.id = @p_id
                    """,
                    new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = targetId })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            if (detailRows.Count == 0)
                return Results.Json(new { error = "not_found", message = $"Resource '{targetId}' not found." }, JsonOptions, statusCode: 404);

            var ancRows = await db.Database
                .SqlQueryRaw<AmbitAccessTraceExtensions.TraceAncestorRow>(
                    """
                    SELECT
                        anc.id AS "ResourceId",
                        anc.parent_id AS "ParentId",
                        anc.resource_type AS "ResourceType",
                        anc.name AS "Name",
                        anc.is_active AS "IsActive"
                    FROM ambit.resources target
                    JOIN ambit.resources anc
                      ON anc.tin <= target.tin
                     AND anc.tout >= target.tout
                    WHERE target.id = @p_id
                    ORDER BY anc.tin ASC
                    """,
                    new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = targetId })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var ancestors = ancRows
                .Select((r, idx) => new AmbitTraceAncestor(r.ResourceId, r.ParentId, r.ResourceType, r.Name, r.IsActive, idx))
                .ToList();

            var grants = await db.Database
                .SqlQueryRaw<ResourceGrantRow>(
                    """
                    SELECT
                        g.id AS "Id",
                        g.subject_id AS "SubjectId",
                        COALESCE(p.principal_type, 'user') AS "SubjectType",
                        COALESCE(p.display_name, g.subject_id) AS "SubjectDisplayName",
                        COALESCE(p.is_active AND (p.expires_at IS NULL OR p.expires_at > pg_catalog.now()), false) AS "SubjectIsActive",
                        g.role_id AS "RoleId",
                        COALESCE(NULLIF(rl.name, ''), g.role_id) AS "RoleName",
                        g.resource_id AS "GrantedOnResourceId",
                        anc.resource_type AS "GrantedOnResourceType",
                        (g.resource_id <> @p_id) AS "IsInherited",
                        ((g.valid_from IS NULL OR g.valid_from <= pg_catalog.now())
                         AND (g.valid_until IS NULL OR g.valid_until > pg_catalog.now())
                         AND COALESCE(p.is_active AND (p.expires_at IS NULL OR p.expires_at > pg_catalog.now()), false)) AS "IsActiveNow",
                        g.valid_from AS "ValidFrom",
                        g.valid_until AS "ValidUntil"
                    FROM ambit.resources target
                    JOIN ambit.resources anc
                      ON anc.tin <= target.tin
                     AND anc.tout >= target.tout
                    JOIN ambit.grants g
                      ON g.resource_id = anc.id
                    LEFT JOIN ambit.principals p
                      ON p.id = g.subject_id
                    LEFT JOIN ambit.roles rl
                      ON rl.id = g.role_id
                    WHERE target.id = @p_id
                    ORDER BY CASE WHEN g.resource_id = @p_id THEN 0 ELSE 1 END,
                             anc.tin DESC,
                             g.subject_id ASC,
                             g.role_id ASC
                    """,
                    new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = targetId })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            return Results.Json(new
            {
                resource = detailRows[0],
                ancestors,
                grants
            }, JsonOptions);
        });

        async Task<IResult> InspectSinglePrincipalAsync(string principalId, TDbContext db, CancellationToken ct)
        {
            var normId = principalId.Trim();
            var pRows = await db.Database
                .SqlQueryRaw<PrincipalSummaryRow>(
                    """
                    SELECT
                        p.id AS "Id",
                        p.principal_type AS "PrincipalType",
                        p.display_name AS "DisplayName",
                        p.is_active AS "IsActive",
                        p.expires_at AS "ExpiresAt",
                        COALESCE(p.expires_at <= pg_catalog.now(), false) AS "IsExpired"
                    FROM ambit.principals p
                    WHERE p.id = @p_id
                    """,
                    new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = normId })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            if (pRows.Count == 0)
                return Results.Json(new { error = "not_found", message = $"Principal '{normId}' not found." }, JsonOptions, statusCode: 404);

            var directGroups = await db.Database
                .SqlQueryRaw<PrincipalSummaryRow>(
                    """
                    SELECT
                        gp.id AS "Id",
                        gp.principal_type AS "PrincipalType",
                        gp.display_name AS "DisplayName",
                        gp.is_active AS "IsActive",
                        gp.expires_at AS "ExpiresAt",
                        COALESCE(gp.expires_at <= pg_catalog.now(), false) AS "IsExpired"
                    FROM ambit.group_members gm
                    JOIN ambit.principals gp ON gp.id = gm.group_id
                    WHERE gm.member_id = @p_id
                    ORDER BY gp.id ASC
                    """,
                    new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = normId })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var effectiveGroups = await db.Database
                .SqlQueryRaw<string>(
                    """
                    WITH RECURSIVE eff_groups(gid) AS (
                        SELECT gm.group_id
                        FROM ambit.group_members gm
                        JOIN ambit.principals self_p
                          ON self_p.id = gm.member_id
                         AND self_p.is_active
                         AND (self_p.expires_at IS NULL OR self_p.expires_at > pg_catalog.now())
                        JOIN ambit.principals gp
                          ON gp.id = gm.group_id
                         AND gp.is_active
                         AND (gp.expires_at IS NULL OR gp.expires_at > pg_catalog.now())
                        WHERE gm.member_id = @p_id
                        UNION
                        SELECT gm2.group_id
                        FROM ambit.group_members gm2
                        JOIN eff_groups eg ON eg.gid = gm2.member_id
                        JOIN ambit.principals gp2
                          ON gp2.id = gm2.group_id
                         AND gp2.is_active
                         AND (gp2.expires_at IS NULL OR gp2.expires_at > pg_catalog.now())
                    )
                    SELECT eg.gid AS "Value"
                    FROM eff_groups eg
                    ORDER BY eg.gid
                    """,
                    new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = normId })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var members = await db.Database
                .SqlQueryRaw<PrincipalSummaryRow>(
                    """
                    SELECT
                        mp.id AS "Id",
                        mp.principal_type AS "PrincipalType",
                        mp.display_name AS "DisplayName",
                        mp.is_active AS "IsActive",
                        mp.expires_at AS "ExpiresAt",
                        COALESCE(mp.expires_at <= pg_catalog.now(), false) AS "IsExpired"
                    FROM ambit.group_members gm
                    JOIN ambit.principals mp ON mp.id = gm.member_id
                    WHERE gm.group_id = @p_id
                    ORDER BY mp.id ASC
                    """,
                    new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = normId })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var directGrants = await db.Database
                .SqlQueryRaw<PrincipalGrantRow>(
                    """
                    SELECT
                        g.id AS "Id",
                        g.subject_id AS "SubjectId",
                        g.role_id AS "RoleId",
                        COALESCE(NULLIF(rl.name, ''), g.role_id) AS "RoleName",
                        g.resource_id AS "ResourceId",
                        COALESCE(r.resource_type, '') AS "ResourceType",
                        COALESCE(r.name, '') AS "ResourceName",
                        ((g.valid_from IS NULL OR g.valid_from <= pg_catalog.now())
                         AND (g.valid_until IS NULL OR g.valid_until > pg_catalog.now())
                         AND COALESCE(r.is_active, false)) AS "IsActiveNow",
                        g.valid_from AS "ValidFrom",
                        g.valid_until AS "ValidUntil"
                    FROM ambit.grants g
                    LEFT JOIN ambit.roles rl ON rl.id = g.role_id
                    LEFT JOIN ambit.resources r ON r.id = g.resource_id
                    WHERE g.subject_id = @p_id
                    ORDER BY g.resource_id ASC, g.role_id ASC
                    """,
                    new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = normId })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var inheritedGroupGrants = new List<object>();
            if (effectiveGroups.Count > 0)
            {
                var groupGrantRows = await db.Database
                    .SqlQueryRaw<PrincipalGrantRow>(
                        """
                        SELECT
                            g.id AS "Id",
                            g.subject_id AS "SubjectId",
                            g.role_id AS "RoleId",
                            COALESCE(NULLIF(rl.name, ''), g.role_id) AS "RoleName",
                            g.resource_id AS "ResourceId",
                            COALESCE(r.resource_type, '') AS "ResourceType",
                            COALESCE(r.name, '') AS "ResourceName",
                            ((g.valid_from IS NULL OR g.valid_from <= pg_catalog.now())
                             AND (g.valid_until IS NULL OR g.valid_until > pg_catalog.now())
                             AND COALESCE(r.is_active, false)) AS "IsActiveNow",
                            g.valid_from AS "ValidFrom",
                            g.valid_until AS "ValidUntil"
                        FROM ambit.grants g
                        LEFT JOIN ambit.roles rl ON rl.id = g.role_id
                        LEFT JOIN ambit.resources r ON r.id = g.resource_id
                        WHERE g.subject_id = ANY(@p_groups)
                        ORDER BY g.subject_id ASC, g.resource_id ASC, g.role_id ASC
                        """,
                        new NpgsqlParameter("p_groups", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = effectiveGroups.ToArray() })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

                foreach (var gg in groupGrantRows)
                {
                    inheritedGroupGrants.Add(new
                    {
                        id = gg.Id,
                        viaGroupId = gg.SubjectId,
                        roleId = gg.RoleId,
                        roleName = gg.RoleName,
                        resourceId = gg.ResourceId,
                        resourceType = gg.ResourceType,
                        resourceName = gg.ResourceName,
                        isActiveNow = gg.IsActiveNow,
                        validFrom = gg.ValidFrom,
                        validUntil = gg.ValidUntil
                    });
                }
            }

            return Results.Json(new
            {
                principal = pRows[0],
                directGroups,
                effectiveGroups,
                members,
                directGrants,
                inheritedGroupGrants
            }, JsonOptions);
        }

        group.MapGet("/api/principal", async (HttpContext http, CancellationToken ct) =>
        {
            var db = http.RequestServices.GetRequiredService<TDbContext>();
            var id = http.Request.Query["id"].ToString();
            if (string.IsNullOrWhiteSpace(id))
                return Results.Json(new { error = "Missing required 'id' query parameter." }, JsonOptions, statusCode: 400);

            return await InspectSinglePrincipalAsync(id, db, ct).ConfigureAwait(false);
        });

        group.MapGet("/api/principals", async (HttpContext http, CancellationToken ct) =>
        {
            var db = http.RequestServices.GetRequiredService<TDbContext>();
            var id = http.Request.Query["id"].ToString();
            if (!string.IsNullOrWhiteSpace(id))
                return await InspectSinglePrincipalAsync(id, db, ct).ConfigureAwait(false);

            var search = http.Request.Query["search"].ToString();
            var type = http.Request.Query["type"].ToString();
            var limitRaw = http.Request.Query["limit"].ToString();
            var limit = int.TryParse(limitRaw, out var parsedLimit) ? Math.Clamp(parsedLimit, 1, 500) : 200;

            var hasSearch = !string.IsNullOrWhiteSpace(search);
            var hasType = !string.IsNullOrWhiteSpace(type);
            var pattern = hasSearch ? $"%{search.Trim()}%" : "%";
            var normType = hasType ? type.Trim() : string.Empty;

            var items = await db.Database
                .SqlQueryRaw<PrincipalListItemRow>(
                    """
                    SELECT
                        p.id AS "Id",
                        p.principal_type AS "PrincipalType",
                        p.display_name AS "DisplayName",
                        p.is_active AS "IsActive",
                        p.expires_at AS "ExpiresAt",
                        COALESCE(p.expires_at <= pg_catalog.now(), false) AS "IsExpired",
                        (SELECT count(*) FROM ambit.group_members gm WHERE gm.member_id = p.id) AS "GroupCount",
                        (SELECT count(*) FROM ambit.group_members gm WHERE gm.group_id = p.id) AS "MemberCount",
                        (SELECT count(*) FROM ambit.grants g WHERE g.subject_id = p.id) AS "DirectGrantCount"
                    FROM ambit.principals p
                    WHERE (@p_has_type = false OR p.principal_type = @p_type)
                      AND (@p_has_search = false OR p.id ILIKE @p_q OR p.display_name ILIKE @p_q)
                    ORDER BY p.principal_type ASC, p.id ASC
                    LIMIT @p_limit
                    """,
                    new NpgsqlParameter("p_has_type", NpgsqlDbType.Boolean) { Value = hasType },
                    new NpgsqlParameter("p_type", NpgsqlDbType.Text) { Value = normType },
                    new NpgsqlParameter("p_has_search", NpgsqlDbType.Boolean) { Value = hasSearch },
                    new NpgsqlParameter("p_q", NpgsqlDbType.Text) { Value = pattern },
                    new NpgsqlParameter("p_limit", NpgsqlDbType.Integer) { Value = limit })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            return Results.Json(new { items }, JsonOptions);
        });

        group.MapGet("/api/roles", async (HttpContext http, CancellationToken ct) =>
        {
            var db = http.RequestServices.GetRequiredService<TDbContext>();
            var roleRows = await db.Database
                .SqlQueryRaw<RoleSummaryRow>(
                    """
                    SELECT
                        rl.id AS "Id",
                        rl.name AS "Name",
                        (SELECT count(*) FROM ambit.grants g
                         WHERE g.role_id = rl.id
                           AND (g.valid_from IS NULL OR g.valid_from <= pg_catalog.now())
                           AND (g.valid_until IS NULL OR g.valid_until > pg_catalog.now())) AS "ActiveGrantCount",
                        (SELECT count(*) FROM ambit.grants g WHERE g.role_id = rl.id) AS "TotalGrantCount"
                    FROM ambit.roles rl
                    ORDER BY rl.id ASC
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var rpRows = await db.Database
                .SqlQueryRaw<RolePermissionJoinRow>(
                    """
                    SELECT
                        rp.role_id AS "RoleId",
                        rp.permission_id AS "PermissionId",
                        pm.resource_type AS "ResourceType"
                    FROM ambit.role_permissions rp
                    LEFT JOIN ambit.permissions pm ON pm.id = rp.permission_id
                    ORDER BY rp.role_id ASC, rp.permission_id ASC
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var permsByRole = rpRows
                .GroupBy(x => x.RoleId, StringComparer.Ordinal)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(x => new { id = x.PermissionId, resourceType = x.ResourceType }).ToArray(),
                    StringComparer.Ordinal);

            var roles = roleRows.Select(r => new
            {
                id = r.Id,
                name = r.Name,
                activeGrantCount = r.ActiveGrantCount,
                totalGrantCount = r.TotalGrantCount,
                permissions = permsByRole.TryGetValue(r.Id, out var list) ? list : []
            }).ToList();

            var permissions = await db.Database
                .SqlQueryRaw<PermissionSummaryRow>(
                    """
                    SELECT
                        pm.id AS "Id",
                        pm.resource_type AS "ResourceType",
                        (SELECT count(*) FROM ambit.role_permissions rp WHERE rp.permission_id = pm.id) AS "RoleCount"
                    FROM ambit.permissions pm
                    ORDER BY pm.id ASC
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var resourceTypes = await db.Database
                .SqlQueryRaw<ResourceTypeSummaryRow>(
                    """
                    SELECT
                        rt.id AS "Id",
                        rt.allowed_parents AS "AllowedParents",
                        (SELECT count(*) FROM ambit.resources r WHERE r.resource_type = rt.id) AS "ResourceCount"
                    FROM ambit.resource_types rt
                    ORDER BY rt.id ASC
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            return Results.Json(new
            {
                roles,
                permissions,
                resourceTypes
            }, JsonOptions);
        });

        group.MapGet("/api/trace", async (HttpContext http, CancellationToken ct) =>
        {
            var db = http.RequestServices.GetRequiredService<TDbContext>();
            var principalId = http.Request.Query["principalId"].ToString();
            var permission = http.Request.Query["permission"].ToString();
            var resourceId = http.Request.Query["resourceId"].ToString();

            if (string.IsNullOrWhiteSpace(principalId)
                || string.IsNullOrWhiteSpace(permission)
                || string.IsNullOrWhiteSpace(resourceId))
            {
                return Results.Json(
                    new
                    {
                        error = "bad_request",
                        message = "Query parameters 'principalId', 'permission', and 'resourceId' are required."
                    },
                    JsonOptions,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var trace = await db.TraceAccessAsync(principalId, permission, resourceId, ct).ConfigureAwait(false);
            return Results.Json(trace, JsonOptions);
        });

        return group;
    }

    private static string NormalizePrefix(string pathPrefix)
    {
        if (string.IsNullOrWhiteSpace(pathPrefix))
            return "/ambit";

        var trimmed = pathPrefix.Trim();
        if (!trimmed.StartsWith('/'))
            trimmed = "/" + trimmed;

        if (trimmed.Length > 1)
            trimmed = trimmed.TrimEnd('/');

        return trimmed;
    }

    private static void ApplyCommonHeaders(HttpContext http, AmbitDashboardOptions options)
    {
        http.Response.Headers["Cache-Control"] = "no-store";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";

        if (options.EnableCrossOriginIsolationHeaders)
        {
            http.Response.Headers["Cross-Origin-Embedder-Policy"] = "require-corp";
            http.Response.Headers["Cross-Origin-Resource-Policy"] = "same-site";
        }
    }

    private static async ValueTask<bool> IsAuthorizedAsync(HttpContext http, AmbitDashboardOptions options)
    {
        if (options.AuthorizationCallback is not null)
            return await options.AuthorizationCallback(http).ConfigureAwait(false);

        var env = http.RequestServices.GetService<IHostEnvironment>();
        return env?.IsDevelopment() == true;
    }

    private static string BuildConsoleHtml(string title, string apiBase, string nonce)
    {
        var encodedTitle = HtmlEncoder.Default.Encode(string.IsNullOrWhiteSpace(title) ? "AmbitDB Console" : title);
        var configJson = JsonSerializer.Serialize(new { apiBase, title }, JsonOptions)
            .Replace("</", "<\\/", StringComparison.Ordinal);

        return $$"""
<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>{{encodedTitle}}</title>
  <style nonce="{{nonce}}">
    :root {
      color-scheme: dark light;
      --bg: #0b0f19;
      --bg-elev: #111827;
      --bg-card: #161f33;
      --bg-hover: #1e293b;
      --border: #26334d;
      --text: #f1f5f9;
      --text-muted: #94a3b8;
      --accent: #38bdf8;
      --accent-soft: rgba(56, 189, 248, 0.14);
      --ok: #10b981;
      --ok-soft: rgba(16, 185, 129, 0.15);
      --err: #f43f5e;
      --err-soft: rgba(244, 63, 94, 0.15);
      --warn: #f59e0b;
      --warn-soft: rgba(245, 158, 11, 0.15);
      --mono: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, "Liberation Mono", monospace;
      --sans: -apple-system, BlinkMacSystemFont, "Segoe UI", Inter, Roboto, Helvetica, Arial, sans-serif;
    }
    @media (prefers-color-scheme: light) {
      :root:not([data-theme="dark"]) {
        --bg: #f8fafc;
        --bg-elev: #ffffff;
        --bg-card: #ffffff;
        --bg-hover: #f1f5f9;
        --border: #e2e8f0;
        --text: #0f172a;
        --text-muted: #64748b;
        --accent: #0284c7;
        --accent-soft: rgba(2, 132, 199, 0.11);
        --ok: #059669;
        --ok-soft: rgba(5, 150, 105, 0.12);
        --err: #e11d48;
        --err-soft: rgba(225, 29, 72, 0.11);
        --warn: #d97706;
        --warn-soft: rgba(217, 119, 6, 0.12);
      }
    }
    :root[data-theme="light"] {
      --bg: #f8fafc;
      --bg-elev: #ffffff;
      --bg-card: #ffffff;
      --bg-hover: #f1f5f9;
      --border: #e2e8f0;
      --text: #0f172a;
      --text-muted: #64748b;
      --accent: #0284c7;
      --accent-soft: rgba(2, 132, 199, 0.11);
      --ok: #059669;
      --ok-soft: rgba(5, 150, 105, 0.12);
      --err: #e11d48;
      --err-soft: rgba(225, 29, 72, 0.11);
      --warn: #d97706;
      --warn-soft: rgba(217, 119, 6, 0.12);
    }
    * { box-sizing: border-box; }
    body {
      margin: 0;
      font-family: var(--sans);
      background: var(--bg);
      color: var(--text);
      font-size: 14px;
      line-height: 1.45;
    }
    .topbar {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 16px;
      padding: 12px 20px;
      background: var(--bg-elev);
      border-bottom: 1px solid var(--border);
      flex-wrap: wrap;
    }
    .brand {
      display: flex;
      align-items: center;
      gap: 10px;
      font-weight: 700;
      font-size: 16px;
      letter-spacing: -0.01em;
    }
    .brand-dot {
      width: 10px;
      height: 10px;
      border-radius: 50%;
      background: var(--accent);
      box-shadow: 0 0 10px var(--accent);
    }
    .stats-bar {
      display: flex;
      align-items: center;
      gap: 10px;
      flex-wrap: wrap;
    }
    .stat-pill {
      font-size: 12px;
      padding: 4px 10px;
      border-radius: 999px;
      background: var(--bg-card);
      border: 1px solid var(--border);
      color: var(--text-muted);
    }
    .stat-pill strong { color: var(--text); font-family: var(--mono); margin-right: 4px; }
    .tabs {
      display: flex;
      gap: 6px;
      padding: 10px 20px 0;
      background: var(--bg-elev);
      border-bottom: 1px solid var(--border);
      overflow-x: auto;
    }
    .tab-btn {
      appearance: none;
      background: transparent;
      border: none;
      border-bottom: 2px solid transparent;
      color: var(--text-muted);
      font-family: inherit;
      font-size: 13px;
      font-weight: 600;
      padding: 9px 14px;
      cursor: pointer;
      white-space: nowrap;
    }
    .tab-btn:hover { color: var(--text); }
    .tab-btn.active {
      color: var(--accent);
      border-bottom-color: var(--accent);
    }
    .btn {
      appearance: none;
      background: var(--bg-card);
      border: 1px solid var(--border);
      color: var(--text);
      font-family: inherit;
      font-size: 12px;
      font-weight: 600;
      padding: 6px 12px;
      border-radius: 6px;
      cursor: pointer;
    }
    .btn:hover { background: var(--bg-hover); }
    .btn-primary {
      background: var(--accent);
      border-color: var(--accent);
      color: #fff;
    }
    .btn-primary:hover { opacity: 0.92; background: var(--accent); }
    .view { display: none; padding: 16px 20px; }
    .view.active { display: block; }
    .split {
      display: grid;
      grid-template-columns: minmax(310px, 420px) 1fr;
      gap: 16px;
      align-items: start;
    }
    @media (max-width: 880px) {
      .split { grid-template-columns: 1fr; }
    }
    .panel {
      background: var(--bg-card);
      border: 1px solid var(--border);
      border-radius: 10px;
      overflow: hidden;
    }
    .panel-hdr {
      padding: 12px 14px;
      border-bottom: 1px solid var(--border);
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 8px;
      flex-wrap: wrap;
    }
    .panel-title { font-weight: 600; font-size: 13px; }
    .panel-body { padding: 12px 14px; max-height: calc(100vh - 195px); overflow-y: auto; }
    input[type="text"], select {
      width: 100%;
      background: var(--bg);
      color: var(--text);
      border: 1px solid var(--border);
      border-radius: 6px;
      padding: 7px 10px;
      font-family: inherit;
      font-size: 13px;
      outline: none;
    }
    input[type="text"]:focus, select:focus { border-color: var(--accent); }
    .badge {
      display: inline-flex;
      align-items: center;
      gap: 4px;
      font-size: 11px;
      font-weight: 600;
      padding: 2px 7px;
      border-radius: 5px;
      font-family: var(--mono);
      background: var(--accent-soft);
      color: var(--accent);
    }
    .badge-ok { background: var(--ok-soft); color: var(--ok); }
    .badge-err { background: var(--err-soft); color: var(--err); }
    .badge-warn { background: var(--warn-soft); color: var(--warn); }
    .badge-muted { background: var(--bg-hover); color: var(--text-muted); }
    .tree-row {
      display: flex;
      align-items: center;
      gap: 6px;
      padding: 6px 8px;
      border-radius: 6px;
      cursor: pointer;
      user-select: none;
    }
    .tree-row:hover { background: var(--bg-hover); }
    .tree-row.selected { background: var(--accent-soft); outline: 1px solid var(--accent); }
    .tree-toggle {
      width: 20px;
      height: 20px;
      display: inline-flex;
      align-items: center;
      justify-content: center;
      border-radius: 4px;
      font-size: 11px;
      color: var(--text-muted);
      flex-shrink: 0;
    }
    .tree-toggle:hover { background: var(--border); color: var(--text); }
    .tree-children { margin-left: 18px; border-left: 1px dashed var(--border); padding-left: 6px; }
    .mono { font-family: var(--mono); font-size: 12px; }
    .muted { color: var(--text-muted); }
    .list-item {
      padding: 8px 10px;
      border-radius: 7px;
      cursor: pointer;
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 8px;
      margin-bottom: 4px;
    }
    .list-item:hover { background: var(--bg-hover); }
    .list-item.selected { background: var(--accent-soft); outline: 1px solid var(--accent); }
    table { width: 100%; border-collapse: collapse; font-size: 12.5px; }
    th, td { text-align: left; padding: 8px 10px; border-bottom: 1px solid var(--border); vertical-align: top; }
    th { color: var(--text-muted); font-weight: 600; font-size: 11.5px; text-transform: uppercase; letter-spacing: 0.03em; }
    .section-label {
      font-size: 11.5px;
      font-weight: 700;
      text-transform: uppercase;
      letter-spacing: 0.04em;
      color: var(--text-muted);
      margin: 16px 0 8px;
    }
    .section-label:first-child { margin-top: 0; }
    .chain { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
    .chain-arrow { color: var(--text-muted); font-size: 12px; }
    .chain-node {
      padding: 5px 9px;
      border-radius: 6px;
      border: 1px solid var(--border);
      background: var(--bg);
      display: inline-flex;
      align-items: center;
      gap: 6px;
      cursor: pointer;
    }
    .chain-node:hover { border-color: var(--accent); }
    .trace-form {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(210px, 1fr)) auto;
      gap: 10px;
      align-items: end;
    }
    .field-label { display: block; font-size: 12px; font-weight: 600; color: var(--text-muted); margin-bottom: 5px; }
    .decision-banner {
      padding: 14px 16px;
      border-radius: 9px;
      border: 1px solid var(--border);
      margin-top: 14px;
      display: flex;
      align-items: flex-start;
      gap: 12px;
    }
    .decision-banner.allowed { background: var(--ok-soft); border-color: var(--ok); }
    .decision-banner.denied { background: var(--err-soft); border-color: var(--err); }
    .decision-pill {
      font-weight: 800;
      font-size: 12px;
      padding: 4px 10px;
      border-radius: 6px;
      letter-spacing: 0.04em;
      color: #fff;
      flex-shrink: 0;
    }
    .decision-banner.allowed .decision-pill { background: var(--ok); }
    .decision-banner.denied .decision-pill { background: var(--err); }
    .role-grid {
      display: grid;
      grid-template-columns: repeat(auto-fill, minmax(310px, 1fr));
      gap: 12px;
    }
    .role-card {
      background: var(--bg);
      border: 1px solid var(--border);
      border-radius: 8px;
      padding: 12px 14px;
    }
    .perm-wrap { display: flex; flex-wrap: wrap; gap: 6px; margin-top: 8px; }
    .filter-row { display: flex; gap: 8px; width: 100%; }
  </style>
</head>
<body>
  <script type="application/json" id="ambit-config" nonce="{{nonce}}">{{configJson}}</script>

  <header class="topbar">
    <div class="brand">
      <span class="brand-dot"></span>
      <span>{{encodedTitle}}</span>
      <span class="badge">v0.7.0</span>
    </div>
    <div class="stats-bar" id="stats-bar">
      <span class="stat-pill"><strong id="st-resources">-</strong>resources</span>
      <span class="stat-pill"><strong id="st-principals">-</strong>principals</span>
      <span class="stat-pill"><strong id="st-roles">-</strong>roles</span>
      <span class="stat-pill"><strong id="st-grants">-</strong>active grants</span>
      <button type="button" class="btn" id="btn-refresh">Refresh</button>
      <button type="button" class="btn" id="btn-theme">Theme</button>
    </div>
  </header>

  <nav class="tabs" id="nav-tabs">
    <button type="button" class="tab-btn active" data-tab="tree">Resource Tree</button>
    <button type="button" class="tab-btn" data-tab="principals">Principals &amp; Groups</button>
    <button type="button" class="tab-btn" data-tab="roles">Roles &amp; Permissions</button>
    <button type="button" class="tab-btn" data-tab="trace">Access Trace Tester</button>
  </nav>

  <main>
    <!-- 1. Resource Tree -->
    <section class="view active" id="view-tree">
      <div class="split">
        <div class="panel">
          <div class="panel-hdr">
            <input type="text" id="tree-search" placeholder="Search resources by ID, name, or type..." />
          </div>
          <div class="panel-body" id="tree-container">Loading resource hierarchy...</div>
        </div>
        <div class="panel">
          <div class="panel-hdr">
            <span class="panel-title">Resource Inspector</span>
            <button type="button" class="btn" id="btn-trace-resource" hidden>Trace Access on Node &rarr;</button>
          </div>
          <div class="panel-body" id="resource-inspector">
            <p class="muted">Select a resource node on the left to inspect its ancestor chain, Euler interval, and active grants.</p>
          </div>
        </div>
      </div>
    </section>

    <!-- 2. Principals & Groups -->
    <section class="view" id="view-principals">
      <div class="split">
        <div class="panel">
          <div class="panel-hdr">
            <div class="filter-row">
              <input type="text" id="principal-search" placeholder="Search principals..." />
              <select id="principal-type" style="max-width: 130px;">
                <option value="">All types</option>
                <option value="user">user</option>
                <option value="group">group</option>
                <option value="service">service</option>
                <option value="service_account">service_account</option>
                <option value="agent">agent</option>
              </select>
            </div>
          </div>
          <div class="panel-body" id="principals-list">Loading principals...</div>
        </div>
        <div class="panel">
          <div class="panel-hdr">
            <span class="panel-title">Principal &amp; Group Inspector</span>
            <button type="button" class="btn" id="btn-trace-principal" hidden>Trace Principal &rarr;</button>
          </div>
          <div class="panel-body" id="principal-inspector">
            <p class="muted">Select a user, group, service, or agent on the left to inspect memberships, members, direct grants, and group-inherited grants.</p>
          </div>
        </div>
      </div>
    </section>

    <!-- 3. Roles & Permissions -->
    <section class="view" id="view-roles">
      <div class="panel">
        <div class="panel-hdr">
          <span class="panel-title">Defined Roles, Permissions &amp; Resource Types</span>
        </div>
        <div class="panel-body" id="roles-container">Loading roles...</div>
      </div>
    </section>

    <!-- 4. Access Trace Tester -->
    <section class="view" id="view-trace">
      <div class="panel">
        <div class="panel-hdr">
          <span class="panel-title">Interactive Authorization Trace (<span class="mono">TraceAccessAsync</span>)</span>
        </div>
        <div class="panel-body">
          <form class="trace-form" id="trace-form">
            <div>
              <label class="field-label" for="trace-principal">Principal ID</label>
              <input type="text" id="trace-principal" list="dl-principals" placeholder="e.g. user:alice" required />
            </div>
            <div>
              <label class="field-label" for="trace-permission">Permission</label>
              <input type="text" id="trace-permission" list="dl-permissions" placeholder="e.g. products.read" required />
            </div>
            <div>
              <label class="field-label" for="trace-resource">Resource ID</label>
              <input type="text" id="trace-resource" placeholder="e.g. store:1" required />
            </div>
            <div>
              <button type="submit" class="btn btn-primary" style="padding: 8px 16px;">Evaluate Trace</button>
            </div>
          </form>
          <datalist id="dl-principals"></datalist>
          <datalist id="dl-permissions"></datalist>
          <div id="trace-output"></div>
        </div>
      </div>
    </section>
  </main>

  <script nonce="{{nonce}}">
    (() => {
      const cfg = JSON.parse(document.getElementById('ambit-config').textContent);
      const API = cfg.apiBase === '/' ? '' : cfg.apiBase;

      let selectedResourceId = null;
      let selectedPrincipalId = null;
      let rolesLoaded = false;
      let principalsLoaded = false;

      const esc = (s) => {
        if (s === null || s === undefined) return '';
        return String(s)
          .replace(/&/g, '&amp;')
          .replace(/</g, '&lt;')
          .replace(/>/g, '&gt;')
          .replace(/"/g, '&quot;')
          .replace(/'/g, '&#39;');
      };

      async function apiGet(path) {
        const res = await fetch(API + path, { headers: { 'Accept': 'application/json' } });
        const data = await res.json().catch(() => ({}));
        if (!res.ok) throw new Error(data.message || data.error || ('HTTP ' + res.status));
        return data;
      }

      // Theme toggle
      const savedTheme = localStorage.getItem('ambit_theme');
      if (savedTheme === 'dark' || savedTheme === 'light') {
        document.documentElement.setAttribute('data-theme', savedTheme);
      }
      document.getElementById('btn-theme').addEventListener('click', () => {
        const cur = document.documentElement.getAttribute('data-theme');
        const next = cur === 'light' ? 'dark' : 'light';
        document.documentElement.setAttribute('data-theme', next);
        localStorage.setItem('ambit_theme', next);
      });

      // Tab switching
      function switchTab(tab) {
        document.querySelectorAll('.tab-btn').forEach(b => b.classList.toggle('active', b.dataset.tab === tab));
        document.querySelectorAll('.view').forEach(v => v.classList.toggle('active', v.id === 'view-' + tab));
        if (tab === 'principals' && !principalsLoaded) loadPrincipals();
        if (tab === 'roles' && !rolesLoaded) loadRoles();
        if (tab === 'trace') {
          if (!rolesLoaded) loadRoles();
          if (!principalsLoaded) loadPrincipals();
        }
      }

      document.getElementById('nav-tabs').addEventListener('click', (e) => {
        const btn = e.target.closest('.tab-btn');
        if (btn) switchTab(btn.dataset.tab);
      });

      document.getElementById('btn-refresh').addEventListener('click', () => {
        loadRootTree();
        if (selectedResourceId) inspectResource(selectedResourceId);
        if (principalsLoaded) loadPrincipals();
        if (selectedPrincipalId) inspectPrincipal(selectedPrincipalId);
        if (rolesLoaded) loadRoles();
      });

      // 1. Resource Tree
      function renderTreeNodes(nodes) {
        if (!nodes || nodes.length === 0) {
          return '<p class="muted" style="margin:6px 4px;">No matching resources.</p>';
        }
        return nodes.map(n => {
          const hasKids = Number(n.childCount) > 0;
          const statusBadge = n.isActive ? '' : '<span class="badge badge-err">inactive</span>';
          const grantBadge = Number(n.activeGrantCount) > 0
            ? `<span class="badge badge-ok" title="Active grants on this node">${n.activeGrantCount}g</span>` : '';
          const childBadge = hasKids
            ? `<span class="badge badge-muted" title="Direct child count">${n.childCount}</span>` : '';
          const label = n.name && n.name !== n.id
            ? `<span>${esc(n.name)}</span> <span class="mono muted">${esc(n.id)}</span>`
            : `<span class="mono">${esc(n.id)}</span>`;
          return `
            <div class="tree-node" data-id="${esc(n.id)}">
              <div class="tree-row${selectedResourceId === n.id ? ' selected' : ''}" data-select-res="${esc(n.id)}">
                <span class="tree-toggle" data-toggle-res="${hasKids ? esc(n.id) : ''}">${hasKids ? '&#9656;' : '&bull;'}</span>
                <span class="badge">${esc(n.resourceType)}</span>
                <span style="flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;">${label}</span>
                ${statusBadge}${grantBadge}${childBadge}
              </div>
              <div class="tree-children" hidden></div>
            </div>`;
        }).join('');
      }

      async function loadRootTree() {
        const q = document.getElementById('tree-search').value.trim();
        const container = document.getElementById('tree-container');
        try {
          const path = q ? `/api/tree?search=${encodeURIComponent(q)}` : '/api/tree';
          const data = await apiGet(path);
          if (data.stats) {
            document.getElementById('st-resources').textContent = data.stats.totalResources;
            document.getElementById('st-principals').textContent = data.stats.totalPrincipals;
            document.getElementById('st-roles').textContent = data.stats.totalRoles;
            document.getElementById('st-grants').textContent = data.stats.totalActiveGrants;
          }
          container.innerHTML = renderTreeNodes(data.nodes);
          if (!selectedResourceId && data.nodes && data.nodes.length > 0) {
            inspectResource(data.nodes[0].id);
          }
        } catch (err) {
          container.innerHTML = `<p class="badge badge-err">${esc(err.message)}</p>`;
        }
      }

      document.getElementById('tree-container').addEventListener('click', async (e) => {
        const toggle = e.target.closest('[data-toggle-res]');
        if (toggle && toggle.dataset.toggleRes) {
          e.stopPropagation();
          const nodeEl = toggle.closest('.tree-node');
          const kidsEl = nodeEl.querySelector(':scope > .tree-children');
          if (!kidsEl.hidden) {
            kidsEl.hidden = true;
            toggle.innerHTML = '&#9656;';
          } else {
            kidsEl.hidden = false;
            toggle.innerHTML = '&#9662;';
            if (!kidsEl.dataset.loaded) {
              kidsEl.innerHTML = '<div class="muted" style="padding:4px 8px;">Loading...</div>';
              try {
                const data = await apiGet(`/api/tree?parentId=${encodeURIComponent(toggle.dataset.toggleRes)}`);
                kidsEl.innerHTML = renderTreeNodes(data.nodes);
                kidsEl.dataset.loaded = '1';
              } catch (err) {
                kidsEl.innerHTML = `<div class="badge badge-err">${esc(err.message)}</div>`;
              }
            }
          }
          return;
        }
        const row = e.target.closest('[data-select-res]');
        if (row) {
          inspectResource(row.dataset.selectRes);
        }
      });

      let treeSearchTimer = null;
      document.getElementById('tree-search').addEventListener('input', () => {
        clearTimeout(treeSearchTimer);
        treeSearchTimer = setTimeout(loadRootTree, 200);
      });

      async function inspectResource(id) {
        selectedResourceId = id;
        document.querySelectorAll('[data-select-res]').forEach(el => {
          el.classList.toggle('selected', el.dataset.selectRes === id);
        });
        const traceBtn = document.getElementById('btn-trace-resource');
        traceBtn.hidden = false;
        const pane = document.getElementById('resource-inspector');
        try {
          const data = await apiGet(`/api/resource?id=${encodeURIComponent(id)}`);
          const r = data.resource;
          const ancHtml = (data.ancestors || []).map((a, idx) => `
            ${idx > 0 ? '<span class="chain-arrow">&rarr;</span>' : ''}
            <span class="chain-node" data-jump-res="${esc(a.resourceId)}">
              <span class="badge">${esc(a.resourceType)}</span>
              <span class="mono">${esc(a.resourceId)}</span>
              ${a.isActive ? '' : '<span class="badge badge-err">inactive</span>'}
            </span>`).join('');

          const grants = data.grants || [];
          const grantsHtml = grants.length === 0
            ? '<p class="muted">No direct or inherited grants on this resource.</p>'
            : `<table>
                <thead><tr><th>Subject</th><th>Role</th><th>Scope</th><th>Status</th></tr></thead>
                <tbody>
                  ${grants.map(g => `
                    <tr>
                      <td>
                        <span class="badge badge-muted">${esc(g.subjectType)}</span>
                        <a href="#" class="mono" data-jump-principal="${esc(g.subjectId)}">${esc(g.subjectId)}</a>
                      </td>
                      <td><span class="badge">${esc(g.roleId)}</span></td>
                      <td>
                        <span class="mono">${esc(g.grantedOnResourceId)}</span>
                        ${g.isInherited ? '<span class="badge badge-muted">inherited</span>' : '<span class="badge badge-ok">direct</span>'}
                      </td>
                      <td>${g.isActiveNow ? '<span class="badge badge-ok">active</span>' : '<span class="badge badge-warn">inactive/expired</span>'}</td>
                    </tr>`).join('')}
                </tbody>
              </table>`;

          pane.innerHTML = `
            <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap;margin-bottom:10px;">
              <span class="badge">${esc(r.resourceType)}</span>
              <strong style="font-size:15px;">${esc(r.name || r.id)}</strong>
              <span class="mono muted">(${esc(r.id)})</span>
              ${r.isActive ? '<span class="badge badge-ok">active</span>' : '<span class="badge badge-err">inactive</span>'}
              <span class="badge badge-muted">Euler [${r.tin}..${r.tout}]</span>
              <span class="badge badge-muted">${r.childCount} direct / ${r.descendantCount} subtree</span>
            </div>
            <div class="section-label">Ancestor Path (Root &rarr; Node)</div>
            <div class="chain">${ancHtml}</div>
            <div class="section-label">Effective &amp; Direct Grants (${grants.length})</div>
            ${grantsHtml}`;
        } catch (err) {
          pane.innerHTML = `<p class="badge badge-err">${esc(err.message)}</p>`;
        }
      }

      document.getElementById('resource-inspector').addEventListener('click', (e) => {
        const resJump = e.target.closest('[data-jump-res]');
        if (resJump) {
          inspectResource(resJump.dataset.jumpRes);
          return;
        }
        const pJump = e.target.closest('[data-jump-principal]');
        if (pJump) {
          e.preventDefault();
          switchTab('principals');
          inspectPrincipal(pJump.dataset.jumpPrincipal);
        }
      });

      document.getElementById('btn-trace-resource').addEventListener('click', () => {
        if (selectedResourceId) {
          document.getElementById('trace-resource').value = selectedResourceId;
          switchTab('trace');
        }
      });

      // 2. Principals & Groups
      async function loadPrincipals() {
        principalsLoaded = true;
        const q = document.getElementById('principal-search').value.trim();
        const t = document.getElementById('principal-type').value;
        const listEl = document.getElementById('principals-list');
        try {
          const params = new URLSearchParams();
          if (q) params.set('search', q);
          if (t) params.set('type', t);
          const qs = params.toString();
          const data = await apiGet('/api/principals' + (qs ? '?' + qs : ''));
          const items = data.items || [];

          const dl = document.getElementById('dl-principals');
          dl.innerHTML = items.map(p => `<option value="${esc(p.id)}"></option>`).join('');

          if (items.length === 0) {
            listEl.innerHTML = '<p class="muted">No matching principals.</p>';
            return;
          }
          listEl.innerHTML = items.map(p => {
            const status = !p.isActive ? '<span class="badge badge-err">inactive</span>'
              : p.isExpired ? '<span class="badge badge-warn">expired</span>' : '';
            const meta = p.principalType === 'group'
              ? `${p.memberCount}m &middot; ${p.directGrantCount}g`
              : `${p.groupCount}grp &middot; ${p.directGrantCount}g`;
            return `
              <div class="list-item${selectedPrincipalId === p.id ? ' selected' : ''}" data-select-principal="${esc(p.id)}">
                <div style="min-width:0;">
                  <div>
                    <span class="badge">${esc(p.principalType)}</span>
                    <span class="mono">${esc(p.id)}</span>
                    ${status}
                  </div>
                  ${p.displayName && p.displayName !== p.id ? `<div class="muted" style="font-size:12px;">${esc(p.displayName)}</div>` : ''}
                </div>
                <span class="badge badge-muted">${meta}</span>
              </div>`;
          }).join('');

          if (!selectedPrincipalId && items.length > 0) {
            inspectPrincipal(items[0].id);
          }
        } catch (err) {
          listEl.innerHTML = `<p class="badge badge-err">${esc(err.message)}</p>`;
        }
      }

      let principalTimer = null;
      document.getElementById('principal-search').addEventListener('input', () => {
        clearTimeout(principalTimer);
        principalTimer = setTimeout(loadPrincipals, 200);
      });
      document.getElementById('principal-type').addEventListener('change', loadPrincipals);

      document.getElementById('principals-list').addEventListener('click', (e) => {
        const row = e.target.closest('[data-select-principal]');
        if (row) inspectPrincipal(row.dataset.selectPrincipal);
      });

      async function inspectPrincipal(id) {
        selectedPrincipalId = id;
        document.querySelectorAll('[data-select-principal]').forEach(el => {
          el.classList.toggle('selected', el.dataset.selectPrincipal === id);
        });
        document.getElementById('btn-trace-principal').hidden = false;
        const pane = document.getElementById('principal-inspector');
        try {
          const data = await apiGet(`/api/principal?id=${encodeURIComponent(id)}`);
          const p = data.principal;
          const effGroups = data.effectiveGroups || [];
          const members = data.members || [];
          const directGrants = data.directGrants || [];
          const groupGrants = data.inheritedGroupGrants || [];

          const groupsHtml = effGroups.length === 0
            ? '<span class="muted">None</span>'
            : effGroups.map(g => `<span class="badge" style="cursor:pointer;" data-select-p-jump="${esc(g)}">${esc(g)}</span>`).join(' ');

          const membersSection = (p.principalType === 'group' || members.length > 0)
            ? `<div class="section-label">Group Members (${members.length})</div>
               ${members.length === 0 ? '<p class="muted">No members in this group.</p>' : `<div class="perm-wrap">${members.map(m => `<span class="badge badge-muted" style="cursor:pointer;" data-select-p-jump="${esc(m.id)}">${esc(m.principalType)}: ${esc(m.id)}</span>`).join('')}</div>`}`
            : '';

          const directHtml = directGrants.length === 0
            ? '<p class="muted">No direct grants.</p>'
            : `<table>
                <thead><tr><th>Role</th><th>Resource</th><th>Status</th></tr></thead>
                <tbody>
                  ${directGrants.map(g => `
                    <tr>
                      <td><span class="badge">${esc(g.roleId)}</span></td>
                      <td><a href="#" class="mono" data-jump-r="${esc(g.resourceId)}">${esc(g.resourceId)}</a> <span class="muted">(${esc(g.resourceType)})</span></td>
                      <td>${g.isActiveNow ? '<span class="badge badge-ok">active</span>' : '<span class="badge badge-warn">inactive/expired</span>'}</td>
                    </tr>`).join('')}
                </tbody>
              </table>`;

          const inheritedHtml = groupGrants.length === 0
            ? '<p class="muted">No inherited group grants.</p>'
            : `<table>
                <thead><tr><th>Via Group</th><th>Role</th><th>Resource</th><th>Status</th></tr></thead>
                <tbody>
                  ${groupGrants.map(g => `
                    <tr>
                      <td><span class="badge badge-muted">${esc(g.viaGroupId)}</span></td>
                      <td><span class="badge">${esc(g.roleId)}</span></td>
                      <td><a href="#" class="mono" data-jump-r="${esc(g.resourceId)}">${esc(g.resourceId)}</a> <span class="muted">(${esc(g.resourceType)})</span></td>
                      <td>${g.isActiveNow ? '<span class="badge badge-ok">active</span>' : '<span class="badge badge-warn">inactive/expired</span>'}</td>
                    </tr>`).join('')}
                </tbody>
              </table>`;

          pane.innerHTML = `
            <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap;margin-bottom:10px;">
              <span class="badge">${esc(p.principalType)}</span>
              <strong style="font-size:15px;">${esc(p.displayName || p.id)}</strong>
              <span class="mono muted">(${esc(p.id)})</span>
              ${!p.isActive ? '<span class="badge badge-err">inactive</span>' : p.isExpired ? '<span class="badge badge-warn">expired</span>' : '<span class="badge badge-ok">active</span>'}
              ${p.expiresAt ? `<span class="badge badge-muted">expires ${esc(p.expiresAt)}</span>` : ''}
            </div>
            <div class="section-label">Effective Active Groups (${effGroups.length})</div>
            <div class="perm-wrap">${groupsHtml}</div>
            ${membersSection}
            <div class="section-label">Direct Grants (${directGrants.length})</div>
            ${directHtml}
            <div class="section-label">Inherited Group Grants (${groupGrants.length})</div>
            ${inheritedHtml}`;
        } catch (err) {
          pane.innerHTML = `<p class="badge badge-err">${esc(err.message)}</p>`;
        }
      }

      document.getElementById('principal-inspector').addEventListener('click', (e) => {
        const pJump = e.target.closest('[data-select-p-jump]');
        if (pJump) {
          inspectPrincipal(pJump.dataset.selectPJump);
          return;
        }
        const rJump = e.target.closest('[data-jump-r]');
        if (rJump) {
          e.preventDefault();
          switchTab('tree');
          inspectResource(rJump.dataset.jumpR);
        }
      });

      document.getElementById('btn-trace-principal').addEventListener('click', () => {
        if (selectedPrincipalId) {
          document.getElementById('trace-principal').value = selectedPrincipalId;
          switchTab('trace');
        }
      });

      // 3. Roles & Permissions
      async function loadRoles() {
        rolesLoaded = true;
        const container = document.getElementById('roles-container');
        try {
          const data = await apiGet('/api/roles');
          const roles = data.roles || [];
          const perms = data.permissions || [];
          const rts = data.resourceTypes || [];

          document.getElementById('dl-permissions').innerHTML =
            perms.map(p => `<option value="${esc(p.id)}"></option>`).join('');

          const rolesHtml = roles.length === 0
            ? '<p class="muted">No roles defined.</p>'
            : `<div class="role-grid">${roles.map(r => `
                <div class="role-card">
                  <div style="display:flex;justify-content:space-between;align-items:center;gap:8px;">
                    <div>
                      <strong>${esc(r.name || r.id)}</strong>
                      <div class="mono muted">${esc(r.id)}</div>
                    </div>
                    <span class="badge badge-ok">${r.activeGrantCount} active grants</span>
                  </div>
                  <div class="perm-wrap">
                    ${(r.permissions || []).map(p => `<span class="badge badge-muted">${esc(p.id)}${p.resourceType ? ' (' + esc(p.resourceType) + ')' : ''}</span>`).join('') || '<span class="muted">No permissions</span>'}
                  </div>
                </div>`).join('')}</div>`;

          const rtHtml = rts.length === 0
            ? '<p class="muted">No resource types registered.</p>'
            : `<table>
                <thead><tr><th>Resource Type</th><th>Allowed Parents</th><th>Resources</th></tr></thead>
                <tbody>
                  ${rts.map(rt => `
                    <tr>
                      <td><span class="badge">${esc(rt.id)}</span></td>
                      <td class="mono">${(rt.allowedParents && rt.allowedParents.length > 0) ? esc(rt.allowedParents.join(', ')) : '<span class="muted">(root / unconstrained)</span>'}</td>
                      <td class="mono">${rt.resourceCount}</td>
                    </tr>`).join('')}
                </tbody>
              </table>`;

          container.innerHTML = `
            <div class="section-label">Roles (${roles.length})</div>
            ${rolesHtml}
            <div class="section-label">Resource Hierarchy Types (${rts.length})</div>
            ${rtHtml}`;
        } catch (err) {
          container.innerHTML = `<p class="badge badge-err">${esc(err.message)}</p>`;
        }
      }

      // 4. Access Trace Tester
      document.getElementById('trace-form').addEventListener('submit', async (e) => {
        e.preventDefault();
        const principalId = document.getElementById('trace-principal').value.trim();
        const permission = document.getElementById('trace-permission').value.trim();
        const resourceId = document.getElementById('trace-resource').value.trim();
        const out = document.getElementById('trace-output');
        out.innerHTML = '<p class="muted" style="margin-top:12px;">Evaluating authorization trace...</p>';
        try {
          const qs = new URLSearchParams({ principalId, permission, resourceId }).toString();
          const t = await apiGet('/api/trace?' + qs);
          const cls = t.allowed ? 'allowed' : 'denied';
          const pill = t.allowed ? 'ALLOWED' : 'DENIED';
          const grantTargets = new Set((t.matchingGrants || []).map(g => g.grantedOnResourceId));

          const chainHtml = (t.ancestorChain || []).length === 0
            ? '<p class="muted">Resource not found in hierarchy.</p>'
            : `<div class="chain">${t.ancestorChain.map((a, idx) => `
                ${idx > 0 ? '<span class="chain-arrow">&rarr;</span>' : ''}
                <span class="chain-node">
                  <span class="badge">${esc(a.resourceType)}</span>
                  <span class="mono">${esc(a.resourceId)}</span>
                  ${!a.isActive ? '<span class="badge badge-err">inactive</span>' : ''}
                  ${grantTargets.has(a.resourceId) ? '<span class="badge badge-ok">grant match</span>' : ''}
                </span>`).join('')}</div>`;

          const groupsHtml = (t.effectiveGroups || []).length === 0
            ? '<span class="muted">No active group memberships</span>'
            : t.effectiveGroups.map(g => `<span class="badge">${esc(g)}</span>`).join(' ');

          const grantsHtml = (t.matchingGrants || []).length === 0
            ? '<p class="muted">No active matching grants unlocked this permission on the ancestor chain.</p>'
            : `<table>
                <thead><tr><th>Role</th><th>Granted On</th><th>Subject / Inheritance</th><th>Grant ID</th></tr></thead>
                <tbody>
                  ${t.matchingGrants.map(g => `
                    <tr>
                      <td><span class="badge">${esc(g.roleId)}</span> <span class="muted">${esc(g.roleName)}</span></td>
                      <td><span class="mono">${esc(g.grantedOnResourceId)}</span> <span class="badge badge-muted">${esc(g.grantedOnResourceType)}</span></td>
                      <td>${g.isDirectGrant
                        ? `<span class="badge badge-ok">Direct (${esc(g.subjectId)})</span>`
                        : `<span class="badge">Via group ${esc(g.viaGroupId)}</span>`}</td>
                      <td class="mono muted">${esc(g.grantId)}</td>
                    </tr>`).join('')}
                </tbody>
              </table>`;

          out.innerHTML = `
            <div class="decision-banner ${cls}">
              <span class="decision-pill">${pill}</span>
              <div>
                <div style="font-weight:600;">${esc(t.decisionSummary)}</div>
                ${t.denialReason ? `<div class="muted" style="margin-top:4px;">Reason: ${esc(t.denialReason)}</div>` : ''}
                <div class="muted" style="margin-top:4px;font-size:12px;">
                  Resource Type: <span class="mono">${esc(t.resourceType || 'n/a')}</span> &middot;
                  Expected Permission Type: <span class="mono">${esc(t.permissionExpectedResourceType || 'any')}</span>
                </div>
              </div>
            </div>
            <div class="section-label">Principal Effective Active Groups (${(t.effectiveGroups || []).length})</div>
            <div class="perm-wrap">${groupsHtml}</div>
            <div class="section-label">Evaluated Euler Ancestor Chain</div>
            ${chainHtml}
            <div class="section-label">Matching Grants Unlocking Permission (${(t.matchingGrants || []).length})</div>
            ${grantsHtml}`;
        } catch (err) {
          out.innerHTML = `<div class="decision-banner denied"><span class="decision-pill">ERROR</span><div>${esc(err.message)}</div></div>`;
        }
      });

      loadRootTree();
    })();
  </script>
</body>
</html>
""";
    }
}
