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
                SELECT p AS "PermissionKey", r AS "ResourceId", ambit.can(p, r) AS "Allowed"
                FROM unnest(@p_perms) AS p
                CROSS JOIN unnest(@p_resources) AS r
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
}
