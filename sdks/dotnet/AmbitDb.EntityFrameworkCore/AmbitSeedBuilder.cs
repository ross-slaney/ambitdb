using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace AmbitDb.EntityFrameworkCore;

/// <summary>
/// Thrown when a custom role upsert attempts to assign permissions outside the caller's allowed permission boundary.
/// </summary>
public sealed class AmbitPermissionBoundaryException : InvalidOperationException
{
    public AmbitPermissionBoundaryException(string roleKey, IReadOnlyList<string> disallowedPermissions)
        : base($"Role '{roleKey}' requested permission(s) outside the allowed boundary: {string.Join(", ", disallowedPermissions)}.")
    {
        RoleKey = roleKey;
        DisallowedPermissions = disallowedPermissions;
    }

    public string RoleKey { get; }
    public IReadOnlyList<string> DisallowedPermissions { get; }
}

/// <summary>
/// Fluent builder for configuring permissions granted to a seeded AmbitDB role via
/// <see cref="AmbitSeedBuilder.Role(string, string?)"/>.
/// </summary>
public sealed class AmbitRoleSeedBuilder
{
    private readonly List<string> _permissions = [];
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    internal AmbitRoleSeedBuilder(string key, string? displayName)
    {
        Key = key;
        DisplayName = displayName;
    }

    public string Key { get; }
    public string? DisplayName { get; internal set; }
    internal IReadOnlyList<string> Permissions => _permissions;

    /// <summary>
    /// Grants the specified permission keys to this role. Can be chained multiple times.
    /// </summary>
    public AmbitRoleSeedBuilder Can(params string[] permissions)
    {
        ArgumentNullException.ThrowIfNull(permissions);

        foreach (var perm in permissions)
        {
            if (string.IsNullOrWhiteSpace(perm))
                continue;

            var trimmed = perm.Trim();
            if (_seen.Add(trimmed))
                _permissions.Add(trimmed);
        }

        return this;
    }
}

/// <summary>
/// Fluent builder for idempotently seeding an application's AmbitDB resource types, permissions, roles,
/// and optional root resource via <see cref="AmbitSeedExtensions.SeedAmbitAsync"/>.
/// </summary>
public sealed class AmbitSeedBuilder
{
    internal sealed record ResourceTypeSeed(string Key, string? DisplayName, string[] AllowedParents);
    internal sealed record PermissionSeed(string Key, string? Description, string? ResourceType, bool HasExplicitResourceType);
    internal sealed record RootResourceSeed(string RootId, string RootType, string Name);

    private readonly List<string> _resourceTypeOrder = [];
    private readonly Dictionary<string, ResourceTypeSeed> _resourceTypes = new(StringComparer.Ordinal);

    private readonly List<string> _permissionOrder = [];
    private readonly Dictionary<string, PermissionSeed> _permissions = new(StringComparer.Ordinal);

    private readonly List<string> _roleOrder = [];
    private readonly Dictionary<string, AmbitRoleSeedBuilder> _roles = new(StringComparer.Ordinal);

    private readonly List<string> _rootOrder = [];
    private readonly Dictionary<string, RootResourceSeed> _roots = new(StringComparer.Ordinal);

    /// <summary>
    /// Declares an AmbitDB resource type in <c>ambit.resource_types</c> and its allowed parent resource types.
    /// </summary>
    public AmbitSeedBuilder ResourceType(
        string key,
        string? displayName = null,
        IReadOnlyList<string>? allowedParents = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var trimmedKey = key.Trim();
        var parents = allowedParents?
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? [];

        if (!_resourceTypes.ContainsKey(trimmedKey))
            _resourceTypeOrder.Add(trimmedKey);

        _resourceTypes[trimmedKey] = new ResourceTypeSeed(trimmedKey, displayName, parents);
        return this;
    }

    /// <summary>
    /// Declares an AmbitDB resource type in <c>ambit.resource_types</c> with its allowed parent resource types.
    /// </summary>
    public AmbitSeedBuilder ResourceType(string key, IReadOnlyList<string> allowedParents)
        => ResourceType(key, displayName: null, allowedParents: allowedParents);

    /// <summary>
    /// Declares an AmbitDB permission in <c>ambit.permissions</c> with an optional target <paramref name="resourceType"/>.
    /// </summary>
    public AmbitSeedBuilder Permission(
        string key,
        string? description = null,
        string? resourceType = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var trimmedKey = key.Trim();
        var normalizedType = string.IsNullOrWhiteSpace(resourceType) ? null : resourceType.Trim();

        if (!_permissions.ContainsKey(trimmedKey))
            _permissionOrder.Add(trimmedKey);

        _permissions[trimmedKey] = new PermissionSeed(
            trimmedKey,
            description,
            normalizedType,
            HasExplicitResourceType: resourceType is not null);
        return this;
    }

    /// <summary>
    /// Declares an AmbitDB role in <c>ambit.roles</c> and returns an <see cref="AmbitRoleSeedBuilder"/> to bind permissions
    /// via <see cref="AmbitRoleSeedBuilder.Can"/>.
    /// </summary>
    public AmbitRoleSeedBuilder Role(string key, string? displayName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var trimmedKey = key.Trim();
        if (!_roles.TryGetValue(trimmedKey, out var roleBuilder))
        {
            roleBuilder = new AmbitRoleSeedBuilder(trimmedKey, displayName);
            _roles[trimmedKey] = roleBuilder;
            _roleOrder.Add(trimmedKey);
        }
        else if (displayName is not null)
        {
            roleBuilder.DisplayName = displayName;
        }

        return roleBuilder;
    }

    /// <summary>
    /// Ensures a root resource node exists in <c>ambit.resources</c> (with <c>parent_id = NULL</c>).
    /// </summary>
    public AmbitSeedBuilder EnsureRootResource(
        string rootId = "root",
        string rootType = "root",
        string name = "Root")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootType);

        var trimmedId = rootId.Trim();
        var trimmedType = rootType.Trim();

        if (!_roots.ContainsKey(trimmedId))
            _rootOrder.Add(trimmedId);

        _roots[trimmedId] = new RootResourceSeed(trimmedId, trimmedType, name ?? trimmedId);
        return this;
    }

    internal IReadOnlyList<ResourceTypeSeed> GetOrderedResourceTypes()
    {
        var result = new List<ResourceTypeSeed>(_resourceTypes.Count);
        var state = new Dictionary<string, int>(_resourceTypes.Count, StringComparer.Ordinal);

        void Visit(string key)
        {
            if (state.TryGetValue(key, out var s) && s is 1 or 2)
                return;
            if (!_resourceTypes.TryGetValue(key, out var seed))
                return;

            state[key] = 1;
            foreach (var parent in seed.AllowedParents)
            {
                if (!string.Equals(parent, key, StringComparison.Ordinal) && _resourceTypes.ContainsKey(parent))
                    Visit(parent);
            }

            state[key] = 2;
            result.Add(seed);
        }

        foreach (var key in _resourceTypeOrder)
            Visit(key);

        return result;
    }

    internal IReadOnlyList<PermissionSeed> GetPermissions()
        => _permissionOrder.Select(k => _permissions[k]).ToList();

    internal IReadOnlyList<AmbitRoleSeedBuilder> GetRoles()
        => _roleOrder.Select(k => _roles[k]).ToList();

    internal IReadOnlyList<RootResourceSeed> GetRoots()
        => _rootOrder.Select(k => _roots[k]).ToList();

    internal bool HasResourceType(string key) => _resourceTypes.ContainsKey(key);
}

public static class AmbitSeedExtensions
{
    /// <summary>
    /// Idempotently synchronizes <c>ambit.resource_types</c>, <c>ambit.permissions</c>, <c>ambit.roles</c> /
    /// <c>ambit.role_permissions</c>, optional root resource(s), and indexed entity tables
    /// (<see cref="AmbitSchemaExtensions.EnsureAmbitSchemaAsync"/>).
    /// </summary>
    public static async Task SeedAmbitAsync(
        this DbContext dbContext,
        Action<AmbitSeedBuilder> configure,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(configure);

        var builder = new AmbitSeedBuilder();
        configure(builder);

        await dbContext.Database
            .ExecuteSqlRawAsync("CREATE EXTENSION IF NOT EXISTS pg_ambit;", cancellationToken)
            .ConfigureAwait(false);

        foreach (var rt in builder.GetOrderedResourceTypes())
        {
            await dbContext.DefineResourceTypeAsync(rt.Key, rt.AllowedParents, cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (var perm in builder.GetPermissions())
        {
            var pId = new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = perm.Key };
            var pRt = new NpgsqlParameter("p_rt", NpgsqlDbType.Text)
            {
                Value = (object?)perm.ResourceType ?? DBNull.Value
            };

            var sql = perm.HasExplicitResourceType
                ? """
                  INSERT INTO ambit.permissions (id, resource_type)
                  VALUES (@p_id, @p_rt)
                  ON CONFLICT (id) DO UPDATE
                  SET resource_type = EXCLUDED.resource_type;
                  """
                : """
                  INSERT INTO ambit.permissions (id, resource_type)
                  VALUES (@p_id, @p_rt)
                  ON CONFLICT (id) DO NOTHING;
                  """;

            await dbContext.Database
                .ExecuteSqlRawAsync(sql, [pId, pRt], cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (var role in builder.GetRoles())
        {
            await dbContext.DefineRoleAsync(role.Key, role.Permissions, role.DisplayName, cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (var root in builder.GetRoots())
        {
            if (!builder.HasResourceType(root.RootType))
            {
                var pType = new NpgsqlParameter("p_type", NpgsqlDbType.Text) { Value = root.RootType };
                await dbContext.Database.ExecuteSqlRawAsync(
                    """
                    INSERT INTO ambit.resource_types (id, allowed_parents)
                    VALUES (@p_type, ARRAY[]::text[])
                    ON CONFLICT (id) DO NOTHING;
                    """,
                    [pType],
                    cancellationToken).ConfigureAwait(false);
            }

            var pId = new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = root.RootId };
            var pRt = new NpgsqlParameter("p_rt", NpgsqlDbType.Text) { Value = root.RootType };
            var pName = new NpgsqlParameter("p_name", NpgsqlDbType.Text) { Value = root.Name };

            await dbContext.Database.ExecuteSqlRawAsync(
                """
                SELECT ambit.ensure_resource(
                    p_id            => @p_id,
                    p_resource_type => @p_rt,
                    p_parent_id     => NULL,
                    p_name          => @p_name,
                    p_is_active     => true);
                """,
                [pId, pRt, pName],
                cancellationToken).ConfigureAwait(false);
        }

        await dbContext.EnsureAmbitSchemaAsync(cancellationToken).ConfigureAwait(false);
    }
}

public static class AmbitCustomRoleExtensions
{
    /// <summary>
    /// Creates or updates a role in <c>ambit.roles</c> / <c>ambit.role_permissions</c> via <c>ambit.define_role</c>,
    /// enforcing an optional <paramref name="allowedPermissionsBoundary"/> so tenant-scoped custom roles can never
    /// escalate beyond allowed permissions.
    /// </summary>
    public static Task UpsertRoleAsync(
        this DbContext dbContext,
        string roleKey,
        IReadOnlyList<string> permissions,
        string? displayName = null,
        IReadOnlyCollection<string>? allowedPermissionsBoundary = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleKey);
        ArgumentNullException.ThrowIfNull(permissions);

        var normalized = permissions
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (allowedPermissionsBoundary is not null)
        {
            var allowedSet = new HashSet<string>(
                allowedPermissionsBoundary
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p => p.Trim()),
                StringComparer.Ordinal);

            var disallowed = normalized
                .Where(p => !allowedSet.Contains(p))
                .ToArray();

            if (disallowed.Length > 0)
                throw new AmbitPermissionBoundaryException(roleKey.Trim(), disallowed);
        }

        return dbContext.DefineRoleAsync(roleKey.Trim(), normalized, displayName, cancellationToken);
    }

    /// <summary>
    /// Deletes a role from <c>ambit.roles</c> (cascading its <c>ambit.role_permissions</c> and <c>ambit.grants</c>)
    /// via <c>ambit.delete_role</c>. Returns the number of roles deleted (<c>1</c> if deleted, <c>0</c> if not found).
    /// </summary>
    public static async Task<int> DeleteRoleAsync(
        this DbContext dbContext,
        string roleKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleKey);

        var pRole = new NpgsqlParameter("p_role", NpgsqlDbType.Text) { Value = roleKey.Trim() };
        var rows = await dbContext.Database
            .SqlQueryRaw<int>("SELECT ambit.delete_role(p_role_id => @p_role) AS \"Value\"", pRole)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Count > 0 ? rows[0] : 0;
    }
}
