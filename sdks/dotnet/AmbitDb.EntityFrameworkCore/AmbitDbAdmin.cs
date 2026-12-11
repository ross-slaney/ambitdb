using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

namespace AmbitDb.EntityFrameworkCore;

public sealed record AmbitGrantRecord(
    string Id,
    string SubjectId,
    string RoleId,
    string ResourceId,
    DateTimeOffset? ValidFrom,
    DateTimeOffset? ValidUntil);

public sealed record AmbitResourceRecord(
    string Id,
    string? ParentId,
    string ResourceType,
    string Name,
    bool IsActive);

public sealed record AmbitPrincipalRecord(
    string Id,
    string PrincipalType,
    string DisplayName,
    bool IsActive,
    DateTimeOffset? ExpiresAt = null)
{
    public AmbitPrincipalRecord(string id, string principalType, string displayName, bool isActive)
        : this(id, principalType, displayName, isActive, null)
    {
    }
}

public sealed record AmbitPrincipalLogin(
    string PgRole,
    string Password,
    string PrincipalId,
    string? ScopeResourceId)
{
    /// <summary>
    /// Builds a ready-to-use Npgsql connection string from <paramref name="baseConnectionString"/> with
    /// <c>Username</c> and <c>Password</c> replaced by this principal login's credentials.
    /// </summary>
    public string BuildConnectionString(string baseConnectionString, bool disableResetOnClose = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseConnectionString);

        var builder = new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            Username = PgRole,
            Password = Password
        };
        if (disableResetOnClose)
            builder.NoResetOnClose = true;

        return builder.ConnectionString;
    }
}

public sealed record AmbitGroupMemberRecord(
    string GroupId,
    string MemberId);

public sealed record AmbitRoleRecord(
    string Id,
    string Name,
    IReadOnlyList<string> Permissions);

/// <summary>
/// DI-friendly administration client for managing <c>pg_ambit</c> catalog records using a dedicated admin
/// connection pool (separate from the fail-closed delegate pool used by application <c>DbContext</c>s).
/// </summary>
public interface IAmbitAdminClient
{
    Task EnsureExtensionAsync(CancellationToken cancellationToken = default);

    Task EnsureDelegateRoleAsync(
        string roleName,
        string password,
        IReadOnlyList<string>? grantDmlSchemas = null,
        CancellationToken cancellationToken = default);

    Task RegisterDbRoleAsync(
        string roleName,
        string mode,
        string? principalId = null,
        string? scopeResourceId = null,
        CancellationToken cancellationToken = default);

    Task UpsertResourceTypeAsync(
        string typeKey,
        IReadOnlyList<string>? allowedParents = null,
        CancellationToken cancellationToken = default);

    Task UpsertPermissionAsync(
        string permissionKey,
        string? resourceType = null,
        CancellationToken cancellationToken = default);

    Task UpsertRoleAsync(
        string roleKey,
        IReadOnlyList<string> permissionKeys,
        string? displayName = null,
        CancellationToken cancellationToken = default);

    Task DefineRoleAsync(
        string roleKey,
        IReadOnlyList<string> permissionKeys,
        string? displayName = null,
        CancellationToken cancellationToken = default);

    Task<int> DeleteRoleAsync(
        string roleKey,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AmbitRoleRecord>> GetRolesAsync(
        IReadOnlyList<string>? roleIds = null,
        CancellationToken cancellationToken = default);

    Task UpsertPrincipalAsync(
        string principalId,
        string kind = "user",
        string? displayName = null,
        bool isActive = true,
        CancellationToken cancellationToken = default);

    Task UpsertPrincipalAsync(
        string principalId,
        string kind,
        string? displayName,
        bool isActive,
        DateTimeOffset? expiresAt,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AmbitPrincipalRecord>> GetPrincipalsAsync(
        IReadOnlyList<string>? principalIds = null,
        string? principalType = null,
        CancellationToken cancellationToken = default);

    Task AddGroupMemberAsync(
        string groupId,
        string memberId,
        CancellationToken cancellationToken = default);

    Task<int> RemoveGroupMemberAsync(
        string groupId,
        string memberId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AmbitGroupMemberRecord>> GetGroupMembersAsync(
        IReadOnlyList<string>? groupIds = null,
        IReadOnlyList<string>? memberIds = null,
        CancellationToken cancellationToken = default);

    Task<string> CreateResourceAsync(
        string resourceId,
        string resourceType,
        string? parentId = null,
        string? displayName = null,
        CancellationToken cancellationToken = default);

    Task<string> EnsureResourceAsync(
        string resourceId,
        string resourceType,
        string? parentId = null,
        string? displayName = null,
        bool isActive = true,
        CancellationToken cancellationToken = default);

    Task<int> UpdateResourceNameAsync(
        string resourceId,
        string name,
        CancellationToken cancellationToken = default);

    Task<int> SetResourceActiveAsync(
        string resourceId,
        bool isActive,
        CancellationToken cancellationToken = default);

    Task<int> MoveResourceAsync(
        string resourceId,
        string? newParentId,
        CancellationToken cancellationToken = default);

    Task<int> DeleteResourceAsync(
        string resourceId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AmbitResourceRecord>> GetResourcesAsync(
        IReadOnlyList<string>? resourceIds = null,
        string? resourceType = null,
        string? parentId = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetSubtreeResourceIdsAsync(
        string rootResourceId,
        CancellationToken cancellationToken = default);

    Task<string> GrantAsync(
        string subjectId,
        string roleId,
        string resourceId,
        DateTimeOffset? validFrom = null,
        DateTimeOffset? validUntil = null,
        CancellationToken cancellationToken = default);

    Task<string> UpsertGrantAsync(
        string subjectId,
        string roleId,
        string resourceId,
        DateTimeOffset? validFrom = null,
        DateTimeOffset? validUntil = null,
        string? grantId = null,
        CancellationToken cancellationToken = default);

    Task<int> RevokeAsync(
        string subjectId,
        string roleId,
        string resourceId,
        CancellationToken cancellationToken = default);

    Task<int> RevokeByIdAsync(
        string grantId,
        CancellationToken cancellationToken = default);

    Task<int> RevokeGrantsAsync(
        IReadOnlyList<string>? subjectIds = null,
        IReadOnlyList<string>? roleIds = null,
        IReadOnlyList<string>? resourceIds = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AmbitGrantRecord>> QueryGrantsAsync(
        IReadOnlyList<string>? subjectIds = null,
        IReadOnlyList<string>? roleIds = null,
        IReadOnlyList<string>? resourceIds = null,
        DateTimeOffset? activeAt = null,
        CancellationToken cancellationToken = default);

    Task<bool> CanAsync(
        string principalId,
        string permissionKey,
        string resourceId,
        CancellationToken cancellationToken = default);

    Task<bool> AllowsAsync(
        string principalId,
        string permission,
        string resourceId,
        CancellationToken cancellationToken = default);

    Task<AmbitPermissionMatrix> AllowsBatchAsync(
        string principalId,
        IReadOnlyList<string> permissions,
        IReadOnlyList<string> resourceIds,
        CancellationToken cancellationToken = default);

    Task<string> GrantRoleAsync(
        string subjectId,
        string roleKey,
        string resourceId,
        DateTimeOffset? validFrom = null,
        DateTimeOffset? validUntil = null,
        CancellationToken cancellationToken = default);

    Task<int> RevokeRoleAsync(
        string subjectId,
        string roleKey,
        string resourceId,
        CancellationToken cancellationToken = default);

    Task IndexTableAsync(
        string tableName,
        string resourceColumn = "resource_id",
        string? resourceType = null,
        bool ownsResource = false,
        string? parentColumn = null,
        string? parentTable = null,
        string? creatorRoleKey = null,
        CancellationToken cancellationToken = default);

    Task<AmbitPrincipalLogin> CreatePrincipalLoginAsync(
        string principalId,
        string? password = null,
        string? scopeResourceId = null,
        bool readOnly = false,
        CancellationToken cancellationToken = default);

    Task<int> RevokePrincipalLoginAsync(
        string principalId,
        CancellationToken cancellationToken = default);

    Task ProtectTableAsync(
        string tableName,
        string resourceType,
        string selectPermission,
        string? insertPermission = null,
        string? deletePermission = null,
        string? updateDefaultPermission = null,
        string resourceColumn = "resource_id",
        bool ownsResource = true,
        string? parentColumn = null,
        string? parentTable = null,
        string? creatorRoleKey = null,
        string? columnPoliciesJson = null,
        string? ownerColumn = null,
        string? createdByColumn = null,
        bool grantDelegates = true,
        CancellationToken cancellationToken = default);

    Task SetColumnPolicyAsync(
        string tableName,
        string columnName,
        string mode = "permission",
        string? updatePermission = null,
        string? actionKey = null,
        IReadOnlyList<string>? actionKeys = null,
        CancellationToken cancellationToken = default);

    Task SetImmutableColumnsAsync(
        string tableName,
        IReadOnlyList<string> columns,
        CancellationToken cancellationToken = default);

    Task SetActionOnlyColumnsAsync(
        string tableName,
        IReadOnlyList<string> columns,
        IReadOnlyList<string> actionKeys,
        string? updatePermission = null,
        CancellationToken cancellationToken = default);

    Task GrantDelegateAccessAsync(
        string tableName,
        string? roleName = null,
        CancellationToken cancellationToken = default);

    Task SyncDelegateGrantsAsync(
        string? roleName = null,
        CancellationToken cancellationToken = default);

    Task EnablePostgRestAsync(
        string schema = "public",
        CancellationToken cancellationToken = default);

    Task CreateSortIndexAsync(
        string tableName,
        string indexName,
        string sortExpression,
        string tieExpression = "id",
        CancellationToken cancellationToken = default);

    Task RegisterActionAsync(
        string actionKey,
        string requiredPermission,
        string handlerSql,
        IReadOnlyList<string>? allowedGrantRoles = null,
        bool allowCatalogOps = false,
        CancellationToken cancellationToken = default);
}

public sealed class AmbitAdminClient : IAmbitAdminClient, IAsyncDisposable, IDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsDataSource;

    public AmbitAdminClient(string adminConnectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adminConnectionString);
        _dataSource = NpgsqlDataSource.Create(adminConnectionString);
        _ownsDataSource = true;
    }

    public AmbitAdminClient(NpgsqlDataSource adminDataSource, bool ownsDataSource = false)
    {
        ArgumentNullException.ThrowIfNull(adminDataSource);
        _dataSource = adminDataSource;
        _ownsDataSource = ownsDataSource;
    }

    public async Task EnsureExtensionAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.EnsureExtensionAsync(conn, cancellationToken).ConfigureAwait(false);
    }

    public async Task EnsureDelegateRoleAsync(
        string roleName,
        string password,
        IReadOnlyList<string>? grantDmlSchemas = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.EnsureDelegateRoleAsync(conn, roleName, password, grantDmlSchemas, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RegisterDbRoleAsync(
        string roleName,
        string mode,
        string? principalId = null,
        string? scopeResourceId = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.RegisterDbRoleAsync(conn, roleName, mode, principalId, scopeResourceId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task UpsertResourceTypeAsync(
        string typeKey,
        IReadOnlyList<string>? allowedParents = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.UpsertResourceTypeAsync(conn, typeKey, allowedParents, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task UpsertPermissionAsync(
        string permissionKey,
        string? resourceType = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.UpsertPermissionAsync(conn, permissionKey, resourceType, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task UpsertRoleAsync(
        string roleKey,
        IReadOnlyList<string> permissionKeys,
        string? displayName = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.UpsertRoleAsync(conn, roleKey, permissionKeys, displayName, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task DefineRoleAsync(
        string roleKey,
        IReadOnlyList<string> permissionKeys,
        string? displayName = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.DefineRoleAsync(conn, roleKey, permissionKeys, displayName, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<int> DeleteRoleAsync(
        string roleKey,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.DeleteRoleAsync(conn, roleKey, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AmbitRoleRecord>> GetRolesAsync(
        IReadOnlyList<string>? roleIds = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.GetRolesAsync(conn, roleIds, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertPrincipalAsync(
        string principalId,
        string kind = "user",
        string? displayName = null,
        bool isActive = true,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.UpsertPrincipalAsync(conn, principalId, kind, displayName ?? string.Empty, isActive, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task UpsertPrincipalAsync(
        string principalId,
        string kind,
        string? displayName,
        bool isActive,
        DateTimeOffset? expiresAt,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.UpsertPrincipalAsync(conn, principalId, kind, displayName ?? string.Empty, isActive, expiresAt, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AmbitPrincipalRecord>> GetPrincipalsAsync(
        IReadOnlyList<string>? principalIds = null,
        string? principalType = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.GetPrincipalsAsync(conn, principalIds, principalType, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task AddGroupMemberAsync(
        string groupId,
        string memberId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.AddGroupMemberAsync(conn, groupId, memberId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> RemoveGroupMemberAsync(
        string groupId,
        string memberId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.RemoveGroupMemberAsync(conn, groupId, memberId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AmbitGroupMemberRecord>> GetGroupMembersAsync(
        IReadOnlyList<string>? groupIds = null,
        IReadOnlyList<string>? memberIds = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.GetGroupMembersAsync(conn, groupIds, memberIds, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<string> CreateResourceAsync(
        string resourceId,
        string resourceType,
        string? parentId = null,
        string? displayName = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.CreateResourceAsync(conn, resourceId, parentId, resourceType, displayName ?? string.Empty, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<string> EnsureResourceAsync(
        string resourceId,
        string resourceType,
        string? parentId = null,
        string? displayName = null,
        bool isActive = true,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.EnsureResourceAsync(conn, resourceId, parentId, resourceType, displayName ?? string.Empty, isActive, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<int> UpdateResourceNameAsync(
        string resourceId,
        string name,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.UpdateResourceNameAsync(conn, resourceId, name, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<int> SetResourceActiveAsync(
        string resourceId,
        bool isActive,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.SetResourceActiveAsync(conn, resourceId, isActive, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<int> MoveResourceAsync(
        string resourceId,
        string? newParentId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.MoveResourceAsync(conn, resourceId, newParentId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<int> DeleteResourceAsync(
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.DeleteResourceAsync(conn, resourceId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AmbitResourceRecord>> GetResourcesAsync(
        IReadOnlyList<string>? resourceIds = null,
        string? resourceType = null,
        string? parentId = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.GetResourcesAsync(conn, resourceIds, resourceType, parentId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> GetSubtreeResourceIdsAsync(
        string rootResourceId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.GetSubtreeResourceIdsAsync(conn, rootResourceId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<string> GrantAsync(
        string subjectId,
        string roleId,
        string resourceId,
        DateTimeOffset? validFrom = null,
        DateTimeOffset? validUntil = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.GrantAsync(conn, subjectId, roleId, resourceId, validFrom, validUntil, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<string> UpsertGrantAsync(
        string subjectId,
        string roleId,
        string resourceId,
        DateTimeOffset? validFrom = null,
        DateTimeOffset? validUntil = null,
        string? grantId = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.UpsertGrantAsync(conn, subjectId, roleId, resourceId, validFrom, validUntil, grantId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<int> RevokeAsync(
        string subjectId,
        string roleId,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.RevokeAsync(conn, subjectId, roleId, resourceId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<int> RevokeByIdAsync(
        string grantId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.RevokeByIdAsync(conn, grantId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> RevokeGrantsAsync(
        IReadOnlyList<string>? subjectIds = null,
        IReadOnlyList<string>? roleIds = null,
        IReadOnlyList<string>? resourceIds = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.RevokeGrantsAsync(conn, subjectIds, roleIds, resourceIds, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AmbitGrantRecord>> QueryGrantsAsync(
        IReadOnlyList<string>? subjectIds = null,
        IReadOnlyList<string>? roleIds = null,
        IReadOnlyList<string>? resourceIds = null,
        DateTimeOffset? activeAt = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.QueryGrantsAsync(conn, subjectIds, roleIds, resourceIds, activeAt, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> CanAsync(
        string principalId,
        string permissionKey,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.CanAsync(conn, principalId, permissionKey, resourceId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> AllowsAsync(
        string principalId,
        string permission,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.AllowsAsync(conn, principalId, permission, resourceId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<AmbitPermissionMatrix> AllowsBatchAsync(
        string principalId,
        IReadOnlyList<string> permissions,
        IReadOnlyList<string> resourceIds,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.AllowsBatchAsync(conn, principalId, permissions, resourceIds, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<string> GrantRoleAsync(
        string subjectId,
        string roleKey,
        string resourceId,
        DateTimeOffset? validFrom = null,
        DateTimeOffset? validUntil = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.GrantRoleAsync(conn, subjectId, roleKey, resourceId, validFrom, validUntil, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<int> RevokeRoleAsync(
        string subjectId,
        string roleKey,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.RevokeRoleAsync(conn, subjectId, roleKey, resourceId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task IndexTableAsync(
        string tableName,
        string resourceColumn = "resource_id",
        string? resourceType = null,
        bool ownsResource = false,
        string? parentColumn = null,
        string? parentTable = null,
        string? creatorRoleKey = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.IndexTableAsync(
            conn, tableName, resourceColumn, resourceType, ownsResource, parentColumn, parentTable, creatorRoleKey, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<AmbitPrincipalLogin> CreatePrincipalLoginAsync(
        string principalId,
        string? password = null,
        string? scopeResourceId = null,
        bool readOnly = false,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.CreatePrincipalLoginAsync(conn, principalId, password, scopeResourceId, readOnly, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<int> RevokePrincipalLoginAsync(
        string principalId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AmbitDbAdmin.RevokePrincipalLoginAsync(conn, principalId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task ProtectTableAsync(
        string tableName,
        string resourceType,
        string selectPermission,
        string? insertPermission = null,
        string? deletePermission = null,
        string? updateDefaultPermission = null,
        string resourceColumn = "resource_id",
        bool ownsResource = true,
        string? parentColumn = null,
        string? parentTable = null,
        string? creatorRoleKey = null,
        string? columnPoliciesJson = null,
        string? ownerColumn = null,
        string? createdByColumn = null,
        bool grantDelegates = true,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.ProtectTableAsync(
            conn,
            tableName,
            resourceType,
            selectPermission,
            insertPermission,
            deletePermission,
            updateDefaultPermission,
            resourceColumn,
            ownsResource,
            parentColumn,
            parentTable,
            creatorRoleKey,
            columnPoliciesJson,
            ownerColumn,
            createdByColumn,
            grantDelegates,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task SetColumnPolicyAsync(
        string tableName,
        string columnName,
        string mode = "permission",
        string? updatePermission = null,
        string? actionKey = null,
        IReadOnlyList<string>? actionKeys = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.SetColumnPolicyAsync(
            conn, tableName, columnName, mode, updatePermission, actionKey, actionKeys, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task SetImmutableColumnsAsync(
        string tableName,
        IReadOnlyList<string> columns,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.SetImmutableColumnsAsync(conn, tableName, columns, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task SetActionOnlyColumnsAsync(
        string tableName,
        IReadOnlyList<string> columns,
        IReadOnlyList<string> actionKeys,
        string? updatePermission = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.SetActionOnlyColumnsAsync(conn, tableName, columns, actionKeys, updatePermission, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task GrantDelegateAccessAsync(
        string tableName,
        string? roleName = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.GrantDelegateAccessAsync(conn, tableName, roleName, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task SyncDelegateGrantsAsync(
        string? roleName = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.SyncDelegateGrantsAsync(conn, roleName, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task EnablePostgRestAsync(
        string schema = "public",
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.EnablePostgRestAsync(conn, schema, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task CreateSortIndexAsync(
        string tableName,
        string indexName,
        string sortExpression,
        string tieExpression = "id",
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.CreateSortIndexAsync(conn, tableName, indexName, sortExpression, tieExpression, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RegisterActionAsync(
        string actionKey,
        string requiredPermission,
        string handlerSql,
        IReadOnlyList<string>? allowedGrantRoles = null,
        bool allowCatalogOps = false,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await AmbitDbAdmin.RegisterActionAsync(conn, actionKey, requiredPermission, handlerSql, allowedGrantRoles, allowCatalogOps, cancellationToken)
            .ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_ownsDataSource)
            _dataSource.Dispose();
    }

    public ValueTask DisposeAsync()
        => _ownsDataSource ? _dataSource.DisposeAsync() : ValueTask.CompletedTask;
}

public static partial class AmbitDbAdmin
{
    [GeneratedRegex("^[a-zA-Z_][a-zA-Z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeIdentifierRegex();

    private static void ValidateIdentifier(string identifier, string paramName)
    {
        if (string.IsNullOrWhiteSpace(identifier) || !SafeIdentifierRegex().IsMatch(identifier))
            throw new ArgumentException($"Invalid PostgreSQL identifier '{identifier}'.", paramName);
    }

    public static async Task EnsureExtensionAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var cmd = new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS pg_ambit", connection);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task EnsureDelegateRoleAsync(
        NpgsqlConnection connection,
        string roleName,
        string password,
        IReadOnlyList<string>? grantDmlSchemas = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ValidateIdentifier(roleName, nameof(roleName));
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        var quotedPassword = password.Replace("'", "''", StringComparison.Ordinal);
        await using (var roleCmd = new NpgsqlCommand($"""
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{roleName}') THEN
                    EXECUTE 'CREATE ROLE "{roleName}" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT PASSWORD ''{quotedPassword}''';
                ELSE
                    EXECUTE 'ALTER ROLE "{roleName}" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT PASSWORD ''{quotedPassword}''';
                END IF;
            END $$;
            """, connection))
        {
            await roleCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await RegisterDbRoleAsync(connection, roleName, "delegate", cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (grantDmlSchemas is { Count: > 0 })
        {
            foreach (var schema in grantDmlSchemas.Distinct(StringComparer.Ordinal))
            {
                ValidateIdentifier(schema, nameof(grantDmlSchemas));
                if (string.Equals(schema, "ambit", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(schema, "ambit_sys", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException($"Delegate role must not be granted DML on internal schema '{schema}'.", nameof(grantDmlSchemas));
                }

                await using var grantCmd = new NpgsqlCommand($"""
                    CREATE SCHEMA IF NOT EXISTS "{schema}";
                    GRANT USAGE ON SCHEMA "{schema}" TO "{roleName}";
                    GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA "{schema}" TO "{roleName}";
                    GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA "{schema}" TO "{roleName}";
                    ALTER DEFAULT PRIVILEGES IN SCHEMA "{schema}" GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO "{roleName}";
                    ALTER DEFAULT PRIVILEGES IN SCHEMA "{schema}" GRANT USAGE, SELECT ON SEQUENCES TO "{roleName}";
                    """, connection);
                await grantCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public static async Task RegisterDbRoleAsync(
        NpgsqlConnection connection,
        string roleName,
        string mode,
        string? principalId = null,
        string? scopeResourceId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleName);
        if (mode is not ("admin" or "direct" or "delegate"))
            throw new ArgumentException("mode must be 'admin', 'direct', or 'delegate'.", nameof(mode));

        await using var cmd = new NpgsqlCommand(
            "SELECT ambit.register_db_role($1::name, $2, $3, $4)", connection);
        cmd.Parameters.AddWithValue(roleName);
        cmd.Parameters.AddWithValue(mode);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)principalId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)scopeResourceId ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task UpsertResourceTypeAsync(
        NpgsqlConnection connection,
        string typeKey,
        IReadOnlyList<string>? allowedParents = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(typeKey);

        await using var cmd = new NpgsqlCommand("""
            INSERT INTO ambit.resource_types (id, allowed_parents)
            VALUES ($1, $2)
            ON CONFLICT (id) DO UPDATE
            SET allowed_parents = EXCLUDED.allowed_parents
            """, connection);
        cmd.Parameters.AddWithValue(typeKey);
        cmd.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
            Value = allowedParents is null ? Array.Empty<string>() : allowedParents.ToArray()
        });
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task UpsertPermissionAsync(
        NpgsqlConnection connection,
        string permissionKey,
        string? resourceType = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(permissionKey);

        await using var cmd = new NpgsqlCommand("""
            INSERT INTO ambit.permissions (id, resource_type)
            VALUES ($1, $2)
            ON CONFLICT (id) DO UPDATE
            SET resource_type = EXCLUDED.resource_type
            """, connection);
        cmd.Parameters.AddWithValue(permissionKey);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)resourceType ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task UpsertRoleAsync(
        NpgsqlConnection connection,
        string roleKey,
        IReadOnlyList<string> permissionKeys,
        string? displayName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleKey);
        ArgumentNullException.ThrowIfNull(permissionKeys);

        var perms = permissionKeys
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var roleCmd = new NpgsqlCommand("""
            INSERT INTO ambit.roles (id, name)
            VALUES ($1, $2)
            ON CONFLICT (id) DO UPDATE
            SET name = EXCLUDED.name
            """, connection, tx))
        {
            roleCmd.Parameters.AddWithValue(roleKey);
            roleCmd.Parameters.AddWithValue(displayName ?? roleKey);
            await roleCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var delCmd = new NpgsqlCommand("""
            DELETE FROM ambit.role_permissions
            WHERE role_id = $1 AND NOT (permission_id = ANY($2))
            """, connection, tx))
        {
            delCmd.Parameters.AddWithValue(roleKey);
            delCmd.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
                Value = perms
            });
            await delCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (perms.Length > 0)
        {
            await using var insCmd = new NpgsqlCommand("""
                INSERT INTO ambit.role_permissions (role_id, permission_id)
                SELECT $1, p FROM unnest($2) AS p
                ON CONFLICT (role_id, permission_id) DO NOTHING
                """, connection, tx);
            insCmd.Parameters.AddWithValue(roleKey);
            insCmd.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
                Value = perms
            });
            await insCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task DefineRoleAsync(
        NpgsqlConnection connection,
        string roleKey,
        IReadOnlyList<string> permissionKeys,
        string? displayName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleKey);
        ArgumentNullException.ThrowIfNull(permissionKeys);

        var perms = permissionKeys
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        await using var cmd = new NpgsqlCommand(
            "SELECT ambit.define_role($1, $2, $3)", connection);
        cmd.Parameters.AddWithValue(roleKey);
        cmd.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
            Value = perms
        });
        cmd.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Text,
            Value = (object?)displayName ?? DBNull.Value
        });
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task UpsertPrincipalAsync(
        NpgsqlConnection connection,
        string id,
        string principalType = "user",
        string displayName = "",
        bool isActive = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        await using var cmd = new NpgsqlCommand("""
            INSERT INTO ambit.principals (id, principal_type, display_name, is_active)
            VALUES ($1, $2, $3, $4)
            ON CONFLICT (id) DO UPDATE
            SET principal_type = EXCLUDED.principal_type,
                display_name   = EXCLUDED.display_name,
                is_active      = EXCLUDED.is_active
            """, connection);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(principalType);
        cmd.Parameters.AddWithValue(displayName);
        cmd.Parameters.AddWithValue(isActive);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task AddGroupMemberAsync(
        NpgsqlConnection connection,
        string groupId,
        string memberId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberId);

        await using var cmd = new NpgsqlCommand("""
            INSERT INTO ambit.group_members (group_id, member_id)
            VALUES ($1, $2)
            ON CONFLICT (group_id, member_id) DO NOTHING
            """, connection);
        cmd.Parameters.AddWithValue(groupId);
        cmd.Parameters.AddWithValue(memberId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<int> RemoveGroupMemberAsync(
        NpgsqlConnection connection,
        string groupId,
        string memberId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberId);

        await using var cmd = new NpgsqlCommand("""
            DELETE FROM ambit.group_members
            WHERE group_id = $1 AND member_id = $2
            """, connection);
        cmd.Parameters.AddWithValue(groupId);
        cmd.Parameters.AddWithValue(memberId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string> CreateResourceAsync(
        NpgsqlConnection connection,
        string id,
        string? parentId,
        string resourceType,
        string name = "",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceType);

        await using var cmd = new NpgsqlCommand(
            "SELECT ambit.create_resource($1, $2, $3, $4)", connection);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)parentId ?? DBNull.Value });
        cmd.Parameters.AddWithValue(resourceType);
        cmd.Parameters.AddWithValue(name);
        return (string)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    public static async Task<int> SetResourceActiveAsync(
        NpgsqlConnection connection,
        string resourceId,
        bool isActive,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

        await using var cmd = new NpgsqlCommand(
            "UPDATE ambit.resources SET is_active = $1 WHERE id = $2", connection);
        cmd.Parameters.AddWithValue(isActive);
        cmd.Parameters.AddWithValue(resourceId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<int> MoveResourceAsync(
        NpgsqlConnection connection,
        string resourceId,
        string? newParentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

        await using var cmd = new NpgsqlCommand(
            "UPDATE ambit.resources SET parent_id = $1 WHERE id = $2", connection);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)newParentId ?? DBNull.Value });
        cmd.Parameters.AddWithValue(resourceId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string> GrantAsync(
        NpgsqlConnection connection,
        string subjectId,
        string roleId,
        string resourceId,
        DateTimeOffset? validFrom = null,
        DateTimeOffset? validUntil = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

        await using var cmd = new NpgsqlCommand("""
            INSERT INTO ambit.grants (subject_id, role_id, resource_id, valid_from, valid_until)
            VALUES ($1, $2, $3, $4, $5)
            RETURNING id
            """, connection);
        cmd.Parameters.AddWithValue(subjectId);
        cmd.Parameters.AddWithValue(roleId);
        cmd.Parameters.AddWithValue(resourceId);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)validFrom ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)validUntil ?? DBNull.Value });
        return (string)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    public static async Task<int> RevokeAsync(
        NpgsqlConnection connection,
        string subjectId,
        string roleId,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        await using var cmd = new NpgsqlCommand("""
            DELETE FROM ambit.grants
            WHERE subject_id = $1 AND role_id = $2 AND resource_id = $3
            """, connection);
        cmd.Parameters.AddWithValue(subjectId);
        cmd.Parameters.AddWithValue(roleId);
        cmd.Parameters.AddWithValue(resourceId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<int> RevokeByIdAsync(
        NpgsqlConnection connection,
        string grantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        await using var cmd = new NpgsqlCommand("DELETE FROM ambit.grants WHERE id = $1", connection);
        cmd.Parameters.AddWithValue(grantId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string> UpsertGrantAsync(
        NpgsqlConnection connection,
        string subjectId,
        string roleId,
        string resourceId,
        DateTimeOffset? validFrom = null,
        DateTimeOffset? validUntil = null,
        string? grantId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

        await using (var existingCmd = new NpgsqlCommand("""
            SELECT id FROM ambit.grants
            WHERE subject_id = $1 AND role_id = $2 AND resource_id = $3
            ORDER BY id
            LIMIT 1
            """, connection))
        {
            existingCmd.Parameters.AddWithValue(subjectId);
            existingCmd.Parameters.AddWithValue(roleId);
            existingCmd.Parameters.AddWithValue(resourceId);
            if (await existingCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string existingId)
            {
                await using var updateCmd = new NpgsqlCommand("""
                    UPDATE ambit.grants
                    SET valid_from = $1, valid_until = $2
                    WHERE id = $3
                    """, connection);
                updateCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)validFrom ?? DBNull.Value });
                updateCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)validUntil ?? DBNull.Value });
                updateCmd.Parameters.AddWithValue(existingId);
                await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return existingId;
            }
        }

        var id = string.IsNullOrWhiteSpace(grantId) ? Guid.CreateVersion7().ToString("D") : grantId;
        await using var insertCmd = new NpgsqlCommand("""
            INSERT INTO ambit.grants (id, subject_id, role_id, resource_id, valid_from, valid_until)
            VALUES ($1, $2, $3, $4, $5, $6)
            RETURNING id
            """, connection);
        insertCmd.Parameters.AddWithValue(id);
        insertCmd.Parameters.AddWithValue(subjectId);
        insertCmd.Parameters.AddWithValue(roleId);
        insertCmd.Parameters.AddWithValue(resourceId);
        insertCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)validFrom ?? DBNull.Value });
        insertCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)validUntil ?? DBNull.Value });
        return (string)(await insertCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    public static async Task<int> RevokeGrantsAsync(
        NpgsqlConnection connection,
        IReadOnlyList<string>? subjectIds = null,
        IReadOnlyList<string>? roleIds = null,
        IReadOnlyList<string>? resourceIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (subjectIds is { Count: 0 } || roleIds is { Count: 0 } || resourceIds is { Count: 0 })
            return 0;

        var conditions = new List<string>();
        await using var cmd = new NpgsqlCommand { Connection = connection };
        if (subjectIds is not null)
        {
            conditions.Add($"subject_id = ANY(${cmd.Parameters.Count + 1})");
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = subjectIds.ToArray() });
        }
        if (roleIds is not null)
        {
            conditions.Add($"role_id = ANY(${cmd.Parameters.Count + 1})");
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = roleIds.ToArray() });
        }
        if (resourceIds is not null)
        {
            conditions.Add($"resource_id = ANY(${cmd.Parameters.Count + 1})");
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = resourceIds.ToArray() });
        }
        if (conditions.Count == 0)
            throw new ArgumentException("At least one filter (subjectIds, roleIds, or resourceIds) must be provided.");

        cmd.CommandText = "DELETE FROM ambit.grants WHERE " + string.Join(" AND ", conditions);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<AmbitGrantRecord>> QueryGrantsAsync(
        NpgsqlConnection connection,
        IReadOnlyList<string>? subjectIds = null,
        IReadOnlyList<string>? roleIds = null,
        IReadOnlyList<string>? resourceIds = null,
        DateTimeOffset? activeAt = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (subjectIds is { Count: 0 } || roleIds is { Count: 0 } || resourceIds is { Count: 0 })
            return [];

        var conditions = new List<string>();
        await using var cmd = new NpgsqlCommand { Connection = connection };
        if (subjectIds is not null)
        {
            conditions.Add($"subject_id = ANY(${cmd.Parameters.Count + 1})");
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = subjectIds.ToArray() });
        }
        if (roleIds is not null)
        {
            conditions.Add($"role_id = ANY(${cmd.Parameters.Count + 1})");
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = roleIds.ToArray() });
        }
        if (resourceIds is not null)
        {
            conditions.Add($"resource_id = ANY(${cmd.Parameters.Count + 1})");
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = resourceIds.ToArray() });
        }
        if (activeAt is { } at)
        {
            var pIdx = cmd.Parameters.Count + 1;
            conditions.Add($"(valid_from IS NULL OR valid_from <= ${pIdx}) AND (valid_until IS NULL OR valid_until > ${pIdx})");
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = at });
        }

        var where = conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions);
        cmd.CommandText = $"SELECT id, subject_id, role_id, resource_id, valid_from, valid_until FROM ambit.grants{where} ORDER BY id";

        var list = new List<AmbitGrantRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new AmbitGrantRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5)));
        }
        return list;
    }

    public static async Task<IReadOnlyList<AmbitGroupMemberRecord>> GetGroupMembersAsync(
        NpgsqlConnection connection,
        IReadOnlyList<string>? groupIds = null,
        IReadOnlyList<string>? memberIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (groupIds is { Count: 0 } || memberIds is { Count: 0 })
            return [];

        var conditions = new List<string>();
        await using var cmd = new NpgsqlCommand { Connection = connection };
        if (groupIds is not null)
        {
            conditions.Add($"group_id = ANY(${cmd.Parameters.Count + 1})");
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = groupIds.ToArray() });
        }
        if (memberIds is not null)
        {
            conditions.Add($"member_id = ANY(${cmd.Parameters.Count + 1})");
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = memberIds.ToArray() });
        }
        var where = conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions);
        cmd.CommandText = $"SELECT group_id, member_id FROM ambit.group_members{where} ORDER BY group_id, member_id";

        var list = new List<AmbitGroupMemberRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new AmbitGroupMemberRecord(reader.GetString(0), reader.GetString(1)));
        }
        return list;
    }

    public static async Task<string> EnsureResourceAsync(
        NpgsqlConnection connection,
        string id,
        string? parentId,
        string resourceType,
        string name = "",
        bool isActive = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceType);

        await using (var checkCmd = new NpgsqlCommand(
            "SELECT parent_id, name, is_active FROM ambit.resources WHERE id = $1", connection))
        {
            checkCmd.Parameters.AddWithValue(id);
            await using var reader = await checkCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var currentParent = reader.IsDBNull(0) ? null : reader.GetString(0);
                var currentName = reader.GetString(1);
                var currentActive = reader.GetBoolean(2);
                await reader.CloseAsync().ConfigureAwait(false);

                if (!string.Equals(currentParent, parentId, StringComparison.Ordinal))
                    await MoveResourceAsync(connection, id, parentId, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(currentName, name, StringComparison.Ordinal))
                    await UpdateResourceNameAsync(connection, id, name, cancellationToken).ConfigureAwait(false);
                if (currentActive != isActive)
                    await SetResourceActiveAsync(connection, id, isActive, cancellationToken).ConfigureAwait(false);
                return id;
            }
        }

        await CreateResourceAsync(connection, id, parentId, resourceType, name, cancellationToken).ConfigureAwait(false);
        if (!isActive)
            await SetResourceActiveAsync(connection, id, false, cancellationToken).ConfigureAwait(false);
        return id;
    }

    public static async Task<int> UpdateResourceNameAsync(
        NpgsqlConnection connection,
        string resourceId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

        await using var cmd = new NpgsqlCommand("UPDATE ambit.resources SET name = $1 WHERE id = $2", connection);
        cmd.Parameters.AddWithValue(name ?? string.Empty);
        cmd.Parameters.AddWithValue(resourceId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<int> DeleteResourceAsync(
        NpgsqlConnection connection,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

        await using var cmd = new NpgsqlCommand("DELETE FROM ambit.resources WHERE id = $1", connection);
        cmd.Parameters.AddWithValue(resourceId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<AmbitResourceRecord>> GetResourcesAsync(
        NpgsqlConnection connection,
        IReadOnlyList<string>? resourceIds = null,
        string? resourceType = null,
        string? parentId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (resourceIds is { Count: 0 })
            return [];

        var conditions = new List<string>();
        await using var cmd = new NpgsqlCommand { Connection = connection };
        if (resourceIds is not null)
        {
            conditions.Add($"id = ANY(${cmd.Parameters.Count + 1})");
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = resourceIds.ToArray() });
        }
        if (resourceType is not null)
        {
            conditions.Add($"resource_type = ${cmd.Parameters.Count + 1}");
            cmd.Parameters.AddWithValue(resourceType);
        }
        if (parentId is not null)
        {
            conditions.Add($"parent_id = ${cmd.Parameters.Count + 1}");
            cmd.Parameters.AddWithValue(parentId);
        }
        var where = conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions);
        cmd.CommandText = $"SELECT id, parent_id, resource_type, name, is_active FROM ambit.resources{where} ORDER BY id";

        var list = new List<AmbitResourceRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new AmbitResourceRecord(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetBoolean(4)));
        }
        return list;
    }

    public static async Task<IReadOnlyList<AmbitPrincipalRecord>> GetPrincipalsAsync(
        NpgsqlConnection connection,
        IReadOnlyList<string>? principalIds = null,
        string? principalType = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (principalIds is { Count: 0 })
            return [];

        var conditions = new List<string>();
        await using var cmd = new NpgsqlCommand { Connection = connection };
        if (principalIds is not null)
        {
            conditions.Add($"id = ANY(${cmd.Parameters.Count + 1})");
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = principalIds.ToArray() });
        }
        if (principalType is not null)
        {
            conditions.Add($"principal_type = ${cmd.Parameters.Count + 1}");
            cmd.Parameters.AddWithValue(principalType);
        }
        var where = conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions);
        cmd.CommandText = $"SELECT id, principal_type, display_name, is_active, expires_at FROM ambit.principals{where} ORDER BY display_name, id";

        var list = new List<AmbitPrincipalRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new AmbitPrincipalRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetBoolean(3),
                reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4)));
        }
        return list;
    }

    public static async Task<int> DeleteRoleAsync(
        NpgsqlConnection connection,
        string roleKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleKey);

        await using var cmd = new NpgsqlCommand("DELETE FROM ambit.roles WHERE id = $1", connection);
        cmd.Parameters.AddWithValue(roleKey);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<AmbitRoleRecord>> GetRolesAsync(
        NpgsqlConnection connection,
        IReadOnlyList<string>? roleIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (roleIds is { Count: 0 })
            return [];

        await using var cmd = new NpgsqlCommand { Connection = connection };
        if (roleIds is not null)
        {
            cmd.CommandText = """
                SELECT r.id, r.name, COALESCE(array_agg(rp.permission_id ORDER BY rp.permission_id) FILTER (WHERE rp.permission_id IS NOT NULL), '{}')
                FROM ambit.roles r
                LEFT JOIN ambit.role_permissions rp ON rp.role_id = r.id
                WHERE r.id = ANY($1)
                GROUP BY r.id, r.name
                ORDER BY r.id
                """;
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = roleIds.ToArray() });
        }
        else
        {
            cmd.CommandText = """
                SELECT r.id, r.name, COALESCE(array_agg(rp.permission_id ORDER BY rp.permission_id) FILTER (WHERE rp.permission_id IS NOT NULL), '{}')
                FROM ambit.roles r
                LEFT JOIN ambit.role_permissions rp ON rp.role_id = r.id
                GROUP BY r.id, r.name
                ORDER BY r.id
                """;
        }

        var list = new List<AmbitRoleRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new AmbitRoleRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetFieldValue<string[]>(2)));
        }
        return list;
    }

    public static async Task<bool> CanAsync(
        NpgsqlConnection connection,
        string principalId,
        string permissionKey,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (string.IsNullOrWhiteSpace(principalId) ||
            string.IsNullOrWhiteSpace(permissionKey) ||
            string.IsNullOrWhiteSpace(resourceId))
        {
            return false;
        }

        await using var cmd = new NpgsqlCommand("SELECT ambit.can($1, $2, $3)", connection);
        cmd.Parameters.AddWithValue(principalId);
        cmd.Parameters.AddWithValue(permissionKey);
        cmd.Parameters.AddWithValue(resourceId);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    public static async Task ProtectTableAsync(
        NpgsqlConnection connection,
        string tableName,
        string resourceType,
        string selectPermission,
        string? insertPermission = null,
        string? deletePermission = null,
        string? updateDefaultPermission = null,
        string resourceColumn = "resource_id",
        bool ownsResource = true,
        string? parentColumn = null,
        string? parentTable = null,
        string? creatorRoleKey = null,
        string? columnPoliciesJson = null,
        string? ownerColumn = null,
        string? createdByColumn = null,
        bool grantDelegates = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceType);
        if (string.IsNullOrWhiteSpace(ownerColumn))
            ArgumentException.ThrowIfNullOrWhiteSpace(selectPermission);

        await using var cmd = new NpgsqlCommand("""
            SELECT ambit.protect_table(
                p_table                     => $1::regclass,
                p_resource_type             => $2,
                p_select_permission         => $3,
                p_insert_permission         => $4,
                p_delete_permission         => $5,
                p_update_default_permission => $6,
                p_resource_column           => $7,
                p_owns_resource             => $8,
                p_parent_column             => $9,
                p_parent_table              => CASE WHEN $10 IS NULL THEN NULL ELSE $10::regclass END,
                p_column_policies           => $11,
                p_creator_role              => $12,
                p_owner_column              => $13,
                p_created_by_column         => $14,
                p_grant_delegates           => $15
            )
            """, connection);
        cmd.Parameters.AddWithValue(tableName);
        cmd.Parameters.AddWithValue(resourceType);
        cmd.Parameters.AddWithValue(selectPermission ?? string.Empty);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)insertPermission ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)deletePermission ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)updateDefaultPermission ?? DBNull.Value });
        cmd.Parameters.AddWithValue(resourceColumn);
        cmd.Parameters.AddWithValue(ownsResource);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)parentColumn ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)parentTable ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Jsonb,
            Value = string.IsNullOrWhiteSpace(columnPoliciesJson) ? DBNull.Value : columnPoliciesJson
        });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)creatorRoleKey ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)ownerColumn ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)createdByColumn ?? DBNull.Value });
        cmd.Parameters.AddWithValue(grantDelegates);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task SetImmutableColumnsAsync(
        NpgsqlConnection connection,
        string tableName,
        IReadOnlyList<string> columns,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(columns);

        await using var cmd = new NpgsqlCommand(
            "SELECT ambit.set_immutable_columns($1::regclass, $2)", connection);
        cmd.Parameters.AddWithValue(tableName);
        cmd.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
            Value = columns.Where(c => !string.IsNullOrWhiteSpace(c)).ToArray()
        });
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task SetActionOnlyColumnsAsync(
        NpgsqlConnection connection,
        string tableName,
        IReadOnlyList<string> columns,
        IReadOnlyList<string> actionKeys,
        string? updatePermission = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(actionKeys);

        await using var cmd = new NpgsqlCommand(
            "SELECT ambit.set_action_only_columns($1::regclass, $2, $3, $4)", connection);
        cmd.Parameters.AddWithValue(tableName);
        cmd.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
            Value = columns.Where(c => !string.IsNullOrWhiteSpace(c)).ToArray()
        });
        cmd.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
            Value = actionKeys.Where(a => !string.IsNullOrWhiteSpace(a)).ToArray()
        });
        cmd.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Text,
            Value = (object?)updatePermission ?? DBNull.Value
        });
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task GrantDelegateAccessAsync(
        NpgsqlConnection connection,
        string tableName,
        string? roleName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        if (roleName is not null)
            ValidateIdentifier(roleName, nameof(roleName));

        await using var cmd = new NpgsqlCommand(
            "SELECT ambit.grant_delegate_access($1::regclass, CASE WHEN $2 IS NULL THEN NULL ELSE $2::name END)", connection);
        cmd.Parameters.AddWithValue(tableName);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)roleName ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task SyncDelegateGrantsAsync(
        NpgsqlConnection connection,
        string? roleName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (roleName is not null)
            ValidateIdentifier(roleName, nameof(roleName));

        await using var cmd = new NpgsqlCommand(
            "SELECT ambit.sync_delegate_grants(CASE WHEN $1 IS NULL THEN NULL ELSE $1::name END)", connection);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)roleName ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task EnablePostgRestAsync(
        NpgsqlConnection connection,
        string schema = "public",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ValidateIdentifier(schema, nameof(schema));
        if (string.Equals(schema, "ambit", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(schema, "ambit_sys", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(schema, "pg_catalog", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(schema, "information_schema", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Cannot enable PostgREST wrappers in internal schema '{schema}'.", nameof(schema));
        }

        await using var cmd = new NpgsqlCommand("SELECT ambit.enable_postgrest($1::name)", connection);
        cmd.Parameters.AddWithValue(schema);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task SetColumnPolicyAsync(
        NpgsqlConnection connection,
        string tableName,
        string columnName,
        string mode = "permission",
        string? updatePermission = null,
        string? actionKey = null,
        IReadOnlyList<string>? actionKeys = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        if (mode is not ("permission" or "immutable" or "action_only"))
            throw new ArgumentException("mode must be 'permission', 'immutable', or 'action_only'.", nameof(mode));

        await using var cmd = new NpgsqlCommand("""
            SELECT ambit.set_column_policy(
                p_table             => $1::regclass,
                p_column_name       => $2,
                p_mode              => $3,
                p_update_permission => $4,
                p_action_key        => $5,
                p_action_keys       => $6
            )
            """, connection);
        cmd.Parameters.AddWithValue(tableName);
        cmd.Parameters.AddWithValue(columnName);
        cmd.Parameters.AddWithValue(mode);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)updatePermission ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)actionKey ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
            Value = actionKeys is null ? DBNull.Value : actionKeys.ToArray()
        });
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task CreateSortIndexAsync(
        NpgsqlConnection connection,
        string tableName,
        string indexName,
        string sortExpression,
        string tieExpression = "id",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sortExpression);
        ArgumentException.ThrowIfNullOrWhiteSpace(tieExpression);

        await using var cmd = new NpgsqlCommand(
            "SELECT ambit.create_sort_index($1::regclass, $2, $3, $4)", connection);
        cmd.Parameters.AddWithValue(tableName);
        cmd.Parameters.AddWithValue(indexName);
        cmd.Parameters.AddWithValue(sortExpression);
        cmd.Parameters.AddWithValue(tieExpression);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task RegisterActionAsync(
        NpgsqlConnection connection,
        string actionKey,
        string requiredPermission,
        string handlerSql,
        IReadOnlyList<string>? allowedGrantRoles = null,
        bool allowCatalogOps = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(handlerSql);

        await using var cmd = new NpgsqlCommand("""
            SELECT ambit.register_action(
                p_action_key          => $1,
                p_required_permission => $2,
                p_handler_sql         => $3,
                p_allowed_grant_roles => $4,
                p_allow_catalog_ops   => $5
            )
            """, connection);
        cmd.Parameters.AddWithValue(actionKey);
        cmd.Parameters.AddWithValue(requiredPermission ?? string.Empty);
        cmd.Parameters.AddWithValue(handlerSql);
        cmd.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
            Value = allowedGrantRoles is null ? DBNull.Value : allowedGrantRoles.ToArray()
        });
        cmd.Parameters.AddWithValue(allowCatalogOps);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<string>> GetSubtreeResourceIdsAsync(
        NpgsqlConnection connection,
        string rootResourceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootResourceId);

        await using var cmd = new NpgsqlCommand("""
            WITH RECURSIVE tree AS (
                SELECT id FROM ambit.resources WHERE id = $1
                UNION ALL
                SELECT r.id FROM ambit.resources r INNER JOIN tree t ON r.parent_id = t.id
            )
            SELECT id FROM tree ORDER BY id
            """, connection);
        cmd.Parameters.AddWithValue(rootResourceId);

        var list = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            list.Add(reader.GetString(0));
        return list;
    }

    public static async Task UpsertPrincipalAsync(
        NpgsqlConnection connection,
        string id,
        string principalType,
        string displayName,
        bool isActive,
        DateTimeOffset? expiresAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        await using var cmd = new NpgsqlCommand(
            "SELECT ambit.upsert_principal($1, $2, $3, $4, $5)", connection);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(principalType);
        cmd.Parameters.AddWithValue(displayName ?? string.Empty);
        cmd.Parameters.AddWithValue(isActive);
        cmd.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.TimestampTz,
            Value = (object?)expiresAt ?? DBNull.Value
        });
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<bool> AllowsAsync(
        NpgsqlConnection connection,
        string principalId,
        string permission,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (string.IsNullOrWhiteSpace(principalId) ||
            string.IsNullOrWhiteSpace(permission) ||
            string.IsNullOrWhiteSpace(resourceId))
        {
            return false;
        }

        await using var cmd = new NpgsqlCommand("SELECT ambit.allows($1, $2, $3)", connection);
        cmd.Parameters.AddWithValue(principalId);
        cmd.Parameters.AddWithValue(permission);
        cmd.Parameters.AddWithValue(resourceId);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    public static async Task<AmbitPermissionMatrix> AllowsBatchAsync(
        NpgsqlConnection connection,
        string principalId,
        IReadOnlyList<string> permissions,
        IReadOnlyList<string> resourceIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(resourceIds);

        if (string.IsNullOrWhiteSpace(principalId))
            return AmbitPermissionMatrix.Empty;

        var uniquePerms = permissions
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var uniqueResources = resourceIds
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (uniquePerms.Length == 0 || uniqueResources.Length == 0)
            return AmbitPermissionMatrix.Empty;

        await using var cmd = new NpgsqlCommand(
            "SELECT permission, resource_id, allowed FROM ambit.allows_batch($1, $2, $3)", connection);
        cmd.Parameters.AddWithValue(principalId);
        cmd.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
            Value = uniquePerms
        });
        cmd.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
            Value = uniqueResources
        });

        var map = new Dictionary<(string PermissionKey, string ResourceId), bool>(uniquePerms.Length * uniqueResources.Length);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            map[(reader.GetString(0), reader.GetString(1))] = reader.GetBoolean(2);
        }

        return new AmbitPermissionMatrix(map);
    }

    public static async Task<string> GrantRoleAsync(
        NpgsqlConnection connection,
        string subjectId,
        string roleKey,
        string resourceId,
        DateTimeOffset? validFrom = null,
        DateTimeOffset? validUntil = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

        await using var cmd = new NpgsqlCommand(
            "SELECT ambit.grant_role($1, $2, $3, $4, $5)", connection);
        cmd.Parameters.AddWithValue(subjectId);
        cmd.Parameters.AddWithValue(roleKey);
        cmd.Parameters.AddWithValue(resourceId);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)validFrom ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)validUntil ?? DBNull.Value });
        return (string)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    public static async Task<int> RevokeRoleAsync(
        NpgsqlConnection connection,
        string subjectId,
        string roleKey,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

        await using var cmd = new NpgsqlCommand(
            "SELECT ambit.revoke_role($1, $2, $3)", connection);
        cmd.Parameters.AddWithValue(subjectId);
        cmd.Parameters.AddWithValue(roleKey);
        cmd.Parameters.AddWithValue(resourceId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    public static async Task IndexTableAsync(
        NpgsqlConnection connection,
        string tableName,
        string resourceColumn = "resource_id",
        string? resourceType = null,
        bool ownsResource = false,
        string? parentColumn = null,
        string? parentTable = null,
        string? creatorRoleKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceColumn);

        await using var cmd = new NpgsqlCommand("""
            SELECT ambit.index_table(
                p_table           => $1::regclass,
                p_resource_column => $2,
                p_resource_type   => $3,
                p_owns_resource   => $4,
                p_parent_column   => $5,
                p_parent_table    => CASE WHEN $6 IS NULL THEN NULL ELSE $6::regclass END,
                p_creator_role    => $7
            )
            """, connection);
        cmd.Parameters.AddWithValue(tableName);
        cmd.Parameters.AddWithValue(resourceColumn);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)resourceType ?? DBNull.Value });
        cmd.Parameters.AddWithValue(ownsResource);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)parentColumn ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)parentTable ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)creatorRoleKey ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<AmbitPrincipalLogin> CreatePrincipalLoginAsync(
        NpgsqlConnection connection,
        string principalId,
        string? password = null,
        string? scopeResourceId = null,
        bool readOnly = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(principalId);

        await using var cmd = new NpgsqlCommand("""
            SELECT pg_role, password, principal_id, scope_resource_id
            FROM ambit.create_principal_login(
                p_principal_id      => $1,
                p_password          => $2,
                p_scope_resource_id => $3,
                p_read_only         => $4
            )
            """, connection);
        cmd.Parameters.AddWithValue(principalId);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)password ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)scopeResourceId ?? DBNull.Value });
        cmd.Parameters.AddWithValue(readOnly);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException($"ambit.create_principal_login returned no row for '{principalId}'.");

        return new AmbitPrincipalLogin(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3));
    }

    public static async Task<int> RevokePrincipalLoginAsync(
        NpgsqlConnection connection,
        string principalId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(principalId);

        await using var cmd = new NpgsqlCommand(
            "SELECT ambit.revoke_principal_login(p_principal_id => $1)", connection);
        cmd.Parameters.AddWithValue(principalId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }
}
