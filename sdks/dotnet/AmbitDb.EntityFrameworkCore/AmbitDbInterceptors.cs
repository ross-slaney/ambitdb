using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AmbitDb.EntityFrameworkCore;

internal sealed class AmbitPrincipalBinder(Func<string?>? getPrincipalId, AmbitDbOptions options)
{
    private sealed record BoundPrincipal(string PrincipalId);

    private readonly ConditionalWeakTable<DbTransaction, BoundPrincipal> _boundTransactions = new();

    public AmbitDbOptions Options => options;

    public string? ResolvePrincipal()
    {
        if (AmbitPrincipalScope.TryGetCurrent(out var scopedPrincipal))
            return scopedPrincipal;

        if (getPrincipalId is null)
            return null;

        var principal = getPrincipalId();
        return string.IsNullOrWhiteSpace(principal) ? null : principal.Trim();
    }

    public void Unbind(DbTransaction transaction) => _boundTransactions.Remove(transaction);

    public void Bind(DbConnection connection, DbTransaction transaction, bool readOnly, bool force = false)
    {
        var principal = ResolvePrincipal();

        if (_boundTransactions.TryGetValue(transaction, out var existing))
        {
            ValidateSamePrincipal(existing.PrincipalId, principal);
            if (!force)
                return;
        }
        else if (principal is null)
        {
            if (options.RequirePrincipal)
                throw new InvalidOperationException("AmbitDB principal is required, but no principal was resolved.");
            return;
        }

        using var cmd = CreateBindCommand(connection, transaction, principal!, readOnly);
        cmd.ExecuteNonQuery();
        _boundTransactions.AddOrUpdate(transaction, new BoundPrincipal(principal!));
    }

    public async ValueTask BindAsync(
        DbConnection connection,
        DbTransaction transaction,
        bool readOnly,
        CancellationToken cancellationToken,
        bool force = false)
    {
        var principal = ResolvePrincipal();

        if (_boundTransactions.TryGetValue(transaction, out var existing))
        {
            ValidateSamePrincipal(existing.PrincipalId, principal);
            if (!force)
                return;
        }
        else if (principal is null)
        {
            if (options.RequirePrincipal)
                throw new InvalidOperationException("AmbitDB principal is required, but no principal was resolved.");
            return;
        }

        await using var cmd = CreateBindCommand(connection, transaction, principal!, readOnly);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        _boundTransactions.AddOrUpdate(transaction, new BoundPrincipal(principal!));
    }

    private static void ValidateSamePrincipal(string boundPrincipal, string? currentPrincipal)
    {
        if (currentPrincipal is null)
        {
            throw new InvalidOperationException(
                "AmbitDB principal became null mid-transaction. A transaction cannot continue after its principal is cleared.");
        }

        if (!string.Equals(boundPrincipal, currentPrincipal, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"AmbitDB principal changed mid-transaction from '{boundPrincipal}' to '{currentPrincipal}'. A single transaction cannot be shared across different principals.");
        }
    }

    private static DbCommand CreateBindCommand(
        DbConnection connection,
        DbTransaction transaction,
        string principal,
        bool readOnly)
    {
        var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = readOnly
            ? "SET TRANSACTION READ ONLY; SELECT ambit.set_principal(@p_ambit_principal)"
            : "SELECT ambit.set_principal(@p_ambit_principal)";

        var p = cmd.CreateParameter();
        p.ParameterName = "p_ambit_principal";
        p.DbType = DbType.String;
        p.Value = principal;
        cmd.Parameters.Add(p);
        return cmd;
    }
}

public sealed class AmbitDbTransactionInterceptor : DbTransactionInterceptor
{
    private readonly AmbitPrincipalBinder _binder;

    internal AmbitDbTransactionInterceptor(AmbitPrincipalBinder binder) => _binder = binder;

    public override DbTransaction TransactionStarted(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result)
    {
        _binder.Bind(connection, result, readOnly: false, force: true);
        return base.TransactionStarted(connection, eventData, result);
    }

    public override async ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default)
    {
        await _binder.BindAsync(connection, result, readOnly: false, cancellationToken, force: true).ConfigureAwait(false);
        return await base.TransactionStartedAsync(connection, eventData, result, cancellationToken).ConfigureAwait(false);
    }

    public override DbTransaction TransactionUsed(
        DbConnection connection,
        TransactionEventData eventData,
        DbTransaction result)
    {
        _binder.Bind(connection, result, readOnly: false);
        return base.TransactionUsed(connection, eventData, result);
    }

    public override async ValueTask<DbTransaction> TransactionUsedAsync(
        DbConnection connection,
        TransactionEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default)
    {
        await _binder.BindAsync(connection, result, readOnly: false, cancellationToken).ConfigureAwait(false);
        return await base.TransactionUsedAsync(connection, eventData, result, cancellationToken).ConfigureAwait(false);
    }

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        _binder.Unbind(transaction);
        base.TransactionCommitted(transaction, eventData);
    }

    public override Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        _binder.Unbind(transaction);
        return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData)
    {
        _binder.Unbind(transaction);
        base.TransactionRolledBack(transaction, eventData);
    }

    public override Task TransactionRolledBackAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        _binder.Unbind(transaction);
        return base.TransactionRolledBackAsync(transaction, eventData, cancellationToken);
    }

    public override void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData)
    {
        _binder.Unbind(transaction);
        base.TransactionFailed(transaction, eventData);
    }

    public override Task TransactionFailedAsync(
        DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        _binder.Unbind(transaction);
        return base.TransactionFailedAsync(transaction, eventData, cancellationToken);
    }
}

public sealed partial class AmbitDbCommandInterceptor : DbCommandInterceptor
{
    private readonly AmbitPrincipalBinder _binder;
    private readonly ConcurrentDictionary<Guid, DbTransaction> _ownedTransactions = new();

    internal AmbitDbCommandInterceptor(AmbitPrincipalBinder binder) => _binder = binder;

    [GeneratedRegex(
        @"\b(INSERT|UPDATE|DELETE|MERGE|COPY|LOCK|TRUNCATE|CREATE|ALTER|DROP|GRANT|REVOKE|CALL|DO|SET|RESET|DISCARD)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MutatingKeywordRegex();

    [GeneratedRegex(
        @"\bFOR\s+(?:NO\s+KEY\s+UPDATE|UPDATE|KEY\s+SHARE|SHARE)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LockingClauseRegex();

    [GeneratedRegex(
        @"(?:\""?ambit\""?\s*\.\s*\""?(?:run|action_[a-z0-9_]*|create_resource|ensure_resource|set_resource_active|move_resource|delete_resource|rebuild_euler_tree|index_table|protect_table|set_column_policy|set_immutable_columns|set_action_only_columns|register_action|create_sort_index|set_principal|enable_postgrest|grant_delegate_access|sync_delegate_grants|register_db_role|create_principal_login|revoke_principal_login|define_resource_type|define_role|delete_role|upsert_principal|add_group_member|remove_group_member|grant_role|revoke_role|revoke_grants)\""?|\b(?:nextval|setval|currval|lastval|set_config|pg_advisory_lock|pg_advisory_lock_shared|pg_advisory_xact_lock|pg_advisory_xact_lock_shared|pg_try_advisory_lock|pg_try_advisory_lock_shared|pg_try_advisory_xact_lock|pg_try_advisory_xact_lock_shared|pg_advisory_unlock|pg_advisory_unlock_shared|pg_advisory_unlock_all|pg_notify|lo_create|lo_creat|lo_unlink|lo_import|lo_export|lo_put)\b)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MutatingFunctionRegex();

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        EnsureTransactionAndPrincipal(command, eventData.CommandId, allowReadOnly: _binder.Options.ReadOnlyOptimization);
        return base.ReaderExecuting(command, eventData, result);
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        await EnsureTransactionAndPrincipalAsync(
                command, eventData.CommandId, allowReadOnly: _binder.Options.ReadOnlyOptimization, cancellationToken)
            .ConfigureAwait(false);
        return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken).ConfigureAwait(false);
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        EnsureTransactionAndPrincipal(command, eventData.CommandId, allowReadOnly: _binder.Options.ReadOnlyOptimization);
        return base.ScalarExecuting(command, eventData, result);
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        await EnsureTransactionAndPrincipalAsync(
                command, eventData.CommandId, allowReadOnly: _binder.Options.ReadOnlyOptimization, cancellationToken)
            .ConfigureAwait(false);
        return await base.ScalarExecutingAsync(command, eventData, result, cancellationToken).ConfigureAwait(false);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        EnsureTransactionAndPrincipal(command, eventData.CommandId, allowReadOnly: false);
        return base.NonQueryExecuting(command, eventData, result);
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        await EnsureTransactionAndPrincipalAsync(command, eventData.CommandId, allowReadOnly: false, cancellationToken)
            .ConfigureAwait(false);
        return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken).ConfigureAwait(false);
    }

    public override InterceptionResult DataReaderClosing(
        DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
    {
        if (_ownedTransactions.TryRemove(eventData.CommandId, out var tx))
        {
            var commit = command.Connection?.State == ConnectionState.Open;
            try
            {
                if (!eventData.DataReader.IsClosed)
                    eventData.DataReader.Close();
            }
            catch
            {
                commit = false;
                throw;
            }
            finally
            {
                CompleteOwned(tx, commit);
            }
        }
        return base.DataReaderClosing(command, eventData, result);
    }

    public override async ValueTask<InterceptionResult> DataReaderClosingAsync(
        DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
    {
        if (_ownedTransactions.TryRemove(eventData.CommandId, out var tx))
        {
            var commit = command.Connection?.State == ConnectionState.Open;
            try
            {
                if (!eventData.DataReader.IsClosed)
                    await eventData.DataReader.CloseAsync().ConfigureAwait(false);
            }
            catch
            {
                commit = false;
                throw;
            }
            finally
            {
                await CompleteOwnedAsync(tx, commit).ConfigureAwait(false);
            }
        }
        return await base.DataReaderClosingAsync(command, eventData, result).ConfigureAwait(false);
    }

    public override InterceptionResult DataReaderDisposing(
        DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
    {
        // If the owned transaction is still present here, DataReaderClosing did not complete cleanly -> roll back.
        if (_ownedTransactions.TryRemove(eventData.CommandId, out var tx))
        {
            try
            {
                if (!eventData.DataReader.IsClosed)
                    eventData.DataReader.Close();
            }
            catch
            {
                // Ignore reader close failure during faulted disposal; transaction will be rolled back.
            }
            finally
            {
                CompleteOwned(tx, commit: false);
            }
        }
        return base.DataReaderDisposing(command, eventData, result);
    }

    public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        if (_ownedTransactions.TryRemove(eventData.CommandId, out var tx))
            CompleteOwned(tx, commit: true);
        return base.ScalarExecuted(command, eventData, result);
    }

    public override async ValueTask<object?> ScalarExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, object? result,
        CancellationToken cancellationToken = default)
    {
        if (_ownedTransactions.TryRemove(eventData.CommandId, out var tx))
            await CompleteOwnedAsync(tx, commit: true, cancellationToken).ConfigureAwait(false);
        return await base.ScalarExecutedAsync(command, eventData, result, cancellationToken).ConfigureAwait(false);
    }

    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        if (_ownedTransactions.TryRemove(eventData.CommandId, out var tx))
            CompleteOwned(tx, commit: true);
        return base.NonQueryExecuted(command, eventData, result);
    }

    public override async ValueTask<int> NonQueryExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, int result,
        CancellationToken cancellationToken = default)
    {
        if (_ownedTransactions.TryRemove(eventData.CommandId, out var tx))
            await CompleteOwnedAsync(tx, commit: true, cancellationToken).ConfigureAwait(false);
        return await base.NonQueryExecutedAsync(command, eventData, result, cancellationToken).ConfigureAwait(false);
    }

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData)
    {
        if (_ownedTransactions.TryRemove(eventData.CommandId, out var tx))
            CompleteOwned(tx, commit: false);
        base.CommandFailed(command, eventData);
    }

    public override async Task CommandFailedAsync(
        DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        if (_ownedTransactions.TryRemove(eventData.CommandId, out var tx))
            await CompleteOwnedAsync(tx, commit: false, cancellationToken).ConfigureAwait(false);
        await base.CommandFailedAsync(command, eventData, cancellationToken).ConfigureAwait(false);
    }

    public override void CommandCanceled(DbCommand command, CommandEndEventData eventData)
    {
        if (_ownedTransactions.TryRemove(eventData.CommandId, out var tx))
            CompleteOwned(tx, commit: false);
        base.CommandCanceled(command, eventData);
    }

    public override async Task CommandCanceledAsync(
        DbCommand command, CommandEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (_ownedTransactions.TryRemove(eventData.CommandId, out var tx))
            await CompleteOwnedAsync(tx, commit: false, cancellationToken).ConfigureAwait(false);
        await base.CommandCanceledAsync(command, eventData, cancellationToken).ConfigureAwait(false);
    }

    private void EnsureTransactionAndPrincipal(DbCommand command, Guid commandId, bool allowReadOnly)
    {
        if (command.Connection is null)
            return;

        if (command.Transaction is not null)
        {
            _binder.Bind(command.Connection, command.Transaction, readOnly: false);
            return;
        }

        var principal = _binder.ResolvePrincipal();
        if (principal is null)
        {
            if (_binder.Options.RequirePrincipal)
                throw new InvalidOperationException("AmbitDB principal is required, but no principal was resolved.");
            return;
        }

        var readOnly = allowReadOnly && IsReadOnlySql(command.CommandText);
        var tx = command.Connection.BeginTransaction();
        try
        {
            _binder.Bind(command.Connection, tx, readOnly, force: true);
            command.Transaction = tx;
            _ownedTransactions[commandId] = tx;
        }
        catch
        {
            CompleteOwned(tx, commit: false);
            throw;
        }
    }

    private async ValueTask EnsureTransactionAndPrincipalAsync(
        DbCommand command, Guid commandId, bool allowReadOnly, CancellationToken cancellationToken)
    {
        if (command.Connection is null)
            return;

        if (command.Transaction is not null)
        {
            await _binder.BindAsync(command.Connection, command.Transaction, readOnly: false, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var principal = _binder.ResolvePrincipal();
        if (principal is null)
        {
            if (_binder.Options.RequirePrincipal)
                throw new InvalidOperationException("AmbitDB principal is required, but no principal was resolved.");
            return;
        }

        var readOnly = allowReadOnly && IsReadOnlySql(command.CommandText);
        var tx = await command.Connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _binder.BindAsync(command.Connection, tx, readOnly, cancellationToken, force: true)
                .ConfigureAwait(false);
            command.Transaction = tx;
            _ownedTransactions[commandId] = tx;
        }
        catch
        {
            await CompleteOwnedAsync(tx, commit: false, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    internal static bool IsReadOnlySql(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return false;

        var span = StripLeadingCommentsAndWhitespace(sql.AsSpan(), out var unclosedComment);
        if (unclosedComment || span.IsEmpty)
            return false;

        var startsSelect = StartsWithKeyword(span, "SELECT");
        var startsWith = !startsSelect && StartsWithKeyword(span, "WITH");
        if (!startsSelect && !startsWith)
            return false;

        // Strip trailing whitespace and optional single trailing semicolon.
        var body = span.TrimEnd();
        if (body.EndsWith(';'))
            body = body[..^1].TrimEnd();

        // Conservative: reject multi-statement batches.
        if (body.Contains(';'))
            return false;

        var bodyStr = body.ToString();
        if (MutatingKeywordRegex().IsMatch(bodyStr))
            return false;

        if (LockingClauseRegex().IsMatch(bodyStr))
            return false;

        if (MutatingFunctionRegex().IsMatch(bodyStr))
            return false;

        return true;
    }

    private static ReadOnlySpan<char> StripLeadingCommentsAndWhitespace(
        ReadOnlySpan<char> span,
        out bool unclosedComment)
    {
        unclosedComment = false;
        while (true)
        {
            span = span.TrimStart();
            if (span.IsEmpty)
                return span;

            if (span.StartsWith("--", StringComparison.Ordinal))
            {
                var nl = span.IndexOf('\n');
                if (nl < 0)
                    return ReadOnlySpan<char>.Empty;
                span = span[(nl + 1)..];
                continue;
            }

            if (span.StartsWith("/*", StringComparison.Ordinal))
            {
                var depth = 1;
                var idx = 2;
                while (idx < span.Length && depth > 0)
                {
                    if (idx + 1 < span.Length && span[idx] == '/' && span[idx + 1] == '*')
                    {
                        depth++;
                        idx += 2;
                    }
                    else if (idx + 1 < span.Length && span[idx] == '*' && span[idx + 1] == '/')
                    {
                        depth--;
                        idx += 2;
                    }
                    else
                    {
                        idx++;
                    }
                }

                if (depth > 0)
                {
                    unclosedComment = true;
                    return ReadOnlySpan<char>.Empty;
                }

                span = span[idx..];
                continue;
            }

            return span;
        }
    }

    private static bool StartsWithKeyword(ReadOnlySpan<char> span, string keyword)
    {
        if (!span.StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
            return false;

        if (span.Length == keyword.Length)
            return true;

        var next = span[keyword.Length];
        return char.IsWhiteSpace(next) || next == '(';
    }

    private void CompleteOwned(DbTransaction tx, bool commit)
    {
        _binder.Unbind(tx);
        try
        {
            if (commit) tx.Commit();
            else tx.Rollback();
        }
        catch
        {
            // Ignore cleanup errors when connection/transaction was already aborted.
        }
        finally
        {
            tx.Dispose();
        }
    }

    private async ValueTask CompleteOwnedAsync(
        DbTransaction tx, bool commit, CancellationToken cancellationToken = default)
    {
        _binder.Unbind(tx);
        try
        {
            if (commit) await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            else await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Ignore cleanup errors when connection/transaction was already aborted.
        }
        finally
        {
            await tx.DisposeAsync().ConfigureAwait(false);
        }
    }
}
