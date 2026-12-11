using System.Collections;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace AmbitDb.EntityFrameworkCore;

/// <summary>
/// Result of <see cref="AmbitDbContextExtensions.CanBatchAsync"/> representing the evaluated
/// <c>(permissionKey, resourceId) -&gt; bool</c> matrix for the current principal.
/// </summary>
public sealed class AmbitPermissionMatrix : IReadOnlyDictionary<(string PermissionKey, string ResourceId), bool>
{
    public static AmbitPermissionMatrix Empty { get; } =
        new(new Dictionary<(string, string), bool>(0));

    private readonly Dictionary<(string PermissionKey, string ResourceId), bool> _values;

    internal AmbitPermissionMatrix(Dictionary<(string PermissionKey, string ResourceId), bool> values)
    {
        _values = values;
    }

    public bool Can(string permissionKey, string resourceId)
        => _values.TryGetValue((permissionKey, resourceId), out var allowed) && allowed;

    public bool this[string permissionKey, string resourceId] => Can(permissionKey, resourceId);

    public IReadOnlyDictionary<string, bool> ForResource(string resourceId)
    {
        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var ((perm, res), allowed) in _values)
        {
            if (string.Equals(res, resourceId, StringComparison.Ordinal))
                result[perm] = allowed;
        }
        return result;
    }

    public IReadOnlySet<string> AllowedResources(string permissionKey)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ((perm, res), allowed) in _values)
        {
            if (allowed && string.Equals(perm, permissionKey, StringComparison.Ordinal))
                set.Add(res);
        }
        return set;
    }

    public bool this[(string PermissionKey, string ResourceId) key] => _values[key];
    public IEnumerable<(string PermissionKey, string ResourceId)> Keys => _values.Keys;
    public IEnumerable<bool> Values => _values.Values;
    public int Count => _values.Count;
    public bool ContainsKey((string PermissionKey, string ResourceId) key) => _values.ContainsKey(key);
    public bool TryGetValue((string PermissionKey, string ResourceId) key, [MaybeNullWhen(false)] out bool value)
        => _values.TryGetValue(key, out value);
    public IEnumerator<KeyValuePair<(string PermissionKey, string ResourceId), bool>> GetEnumerator()
        => _values.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => _values.GetEnumerator();
}

public static class AmbitDbContextExtensions
{
    private static readonly JsonSerializerOptions DefaultJsonOptions = new(JsonSerializerDefaults.Web);

    internal sealed class CanBatchRow
    {
        public string PermissionKey { get; set; } = string.Empty;
        public string ResourceId { get; set; } = string.Empty;
        public bool Allowed { get; set; }
    }

    internal sealed class PrincipalLoginRow
    {
        public string PgRole { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string PrincipalId { get; set; } = string.Empty;
        public string? ScopeResourceId { get; set; }
    }

    internal sealed class MyGrantRow
    {
        public string Id { get; set; } = string.Empty;
        public string SubjectId { get; set; } = string.Empty;
        public string RoleId { get; set; } = string.Empty;
        public string ResourceId { get; set; } = string.Empty;
        public DateTimeOffset? ValidFrom { get; set; }
        public DateTimeOffset? ValidUntil { get; set; }
    }

    /// <summary>
    /// Executes a registered AmbitDB action (<c>SELECT ambit.run($1, $2::jsonb)</c>) within the ambient
    /// principal/transaction and deserializes the JSONB result to <typeparamref name="TResult"/>.
    /// </summary>
    public static Task<TResult?> RunActionAsync<TResult>(
        this DbContext dbContext,
        string actionKey,
        object? payload = null,
        CancellationToken cancellationToken = default)
        => dbContext.RunActionAsync<TResult>(actionKey, payload, jsonOptions: null, cancellationToken);

    /// <summary>
    /// Executes a registered AmbitDB action (<c>SELECT ambit.run($1, $2::jsonb)</c>) within the ambient
    /// principal/transaction and deserializes the JSONB result using <paramref name="jsonOptions"/>.
    /// </summary>
    public static async Task<TResult?> RunActionAsync<TResult>(
        this DbContext dbContext,
        string actionKey,
        object? payload,
        JsonSerializerOptions? jsonOptions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionKey);

        var options = jsonOptions ?? DefaultJsonOptions;
        var rawJson = await RunActionRawJsonAsync(dbContext, actionKey, payload, options, cancellationToken)
            .ConfigureAwait(false);

        if (typeof(TResult) == typeof(JsonDocument))
            return (TResult)(object)JsonDocument.Parse(rawJson);

        if (typeof(TResult) == typeof(JsonElement))
        {
            using var doc = JsonDocument.Parse(rawJson);
            return (TResult)(object)doc.RootElement.Clone();
        }

        return JsonSerializer.Deserialize<TResult>(rawJson, options);
    }

    /// <summary>
    /// Executes a registered AmbitDB action (<c>SELECT ambit.run($1, $2::jsonb)</c>) and returns the JSONB result
    /// as a cloned <see cref="JsonElement"/>.
    /// </summary>
    public static async Task<JsonElement> RunActionAsync(
        this DbContext dbContext,
        string actionKey,
        object? payload = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionKey);

        var rawJson = await RunActionRawJsonAsync(dbContext, actionKey, payload, DefaultJsonOptions, cancellationToken)
            .ConfigureAwait(false);
        using var doc = JsonDocument.Parse(rawJson);
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Marks the specified <c>action_only</c> properties on a tracked entity as synchronized with PostgreSQL
    /// (setting <c>OriginalValue = CurrentValue</c> and <c>IsModified = false</c>) so subsequent
    /// <see cref="DbContext.SaveChangesAsync(CancellationToken)"/> calls do not attempt to issue an illegal
    /// direct <c>UPDATE</c> on action-managed columns while preserving all other pending edits on the entity.
    /// </summary>
    public static void SyncActionUpdatedProperties<TEntity>(
        this DbContext dbContext,
        TEntity entity,
        IEnumerable<string> propertyNames)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(propertyNames);

        var entry = dbContext.Entry(entity);
        foreach (var name in propertyNames)
        {
            if (string.IsNullOrWhiteSpace(name))
                continue;
            var prop = entry.Property(name);
            prop.OriginalValue = prop.CurrentValue;
            prop.IsModified = false;
        }
    }

    /// <summary>
    /// Applies updated in-memory values and marks the specified properties on a tracked entity as
    /// synchronized with PostgreSQL (<c>OriginalValue = CurrentValue</c>, <c>IsModified = false</c>).
    /// </summary>
    public static void ApplyAndSyncActionProperties<TEntity>(
        this DbContext dbContext,
        TEntity entity,
        Action<TEntity> applyUpdatedValues,
        params Expression<Func<TEntity, object?>>[] properties)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(applyUpdatedValues);
        ArgumentNullException.ThrowIfNull(properties);

        applyUpdatedValues(entity);
        dbContext.SyncActionUpdatedProperties(entity, ExtractPropertyNames(properties));
    }

    /// <summary>
    /// Marks the specified properties on a tracked entity as synchronized with PostgreSQL
    /// (<c>OriginalValue = CurrentValue</c>, <c>IsModified = false</c>).
    /// </summary>
    public static void SyncActionUpdatedProperties<TEntity>(
        this DbContext dbContext,
        TEntity entity,
        params Expression<Func<TEntity, object?>>[] properties)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(properties);

        dbContext.SyncActionUpdatedProperties(entity, ExtractPropertyNames(properties));
    }

    /// <summary>
    /// Reloads ONLY the specified <c>action_only</c> columns from PostgreSQL into the tracked entity and
    /// clears their <c>IsModified</c> flags, leaving all other pending dirty properties on the entity intact.
    /// If <paramref name="propertyNames"/> is empty, reloads the full entity via <c>entry.ReloadAsync</c>.
    /// </summary>
    public static async Task ReloadActionColumnsAsync<TEntity>(
        this DbContext dbContext,
        TEntity entity,
        IEnumerable<string> propertyNames,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(propertyNames);

        var names = propertyNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var entry = dbContext.Entry(entity);
        if (names.Length == 0)
        {
            await entry.ReloadAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var dbValues = await entry.GetDatabaseValuesAsync(cancellationToken).ConfigureAwait(false);
        if (dbValues is null)
            return;

        foreach (var name in names)
        {
            var prop = entry.Property(name);
            var dbVal = dbValues[prop.Metadata.Name];
            prop.CurrentValue = dbVal;
            prop.OriginalValue = dbVal;
            prop.IsModified = false;
        }
    }

    /// <summary>
    /// Reloads ONLY the specified <c>action_only</c> columns from PostgreSQL into the tracked entity and
    /// clears their <c>IsModified</c> flags, preserving all other pending dirty properties on the entity.
    /// </summary>
    public static Task ReloadActionColumnsAsync<TEntity>(
        this DbContext dbContext,
        TEntity entity,
        CancellationToken cancellationToken,
        params Expression<Func<TEntity, object?>>[] properties)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(properties);
        return dbContext.ReloadActionColumnsAsync(entity, ExtractPropertyNames(properties), cancellationToken);
    }

    /// <summary>
    /// Reloads ONLY the specified <c>action_only</c> columns from PostgreSQL into the tracked entity and
    /// clears their <c>IsModified</c> flags, preserving all other pending dirty properties on the entity.
    /// </summary>
    public static Task ReloadActionColumnsAsync<TEntity>(
        this DbContext dbContext,
        TEntity entity,
        params Expression<Func<TEntity, object?>>[] properties)
        where TEntity : class
        => dbContext.ReloadActionColumnsAsync(entity, CancellationToken.None, properties);

    /// <summary>
    /// Executes <c>ambit.run(actionKey, payload)</c> and reloads the specified <c>action_only</c> columns on the
    /// tracked <paramref name="entity"/> so EF Core's change tracker stays in sync without discarding other edits.
    /// </summary>
    public static async Task<TResult?> RunActionAndSyncAsync<TResult, TEntity>(
        this DbContext dbContext,
        string actionKey,
        object? payload,
        TEntity entity,
        IEnumerable<string> actionColumnNames,
        JsonSerializerOptions? jsonOptions = null,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(actionColumnNames);

        var result = await dbContext.RunActionAsync<TResult>(actionKey, payload, jsonOptions, cancellationToken)
            .ConfigureAwait(false);
        await dbContext.ReloadActionColumnsAsync(entity, actionColumnNames, cancellationToken)
            .ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Executes <c>ambit.run(actionKey, payload)</c> and reloads the specified <c>action_only</c> columns on the
    /// tracked <paramref name="entity"/> so EF Core's change tracker stays in sync without discarding other edits.
    /// </summary>
    public static Task<TResult?> RunActionAndSyncAsync<TResult, TEntity>(
        this DbContext dbContext,
        string actionKey,
        object? payload,
        TEntity entity,
        CancellationToken cancellationToken,
        params Expression<Func<TEntity, object?>>[] actionColumns)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(actionColumns);
        return dbContext.RunActionAndSyncAsync<TResult, TEntity>(
            actionKey, payload, entity, ExtractPropertyNames(actionColumns), jsonOptions: null, cancellationToken);
    }

    /// <summary>
    /// Executes <c>ambit.run(actionKey, payload)</c> and reloads the specified <c>action_only</c> columns on the
    /// tracked <paramref name="entity"/> so EF Core's change tracker stays in sync without discarding other edits.
    /// </summary>
    public static Task<TResult?> RunActionAndSyncAsync<TResult, TEntity>(
        this DbContext dbContext,
        string actionKey,
        object? payload,
        TEntity entity,
        params Expression<Func<TEntity, object?>>[] actionColumns)
        where TEntity : class
        => dbContext.RunActionAndSyncAsync<TResult, TEntity>(
            actionKey, payload, entity, CancellationToken.None, actionColumns);

    /// <summary>
    /// Executes <c>ambit.run(actionKey, payload)</c> returning a <see cref="JsonElement"/> and reloads the
    /// specified <c>action_only</c> columns on the tracked <paramref name="entity"/>.
    /// </summary>
    public static async Task<JsonElement> RunActionAndSyncAsync<TEntity>(
        this DbContext dbContext,
        string actionKey,
        object? payload,
        TEntity entity,
        CancellationToken cancellationToken,
        params Expression<Func<TEntity, object?>>[] actionColumns)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(actionColumns);

        var result = await dbContext.RunActionAsync(actionKey, payload, cancellationToken)
            .ConfigureAwait(false);
        await dbContext.ReloadActionColumnsAsync(entity, ExtractPropertyNames(actionColumns), cancellationToken)
            .ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Executes <c>ambit.run(actionKey, payload)</c> returning a <see cref="JsonElement"/> and reloads the
    /// specified <c>action_only</c> columns on the tracked <paramref name="entity"/>.
    /// </summary>
    public static Task<JsonElement> RunActionAndSyncAsync<TEntity>(
        this DbContext dbContext,
        string actionKey,
        object? payload,
        TEntity entity,
        params Expression<Func<TEntity, object?>>[] actionColumns)
        where TEntity : class
        => dbContext.RunActionAndSyncAsync(actionKey, payload, entity, CancellationToken.None, actionColumns);

    private static string[] ExtractPropertyNames<TEntity>(Expression<Func<TEntity, object?>>[] expressions)
    {
        var names = new string[expressions.Length];
        for (var i = 0; i < expressions.Length; i++)
        {
            var body = expressions[i].Body;
            if (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary)
                body = unary.Operand;

            if (body is not MemberExpression member)
                throw new ArgumentException($"Expression '{expressions[i]}' must refer to a property on '{typeof(TEntity).Name}'.", nameof(expressions));

            names[i] = member.Member.Name;
        }
        return names;
    }

    private static async Task<string> RunActionRawJsonAsync(
        DbContext dbContext,
        string actionKey,
        object? payload,
        JsonSerializerOptions jsonOptions,
        CancellationToken cancellationToken)
    {
        var payloadJson = payload switch
        {
            null => "{}",
            string s => string.IsNullOrWhiteSpace(s) ? "{}" : s,
            JsonDocument doc => doc.RootElement.GetRawText(),
            JsonElement elem => elem.GetRawText(),
            _ => JsonSerializer.Serialize(payload, payload.GetType(), jsonOptions)
        };

        var pAction = new NpgsqlParameter("p_action", NpgsqlDbType.Text) { Value = actionKey };
        var pPayload = new NpgsqlParameter("p_payload", NpgsqlDbType.Jsonb) { Value = payloadJson };

        var rows = await dbContext.Database
            .SqlQueryRaw<string>(
                "SELECT ambit.run(@p_action, @p_payload)::text AS \"Value\"",
                pAction,
                pPayload)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Count > 0 && rows[0] is not null ? rows[0] : "{}";
    }

    /// <summary>
    /// Evaluates <c>ambit.can(permissionKey, resourceId)</c> for the current principal.
    /// </summary>
    public static async Task<bool> CanAsync(
        this DbContext dbContext,
        string permissionKey,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(permissionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

        var pPerm = new NpgsqlParameter("p_perm", NpgsqlDbType.Text) { Value = permissionKey };
        var pRes = new NpgsqlParameter("p_res", NpgsqlDbType.Text) { Value = resourceId };

        var rows = await dbContext.Database
            .SqlQueryRaw<bool>("SELECT ambit.can(@p_perm, @p_res) AS \"Value\"", pPerm, pRes)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Count > 0 && rows[0];
    }

    /// <summary>
    /// Evaluates the full Cartesian matrix of <paramref name="permissionKeys"/> x <paramref name="resourceIds"/>
    /// for the current principal in a single SQL round-trip.
    /// </summary>
    public static async Task<AmbitPermissionMatrix> CanBatchAsync(
        this DbContext dbContext,
        IReadOnlyList<string> permissionKeys,
        IReadOnlyList<string> resourceIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(permissionKeys);
        ArgumentNullException.ThrowIfNull(resourceIds);

        var uniquePerms = permissionKeys
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var uniqueResources = resourceIds
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (uniquePerms.Length == 0 || uniqueResources.Length == 0)
            return AmbitPermissionMatrix.Empty;

        var pPerms = new NpgsqlParameter("p_perms", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = uniquePerms
        };
        var pResources = new NpgsqlParameter("p_resources", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = uniqueResources
        };

        var rows = await dbContext.Database
            .SqlQueryRaw<CanBatchRow>(
                """
                SELECT permission AS "PermissionKey", resource_id AS "ResourceId", allowed AS "Allowed"
                FROM ambit.can_batch(@p_perms, @p_resources)
                """,
                pPerms,
                pResources)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var map = new Dictionary<(string PermissionKey, string ResourceId), bool>(rows.Count);
        foreach (var row in rows)
            map[(row.PermissionKey, row.ResourceId)] = row.Allowed;

        return new AmbitPermissionMatrix(map);
    }

    /// <summary>
    /// Evaluates <c>ambit.accessible(resourceId, permissionKey)</c> for the current principal.
    /// </summary>
    public static async Task<bool> AccessibleAsync(
        this DbContext dbContext,
        string permissionKey,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(permissionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

        // Note: SQL signature is ambit.accessible(p_resource_id, p_permission_id).
        var pRes = new NpgsqlParameter("p_res", NpgsqlDbType.Text) { Value = resourceId };
        var pPerm = new NpgsqlParameter("p_perm", NpgsqlDbType.Text) { Value = permissionKey };

        var rows = await dbContext.Database
            .SqlQueryRaw<bool>("SELECT ambit.accessible(@p_res, @p_perm) AS \"Value\"", pRes, pPerm)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Count > 0 && rows[0];
    }

    /// <summary>
    /// Returns the active principal resolved by PostgreSQL (<c>SELECT ambit.current_principal()</c>).
    /// </summary>
    public static async Task<string> CurrentPrincipalAsync(
        this DbContext dbContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);

        var rows = await dbContext.Database
            .SqlQueryRaw<string>("SELECT ambit.current_principal() AS \"Value\"")
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Count > 0 ? rows[0] : string.Empty;
    }

    /// <summary>
    /// Begins a single transaction on <paramref name="dbContext"/> so multiple queries and writes share one
    /// <c>BEGIN</c>, one <c>ambit.set_principal()</c> call, and one <c>COMMIT</c>.
    /// </summary>
    public static Task<IDbContextTransaction> BeginAmbitTransactionAsync(
        this DbContext dbContext,
        CancellationToken cancellationToken = default)
        => dbContext.BeginAmbitTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

    /// <summary>
    /// Begins a single transaction on <paramref name="dbContext"/> with the specified <see cref="IsolationLevel"/>.
    /// </summary>
    public static Task<IDbContextTransaction> BeginAmbitTransactionAsync(
        this DbContext dbContext,
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        return dbContext.Database.BeginTransactionAsync(isolationLevel, cancellationToken);
    }

    /// <summary>
    /// Executes <paramref name="operation"/> inside a single AmbitDB transaction using the configured EF Core
    /// execution strategy (safe with <c>EnableRetryOnFailure()</c>).
    /// </summary>
    public static async Task ExecuteInAmbitTransactionAsync(
        this DbContext dbContext,
        Func<CancellationToken, Task> operation,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(operation);

        var strategy = dbContext.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async ct =>
        {
            await using var tx = await dbContext.Database
                .BeginTransactionAsync(isolationLevel, ct)
                .ConfigureAwait(false);
            await operation(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes <paramref name="operation"/> inside a single AmbitDB transaction using the configured EF Core
    /// execution strategy (safe with <c>EnableRetryOnFailure()</c>) and returns its result.
    /// </summary>
    public static async Task<TResult> ExecuteInAmbitTransactionAsync<TResult>(
        this DbContext dbContext,
        Func<CancellationToken, Task<TResult>> operation,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(operation);

        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async ct =>
        {
            await using var tx = await dbContext.Database
                .BeginTransactionAsync(isolationLevel, ct)
                .ConfigureAwait(false);
            var result = await operation(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    // =========================================================================
    // Track 1 Stateless Point Checks, Batch Checks & Schema/Role Bootstrap
    // =========================================================================

    /// <summary>
    /// Statelessly evaluates <c>ambit.allows(principalId, permission, resourceId)</c> in a single SQL round-trip
    /// (resolving <paramref name="principalId"/>, active group memberships, expiration, and resource hierarchy in C).
    /// </summary>
    public static async Task<bool> AllowsAsync(
        this DbContext dbContext,
        string principalId,
        string permission,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        if (string.IsNullOrWhiteSpace(principalId)
            || string.IsNullOrWhiteSpace(permission)
            || string.IsNullOrWhiteSpace(resourceId))
        {
            return false;
        }

        var pPrincipal = new NpgsqlParameter("p_principal", NpgsqlDbType.Text) { Value = principalId };
        var pPerm = new NpgsqlParameter("p_perm", NpgsqlDbType.Text) { Value = permission };
        var pRes = new NpgsqlParameter("p_res", NpgsqlDbType.Text) { Value = resourceId };

        var rows = await dbContext.Database
            .SqlQueryRaw<bool>(
                "SELECT ambit.allows(@p_principal, @p_perm, @p_res) AS \"Value\"",
                pPrincipal,
                pPerm,
                pRes)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Count > 0 && rows[0];
    }

    /// <summary>
    /// Statelessly evaluates the Cartesian matrix of <paramref name="permissions"/> x <paramref name="resourceIds"/>
    /// for <paramref name="principalId"/> in a single SQL round-trip via <c>ambit.allows_batch</c>.
    /// </summary>
    public static async Task<AmbitPermissionMatrix> AllowsBatchAsync(
        this DbContext dbContext,
        string principalId,
        IReadOnlyList<string> permissions,
        IReadOnlyList<string> resourceIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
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

        var pPrincipal = new NpgsqlParameter("p_principal", NpgsqlDbType.Text) { Value = principalId };
        var pPerms = new NpgsqlParameter("p_perms", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = uniquePerms };
        var pResources = new NpgsqlParameter("p_resources", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = uniqueResources };

        var rows = await dbContext.Database
            .SqlQueryRaw<CanBatchRow>(
                """
                SELECT permission AS "PermissionKey", resource_id AS "ResourceId", allowed AS "Allowed"
                FROM ambit.allows_batch(@p_principal, @p_perms, @p_resources)
                """,
                pPrincipal,
                pPerms,
                pResources)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var map = new Dictionary<(string PermissionKey, string ResourceId), bool>(rows.Count);
        foreach (var row in rows)
            map[(row.PermissionKey, row.ResourceId)] = row.Allowed;

        return new AmbitPermissionMatrix(map);
    }

    /// <summary>
    /// Idempotently registers or updates a resource type in <c>ambit.resource_types</c> via
    /// <c>ambit.define_resource_type</c>.
    /// </summary>
    public static Task DefineResourceTypeAsync(
        this DbContext dbContext,
        string typeKey,
        IReadOnlyList<string>? allowedParents = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(typeKey);

        var pId = new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = typeKey };
        var pParents = new NpgsqlParameter("p_parents", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = allowedParents is null ? Array.Empty<string>() : allowedParents.ToArray()
        };

        return dbContext.Database.ExecuteSqlRawAsync(
            "SELECT ambit.define_resource_type(@p_id, @p_parents);",
            [pId, pParents],
            cancellationToken);
    }

    /// <summary>
    /// Idempotently defines or updates a role and its permissions in <c>ambit.roles</c> / <c>ambit.role_permissions</c>
    /// via <c>ambit.define_role</c>.
    /// </summary>
    public static Task DefineRoleAsync(
        this DbContext dbContext,
        string roleKey,
        IReadOnlyList<string> permissionKeys,
        string? displayName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleKey);
        ArgumentNullException.ThrowIfNull(permissionKeys);

        var perms = permissionKeys
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var pRole = new NpgsqlParameter("p_role", NpgsqlDbType.Text) { Value = roleKey };
        var pPerms = new NpgsqlParameter("p_perms", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = perms };
        var pName = new NpgsqlParameter("p_name", NpgsqlDbType.Text)
        {
            Value = (object?)displayName ?? DBNull.Value
        };

        return dbContext.Database.ExecuteSqlRawAsync(
            "SELECT ambit.define_role(@p_role, @p_perms, @p_name);",
            [pRole, pPerms, pName],
            cancellationToken);
    }

    /// <summary>
    /// Registers <paramref name="tableName"/> as a Track 1 AmbitDB resource table via <c>ambit.index_table</c>
    /// (auto-mirroring normal sort indexes into single-copy Subtree-Aware Sort+Bloom indexes without enabling RLS).
    /// </summary>
    public static Task IndexTableAsync(
        this DbContext dbContext,
        string tableName,
        string resourceColumn = "resource_id",
        string? resourceType = null,
        bool ownsResource = false,
        string? parentColumn = null,
        string? parentTable = null,
        string? creatorRoleKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceColumn);

        var parameters = new object[]
        {
            new NpgsqlParameter("p_table", NpgsqlDbType.Text) { Value = tableName },
            new NpgsqlParameter("p_res_col", NpgsqlDbType.Text) { Value = resourceColumn },
            new NpgsqlParameter("p_res_type", NpgsqlDbType.Text) { Value = (object?)resourceType ?? DBNull.Value },
            new NpgsqlParameter("p_owns", NpgsqlDbType.Boolean) { Value = ownsResource },
            new NpgsqlParameter("p_parent_col", NpgsqlDbType.Text) { Value = (object?)parentColumn ?? DBNull.Value },
            new NpgsqlParameter("p_parent_tbl", NpgsqlDbType.Text) { Value = (object?)parentTable ?? DBNull.Value },
            new NpgsqlParameter("p_creator_role", NpgsqlDbType.Text) { Value = (object?)creatorRoleKey ?? DBNull.Value }
        };

        return dbContext.Database.ExecuteSqlRawAsync(
            """
            SELECT ambit.index_table(
                p_table           => @p_table::regclass,
                p_resource_column => @p_res_col,
                p_resource_type   => @p_res_type,
                p_owns_resource   => @p_owns,
                p_parent_column   => @p_parent_col,
                p_parent_table    => CASE WHEN @p_parent_tbl IS NULL THEN NULL ELSE @p_parent_tbl::regclass END,
                p_creator_role    => @p_creator_role);
            """,
            parameters,
            cancellationToken);
    }

    // =========================================================================
    // Track 2 Per-Principal Logins & Self-Introspection Helpers
    // =========================================================================

    /// <summary>
    /// Mints or rotates a dedicated PostgreSQL login role bound 1-to-1 to <paramref name="principalId"/>
    /// (optionally capped to <paramref name="scopeResourceId"/> and/or <paramref name="readOnly"/>) via
    /// <c>ambit.create_principal_login</c>.
    /// </summary>
    public static async Task<AmbitPrincipalLogin> CreatePrincipalLoginAsync(
        this DbContext dbContext,
        string principalId,
        string? password = null,
        string? scopeResourceId = null,
        bool readOnly = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(principalId);

        var pPrincipal = new NpgsqlParameter("p_principal", NpgsqlDbType.Text) { Value = principalId };
        var pPassword = new NpgsqlParameter("p_password", NpgsqlDbType.Text)
        {
            Value = (object?)password ?? DBNull.Value
        };
        var pScope = new NpgsqlParameter("p_scope", NpgsqlDbType.Text)
        {
            Value = (object?)scopeResourceId ?? DBNull.Value
        };
        var pReadOnly = new NpgsqlParameter("p_readonly", NpgsqlDbType.Boolean) { Value = readOnly };

        var rows = await dbContext.Database
            .SqlQueryRaw<PrincipalLoginRow>(
                """
                SELECT pg_role AS "PgRole",
                       password AS "Password",
                       principal_id AS "PrincipalId",
                       scope_resource_id AS "ScopeResourceId"
                FROM ambit.create_principal_login(
                    p_principal_id      => @p_principal,
                    p_password          => @p_password,
                    p_scope_resource_id => @p_scope,
                    p_read_only         => @p_readonly)
                """,
                pPrincipal,
                pPassword,
                pScope,
                pReadOnly)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (rows.Count == 0)
            throw new InvalidOperationException($"ambit.create_principal_login returned no row for '{principalId}'.");

        var row = rows[0];
        return new AmbitPrincipalLogin(row.PgRole, row.Password, row.PrincipalId, row.ScopeResourceId);
    }

    /// <summary>
    /// Revokes and drops the dedicated PostgreSQL login role bound to <paramref name="principalId"/> via
    /// <c>ambit.revoke_principal_login</c>.
    /// </summary>
    public static async Task<int> RevokePrincipalLoginAsync(
        this DbContext dbContext,
        string principalId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(principalId);

        var pPrincipal = new NpgsqlParameter("p_principal", NpgsqlDbType.Text) { Value = principalId };
        var rows = await dbContext.Database
            .SqlQueryRaw<int>(
                "SELECT ambit.revoke_principal_login(p_principal_id => @p_principal) AS \"Value\"",
                pPrincipal)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Count > 0 ? rows[0] : 0;
    }

    /// <summary>
    /// Returns the grants visible to the active connection/transaction principal via <c>ambit.my_grants()</c>.
    /// </summary>
    public static async Task<IReadOnlyList<AmbitGrantRecord>> MyGrantsAsync(
        this DbContext dbContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);

        var rows = await dbContext.Database
            .SqlQueryRaw<MyGrantRow>(
                """
                SELECT id AS "Id",
                       subject_id AS "SubjectId",
                       role_id AS "RoleId",
                       resource_id AS "ResourceId",
                       valid_from AS "ValidFrom",
                       valid_until AS "ValidUntil"
                FROM ambit.my_grants()
                """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows
            .Select(r => new AmbitGrantRecord(r.Id, r.SubjectId, r.RoleId, r.ResourceId, r.ValidFrom, r.ValidUntil))
            .ToList();
    }

    /// <summary>
    /// Returns the active effective group memberships of the current connection/transaction principal via
    /// <c>ambit.my_groups()</c>.
    /// </summary>
    public static async Task<IReadOnlyList<string>> MyGroupsAsync(
        this DbContext dbContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);

        return await dbContext.Database
            .SqlQueryRaw<string>("SELECT group_id AS \"Value\" FROM ambit.my_groups()")
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
