using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace AmbitDb.EntityFrameworkCore;

/// <summary>
/// A node along the resource hierarchy path from the root resource down to the traced target resource.
/// </summary>
public sealed record AmbitTraceAncestor(
    string ResourceId,
    string? ParentId,
    string ResourceType,
    string Name,
    bool IsActive,
    int Depth);

/// <summary>
/// An active role grant on the target resource or one of its ancestors that grants the traced permission
/// either directly to the principal or via an active group membership.
/// </summary>
public sealed record AmbitTraceGrantMatch(
    string GrantId,
    string SubjectId,
    string RoleId,
    string RoleName,
    string GrantedOnResourceId,
    string GrantedOnResourceType,
    bool IsDirectGrant,
    string? ViaGroupId,
    DateTimeOffset? ValidFrom,
    DateTimeOffset? ValidUntil);

/// <summary>
/// Rich diagnostic explanation produced by <see cref="AmbitAccessTraceExtensions.TraceAccessAsync"/> detailing
/// why a principal was allowed or denied a permission on a resource.
/// </summary>
public sealed record AmbitAccessTrace(
    string PrincipalId,
    string Permission,
    string ResourceId,
    bool ResourceExists,
    bool ResourceIsActive,
    string? ResourceType,
    string? PermissionExpectedResourceType,
    bool Allowed,
    string DecisionSummary,
    string? DenialReason,
    IReadOnlyList<string> EffectiveGroups,
    IReadOnlyList<AmbitTraceAncestor> AncestorChain,
    IReadOnlyList<AmbitTraceGrantMatch> MatchingGrants);

public static class AmbitAccessTraceExtensions
{
    internal sealed class TraceSummaryRow
    {
        public bool Allowed { get; set; }
        public bool PrincipalExists { get; set; }
        public bool PrincipalIsActive { get; set; }
        public DateTimeOffset? PrincipalExpiresAt { get; set; }
        public bool PrincipalIsExpired { get; set; }
        public bool PermissionExists { get; set; }
        public string? PermissionExpectedResourceType { get; set; }
        public bool ResourceExists { get; set; }
        public bool ResourceIsActive { get; set; }
        public string? ResourceType { get; set; }
    }

    internal sealed class TraceAncestorRow
    {
        public string ResourceId { get; set; } = string.Empty;
        public string? ParentId { get; set; }
        public string ResourceType { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool IsActive { get; set; }
    }

    internal sealed class TraceGrantRow
    {
        public string GrantId { get; set; } = string.Empty;
        public string SubjectId { get; set; } = string.Empty;
        public string RoleId { get; set; } = string.Empty;
        public string RoleName { get; set; } = string.Empty;
        public string GrantedOnResourceId { get; set; } = string.Empty;
        public string GrantedOnResourceType { get; set; } = string.Empty;
        public DateTimeOffset? ValidFrom { get; set; }
        public DateTimeOffset? ValidUntil { get; set; }
    }

    /// <summary>
    /// Evaluates whether <paramref name="principalId"/> holds <paramref name="permission"/> anywhere appropriate in
    /// the resource tree: checks <c>ambit.allows</c> on <paramref name="rootResourceId"/> when the permission's
    /// <c>ambit.permissions.resource_type</c> matches the root resource's type, and otherwise checks whether any
    /// active resource of the required type is <c>ambit.visible</c> to <paramref name="principalId"/>.
    /// </summary>
    public static async Task<bool> HasCapabilityAsync(
        this DbContext dbContext,
        string principalId,
        string permission,
        string rootResourceId = "root",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        if (string.IsNullOrWhiteSpace(principalId) || string.IsNullOrWhiteSpace(permission))
            return false;

        var normalizedRoot = string.IsNullOrWhiteSpace(rootResourceId) ? "root" : rootResourceId.Trim();
        var pPrincipal = new NpgsqlParameter("p_principal", NpgsqlDbType.Text) { Value = principalId.Trim() };
        var pPerm = new NpgsqlParameter("p_perm", NpgsqlDbType.Text) { Value = permission.Trim() };
        var pRoot = new NpgsqlParameter("p_root", NpgsqlDbType.Text) { Value = normalizedRoot };

        var rows = await dbContext.Database
            .SqlQueryRaw<bool>(
                """
                WITH perm_meta AS (
                    SELECT (SELECT p.resource_type FROM ambit.permissions p WHERE p.id = @p_perm) AS perm_rt,
                           (SELECT r.resource_type FROM ambit.resources r WHERE r.id = @p_root)   AS root_rt
                )
                SELECT CASE
                    WHEN pm.perm_rt IS NOT NULL AND pm.perm_rt <> '' AND pm.root_rt IS NOT NULL AND pm.perm_rt = pm.root_rt
                        THEN ambit.allows(@p_principal, @p_perm, @p_root)
                    WHEN pm.perm_rt IS NOT NULL AND pm.perm_rt <> ''
                        THEN EXISTS (
                            SELECT 1
                            FROM ambit.resources r
                            WHERE r.resource_type = pm.perm_rt
                              AND r.is_active
                              AND ambit.visible(r.id, @p_principal, @p_perm)
                        )
                    ELSE ambit.allows(@p_principal, @p_perm, @p_root)
                         OR EXISTS (
                             SELECT 1
                             FROM ambit.resources r
                             WHERE r.is_active
                               AND ambit.visible(r.id, @p_principal, @p_perm)
                         )
                END AS "Value"
                FROM perm_meta pm
                """,
                pPrincipal,
                pPerm,
                pRoot)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Count > 0 && rows[0];
    }

    /// <summary>
    /// Traces an AmbitDB authorization decision for <paramref name="principalId"/>, <paramref name="permission"/>,
    /// and <paramref name="resourceId"/>, returning the ground-truth <c>ambit.allows</c> result alongside
    /// <paramref name="principalId"/>'s transitive active groups, the Euler interval ancestor chain from root down to
    /// <paramref name="resourceId"/>, every matching direct or group-inherited grant, and a clear explanation.
    /// </summary>
    public static async Task<AmbitAccessTrace> TraceAccessAsync(
        this DbContext dbContext,
        string principalId,
        string permission,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(principalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

        var normPrincipal = principalId.Trim();
        var normPerm = permission.Trim();
        var normResource = resourceId.Trim();

        var summaryRows = await dbContext.Database
            .SqlQueryRaw<TraceSummaryRow>(
                """
                SELECT
                    ambit.allows(@p_principal, @p_perm, @p_res) AS "Allowed",
                    EXISTS (SELECT 1 FROM ambit.principals p WHERE p.id = @p_principal) AS "PrincipalExists",
                    COALESCE((SELECT p.is_active FROM ambit.principals p WHERE p.id = @p_principal), false) AS "PrincipalIsActive",
                    (SELECT p.expires_at FROM ambit.principals p WHERE p.id = @p_principal) AS "PrincipalExpiresAt",
                    COALESCE((SELECT p.expires_at <= pg_catalog.now() FROM ambit.principals p WHERE p.id = @p_principal), false) AS "PrincipalIsExpired",
                    EXISTS (SELECT 1 FROM ambit.permissions pm WHERE pm.id = @p_perm) AS "PermissionExists",
                    (SELECT pm.resource_type FROM ambit.permissions pm WHERE pm.id = @p_perm) AS "PermissionExpectedResourceType",
                    EXISTS (SELECT 1 FROM ambit.resources r WHERE r.id = @p_res) AS "ResourceExists",
                    COALESCE((SELECT r.is_active FROM ambit.resources r WHERE r.id = @p_res), false) AS "ResourceIsActive",
                    (SELECT r.resource_type FROM ambit.resources r WHERE r.id = @p_res) AS "ResourceType"
                """,
                new NpgsqlParameter("p_principal", NpgsqlDbType.Text) { Value = normPrincipal },
                new NpgsqlParameter("p_perm", NpgsqlDbType.Text) { Value = normPerm },
                new NpgsqlParameter("p_res", NpgsqlDbType.Text) { Value = normResource })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var summary = summaryRows.Count > 0 ? summaryRows[0] : new TraceSummaryRow();

        var effectiveGroups = await dbContext.Database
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
                    WHERE gm.member_id = @p_principal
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
                new NpgsqlParameter("p_principal", NpgsqlDbType.Text) { Value = normPrincipal })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var ancestorChain = new List<AmbitTraceAncestor>();
        if (summary.ResourceExists)
        {
            var ancRows = await dbContext.Database
                .SqlQueryRaw<TraceAncestorRow>(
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
                    WHERE target.id = @p_res
                    ORDER BY anc.tin ASC
                    """,
                    new NpgsqlParameter("p_res", NpgsqlDbType.Text) { Value = normResource })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            for (var i = 0; i < ancRows.Count; i++)
            {
                var r = ancRows[i];
                ancestorChain.Add(new AmbitTraceAncestor(
                    r.ResourceId,
                    r.ParentId,
                    r.ResourceType,
                    r.Name,
                    r.IsActive,
                    Depth: i));
            }
        }

        var matchingGrants = new List<AmbitTraceGrantMatch>();
        var principalEligible = summary.PrincipalExists && summary.PrincipalIsActive && !summary.PrincipalIsExpired;
        var subjects = new string[1 + effectiveGroups.Count];
        subjects[0] = normPrincipal;
        for (var i = 0; i < effectiveGroups.Count; i++)
            subjects[i + 1] = effectiveGroups[i];

        if (summary.ResourceExists && principalEligible)
        {
            var grantRows = await dbContext.Database
                .SqlQueryRaw<TraceGrantRow>(
                    """
                    SELECT
                        g.id AS "GrantId",
                        g.subject_id AS "SubjectId",
                        g.role_id AS "RoleId",
                        COALESCE(NULLIF(rl.name, ''), g.role_id) AS "RoleName",
                        g.resource_id AS "GrantedOnResourceId",
                        anc.resource_type AS "GrantedOnResourceType",
                        g.valid_from AS "ValidFrom",
                        g.valid_until AS "ValidUntil"
                    FROM ambit.resources target
                    JOIN ambit.resources anc
                      ON anc.tin <= target.tin
                     AND anc.tout >= target.tout
                    JOIN ambit.grants g
                      ON g.resource_id = anc.id
                    JOIN ambit.role_permissions rp
                      ON rp.role_id = g.role_id
                     AND rp.permission_id = @p_perm
                    LEFT JOIN ambit.roles rl
                      ON rl.id = g.role_id
                    WHERE target.id = @p_res
                      AND g.subject_id = ANY(@p_subjects)
                      AND (g.valid_from IS NULL OR g.valid_from <= pg_catalog.now())
                      AND (g.valid_until IS NULL OR g.valid_until > pg_catalog.now())
                    ORDER BY anc.tin ASC,
                             CASE WHEN g.subject_id = @p_principal THEN 0 ELSE 1 END,
                             g.role_id ASC,
                             g.id ASC
                    """,
                    new NpgsqlParameter("p_res", NpgsqlDbType.Text) { Value = normResource },
                    new NpgsqlParameter("p_perm", NpgsqlDbType.Text) { Value = normPerm },
                    new NpgsqlParameter("p_principal", NpgsqlDbType.Text) { Value = normPrincipal },
                    new NpgsqlParameter("p_subjects", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = subjects })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var row in grantRows)
            {
                var isDirect = string.Equals(row.SubjectId, normPrincipal, StringComparison.Ordinal);
                matchingGrants.Add(new AmbitTraceGrantMatch(
                    GrantId: row.GrantId,
                    SubjectId: row.SubjectId,
                    RoleId: row.RoleId,
                    RoleName: row.RoleName,
                    GrantedOnResourceId: row.GrantedOnResourceId,
                    GrantedOnResourceType: row.GrantedOnResourceType,
                    IsDirectGrant: isDirect,
                    ViaGroupId: isDirect ? null : row.SubjectId,
                    ValidFrom: row.ValidFrom,
                    ValidUntil: row.ValidUntil));
            }
        }

        string? denialReason = null;
        string decisionSummary;

        if (summary.Allowed)
        {
            if (matchingGrants.Count > 0)
            {
                var primary = matchingGrants[0];
                var subjectExplain = primary.IsDirectGrant
                    ? "direct grant"
                    : $"via group '{primary.ViaGroupId}'";
                var extra = matchingGrants.Count > 1 ? $" (+{matchingGrants.Count - 1} additional matching grant(s))" : string.Empty;
                decisionSummary =
                    $"Allowed: '{normPrincipal}' holds '{normPerm}' on '{normResource}' via role '{primary.RoleId}' granted on '{primary.GrantedOnResourceId}' ({subjectExplain}){extra}.";
            }
            else
            {
                decisionSummary =
                    $"Allowed: '{normPrincipal}' is authorized for '{normPerm}' on '{normResource}' (admin/bypass context).";
            }
        }
        else
        {
            var inactiveAncestor = ancestorChain.FirstOrDefault(
                a => !a.IsActive && !string.Equals(a.ResourceId, normResource, StringComparison.Ordinal));

            if (!summary.ResourceExists)
            {
                denialReason = $"Resource '{normResource}' does not exist.";
            }
            else if (!summary.ResourceIsActive)
            {
                denialReason = $"Resource '{normResource}' is inactive.";
            }
            else if (inactiveAncestor is not null)
            {
                denialReason = $"Ancestor resource '{inactiveAncestor.ResourceId}' ({inactiveAncestor.ResourceType}) is inactive.";
            }
            else if (!summary.PrincipalExists)
            {
                denialReason = $"Principal '{normPrincipal}' does not exist.";
            }
            else if (!summary.PrincipalIsActive)
            {
                denialReason = $"Principal '{normPrincipal}' is inactive.";
            }
            else if (summary.PrincipalIsExpired)
            {
                denialReason = $"Principal '{normPrincipal}' expired at {summary.PrincipalExpiresAt:O}.";
            }
            else if (!summary.PermissionExists)
            {
                denialReason = $"Permission '{normPerm}' is not defined in ambit.permissions.";
            }
            else
            {
                var hasOutOfWindowGrant = await CheckHasOutOfWindowGrantAsync(
                    dbContext,
                    normResource,
                    normPerm,
                    subjects,
                    cancellationToken).ConfigureAwait(false);

                denialReason = hasOutOfWindowGrant
                    ? $"Matching grant(s) for '{normPerm}' exist on '{normResource}' or its ancestors, but all matching grants are expired or not yet active."
                    : $"No active grant on '{normResource}' or its ancestors grants permission '{normPerm}' to '{normPrincipal}'.";
            }

            decisionSummary = $"Denied: {denialReason}";
        }

        return new AmbitAccessTrace(
            PrincipalId: normPrincipal,
            Permission: normPerm,
            ResourceId: normResource,
            ResourceExists: summary.ResourceExists,
            ResourceIsActive: summary.ResourceIsActive,
            ResourceType: summary.ResourceType,
            PermissionExpectedResourceType: summary.PermissionExpectedResourceType,
            Allowed: summary.Allowed,
            DecisionSummary: decisionSummary,
            DenialReason: denialReason,
            EffectiveGroups: effectiveGroups,
            AncestorChain: ancestorChain,
            MatchingGrants: matchingGrants);
    }

    private static async Task<bool> CheckHasOutOfWindowGrantAsync(
        DbContext dbContext,
        string resourceId,
        string permission,
        string[] subjects,
        CancellationToken cancellationToken)
    {
        var rows = await dbContext.Database
            .SqlQueryRaw<bool>(
                """
                SELECT EXISTS (
                    SELECT 1
                    FROM ambit.resources target
                    JOIN ambit.resources anc
                      ON anc.tin <= target.tin
                     AND anc.tout >= target.tout
                    JOIN ambit.grants g
                      ON g.resource_id = anc.id
                    JOIN ambit.role_permissions rp
                      ON rp.role_id = g.role_id
                     AND rp.permission_id = @p_perm
                    WHERE target.id = @p_res
                      AND g.subject_id = ANY(@p_subjects)
                      AND ((g.valid_from IS NOT NULL AND g.valid_from > pg_catalog.now())
                           OR (g.valid_until IS NOT NULL AND g.valid_until <= pg_catalog.now()))
                ) AS "Value"
                """,
                new NpgsqlParameter("p_res", NpgsqlDbType.Text) { Value = resourceId },
                new NpgsqlParameter("p_perm", NpgsqlDbType.Text) { Value = permission },
                new NpgsqlParameter("p_subjects", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = subjects })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Count > 0 && rows[0];
    }
}
