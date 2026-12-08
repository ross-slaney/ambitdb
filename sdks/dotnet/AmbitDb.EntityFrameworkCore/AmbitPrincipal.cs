using Npgsql;

namespace AmbitDb.EntityFrameworkCore;

/// <summary>
/// Resolves the active AmbitDB principal identifier (e.g. <c>user:alice</c>) for the current execution context.
/// </summary>
public interface IAmbitPrincipalProvider
{
    string? GetPrincipalId();
}

/// <summary>
/// Ambient <see cref="AsyncLocal{T}"/> principal override for background jobs, workers, and tests.
/// Overrides any configured <see cref="IAmbitPrincipalProvider"/> or callback for the lifetime of the scope.
/// </summary>
public static class AmbitPrincipalScope
{
    private sealed class ScopeNode(string? principalId, ScopeNode? parent)
    {
        public string? PrincipalId { get; } = principalId;
        public ScopeNode? Parent { get; } = parent;
    }

    private sealed class ScopeHandle(ScopeNode node) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            if (ReferenceEquals(CurrentNode.Value, node))
            {
                CurrentNode.Value = node.Parent;
            }
            else
            {
                // Best-effort unwind in case scopes were disposed out of order.
                var cur = CurrentNode.Value;
                while (cur is not null && !ReferenceEquals(cur, node))
                    cur = cur.Parent;
                if (cur is not null)
                    CurrentNode.Value = cur.Parent;
            }
        }
    }

    private static readonly AsyncLocal<ScopeNode?> CurrentNode = new();

    /// <summary>
    /// Gets whether an explicit <see cref="AmbitPrincipalScope"/> is currently active in this async flow.
    /// </summary>
    public static bool HasCurrent => CurrentNode.Value is not null;

    /// <summary>
    /// Gets the current ambient principal override, or <see langword="null"/> if none is set (or explicitly cleared).
    /// </summary>
    public static string? Current => CurrentNode.Value?.PrincipalId;

    /// <summary>
    /// Attempts to read an active ambient principal override. Returns <see langword="true"/> even if the active
    /// scope explicitly set the principal to <see langword="null"/> (fail-closed override).
    /// </summary>
    public static bool TryGetCurrent(out string? principalId)
    {
        var node = CurrentNode.Value;
        if (node is null)
        {
            principalId = null;
            return false;
        }

        principalId = node.PrincipalId;
        return true;
    }

    /// <summary>
    /// Begins an ambient principal scope for the current async execution flow.
    /// Passing <see langword="null"/> or whitespace explicitly clears any outer principal (fail closed).
    /// </summary>
    public static IDisposable Begin(string? principalId)
    {
        var normalized = string.IsNullOrWhiteSpace(principalId) ? null : principalId.Trim();
        var node = new ScopeNode(normalized, CurrentNode.Value);
        CurrentNode.Value = node;
        return new ScopeHandle(node);
    }
}

/// <summary>
/// Configuration options for <see cref="AmbitDbOptionsExtensions"/>.
/// </summary>
public sealed class AmbitDbOptions
{
    /// <summary>
    /// When <see langword="true"/> (default), unambiguous pure-read SELECT queries executed without an existing
    /// transaction use <c>SET TRANSACTION READ ONLY</c>. Mutating functions such as <c>ambit.run()</c>,
    /// <c>ambit.action_*</c>, <c>nextval()</c>, <c>setval()</c>, and locking clauses are never marked read-only.
    /// Set to <see langword="false"/> if your application invokes custom mutating SQL functions via SELECT.
    /// </summary>
    public bool ReadOnlyOptimization { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/>, throws <see cref="InvalidOperationException"/> immediately if no principal
    /// can be resolved before executing a command. When <see langword="false"/> (default), delegate roles still
    /// fail closed in PostgreSQL (<c>42501</c>) while direct/admin roles may query without calling
    /// <c>ambit.set_principal()</c>.
    /// </summary>
    public bool RequirePrincipal { get; set; }

    /// <summary>
    /// When <see langword="true"/> (default), automatically sets <c>No Reset On Close=true</c> on Npgsql
    /// connection strings configured via <c>UseNpgsql(string)</c> so Npgsql does not emit <c>DISCARD ALL</c>
    /// (which hardened <c>pg_ambit</c> prohibits for non-admin delegate roles) when reusing pooled connections.
    /// </summary>
    public bool DisableConnectionResetOnClose { get; set; } = true;
}

/// <summary>
/// Helpers for creating delegate-safe Npgsql connection strings and data sources for AmbitDB.
/// </summary>
public static class AmbitDbConnectionString
{
    /// <summary>
    /// Returns a connection string with <c>No Reset On Close=true</c> so pooled Npgsql connections do not emit
    /// <c>DISCARD ALL</c> against hardened AmbitDB delegate roles.
    /// </summary>
    public static string NormalizeForDelegate(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (!builder.NoResetOnClose)
            builder.NoResetOnClose = true;

        return builder.ConnectionString;
    }

    /// <summary>
    /// Creates an <see cref="NpgsqlDataSource"/> configured for AmbitDB delegate pooling
    /// (<c>No Reset On Close=true</c>).
    /// </summary>
    public static NpgsqlDataSource CreateDelegateDataSource(
        string connectionString,
        Action<NpgsqlDataSourceBuilder>? configure = null)
    {
        var normalized = NormalizeForDelegate(connectionString);
        var builder = new NpgsqlDataSourceBuilder(normalized);
        configure?.Invoke(builder);
        return builder.Build();
    }
}
