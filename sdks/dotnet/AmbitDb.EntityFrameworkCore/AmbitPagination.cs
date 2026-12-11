using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Npgsql;
using NpgsqlTypes;

namespace AmbitDb.EntityFrameworkCore;

public sealed record AmbitCursor(double SortValue, long TieId);

public sealed record AmbitTextCursor(double SortValue, string TieId);

public sealed record AmbitPage<T>(IReadOnlyList<T> Items, AmbitCursor? NextCursor);

public sealed record AmbitTextPage<T>(IReadOnlyList<T> Items, AmbitTextCursor? NextCursor);

public static class AmbitSortKey
{
    public static double FromDateTimeOffset(DateTimeOffset value)
        => value.ToUnixTimeMilliseconds() / 1000.0;

    public static double FromDateTime(DateTime value)
        => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)).ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>
    /// Lossless 48-bit UTF-8 prefix encoding matching pg_ambit's <c>ambit.to_sort_val(text)</c>.
    /// </summary>
    public static double FromText(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return 0.0;

        var bytes = Encoding.UTF8.GetBytes(value);
        ulong acc = 0;
        for (var i = 0; i < 6; i++)
        {
            ulong b = i < bytes.Length ? bytes[i] : 0UL;
            acc = (acc << 8) | b;
        }
        return acc / (double)(1UL << 48);
    }
}

public sealed record AmbitKeysetPage<T>(IReadOnlyList<T> Items, string? NextCursor, bool HasMore);

public static partial class AmbitPaginationExtensions
{
    private static readonly JsonSerializerOptions CursorJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly MethodInfo StringCompareMethod =
        typeof(string).GetMethod(nameof(string.Compare), [typeof(string), typeof(string)])!;

    private static readonly MethodInfo EfPropertyStringMethod =
        typeof(EF).GetMethod(nameof(EF.Property))!.MakeGenericMethod(typeof(string));

    [GeneratedRegex("^[a-zA-Z_][a-zA-Z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeIdentifierRegex();

    private sealed class CursorBox<T>(T value)
    {
        public T Value { get; } = value;
    }

    private sealed record SingleKeyCursorPayload<TKey>(TKey K);

    private sealed record CompositeKeyCursorPayload<TSort, TTie>(TSort S, TTie T);

    private sealed record OrderedKeysetCursorPayload(string F, JsonElement[] V);

    private sealed record OrderClause(
        LambdaExpression Selector,
        bool Descending,
        bool EnumAsString,
        bool IsKnownNonNullable = false);

    private sealed class ParameterReplacer(ParameterExpression source, ParameterExpression target) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node)
            => ReferenceEquals(node, source) ? target : base.VisitParameter(node);
    }

    public static Task<AmbitPage<T>> ToAmbitPageAsync<T>(
        this DbSet<T> dbSet,
        string permission,
        string keyColumn,
        string tieColumn,
        Func<T, double> sortValueSelector,
        Func<T, long> tieIdSelector,
        int pageSize = 20,
        AmbitCursor? cursor = null,
        bool descending = false,
        CancellationToken cancellationToken = default)
        where T : class
    {
        return dbSet.ToAmbitPageAsync(
            permission,
            keyColumn,
            tieColumn,
            sortValueSelector,
            tieIdSelector,
            whereClause: null,
            parameters: null,
            pageSize: pageSize,
            cursor: cursor,
            descending: descending,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Executes an indexed GiST KNN authorized page query against <paramref name="dbSet"/> with an optional
    /// SQL <paramref name="whereClause"/> and bound <paramref name="parameters"/>.
    /// </summary>
    public static async Task<AmbitPage<T>> ToAmbitPageAsync<T>(
        this DbSet<T> dbSet,
        string permission,
        string keyColumn,
        string tieColumn,
        Func<T, double> sortValueSelector,
        Func<T, long> tieIdSelector,
        string? whereClause,
        IEnumerable<NpgsqlParameter>? parameters = null,
        int pageSize = 20,
        AmbitCursor? cursor = null,
        bool descending = false,
        CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(dbSet);
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        ArgumentNullException.ThrowIfNull(sortValueSelector);
        ArgumentNullException.ThrowIfNull(tieIdSelector);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);

        ValidateIdentifier(keyColumn, nameof(keyColumn));
        ValidateIdentifier(tieColumn, nameof(tieColumn));

        if (!string.IsNullOrWhiteSpace(whereClause) && whereClause.Contains(';'))
            throw new ArgumentException("WHERE clause must not contain statement terminators (';').", nameof(whereClause));

        var entityType = dbSet.EntityType;
        var tableName = entityType.GetTableName()
            ?? throw new InvalidOperationException($"Entity {typeof(T).Name} is not mapped to a table.");
        var schema = entityType.GetSchema();
        var qualifiedTable = string.IsNullOrEmpty(schema)
            ? $"\"{tableName}\""
            : $"\"{schema}\".\"{tableName}\"";

        var storeObject = StoreObjectIdentifier.Table(tableName, schema);
        var selectColumns = string.Join(", ", entityType.GetProperties()
            .Select(p => p.GetColumnName(storeObject))
            .Where(c => !string.IsNullOrEmpty(c))
            .Select(c => $"\"{c}\""));

        var extraPredicate = string.IsNullOrWhiteSpace(whereClause)
            ? string.Empty
            : $"\n  AND ({whereClause})";

        var direction = descending ? "DESC" : "ASC";
        var sql = $"""
            SELECT {selectColumns} FROM {qualifiedTable}
            WHERE "{keyColumn}" @> ambit.auth_query(@__ambit_perm, @__ambit_cval, @__ambit_cid, @__ambit_desc){extraPredicate}
            ORDER BY "{keyColumn}" <-> ambit.auth_query(@__ambit_perm, @__ambit_cval, @__ambit_cid, @__ambit_desc), "{tieColumn}" {direction}
            LIMIT @__ambit_limit
            """;

        var sqlParams = new List<object>
        {
            new NpgsqlParameter("__ambit_perm", NpgsqlDbType.Text) { Value = permission },
            new NpgsqlParameter("__ambit_cval", NpgsqlDbType.Double)
            {
                Value = cursor is null ? DBNull.Value : cursor.SortValue
            },
            new NpgsqlParameter("__ambit_cid", NpgsqlDbType.Bigint)
            {
                Value = cursor is null ? DBNull.Value : cursor.TieId
            },
            new NpgsqlParameter("__ambit_desc", NpgsqlDbType.Boolean) { Value = descending },
            new NpgsqlParameter("__ambit_limit", NpgsqlDbType.Integer) { Value = pageSize + 1 }
        };

        if (parameters is not null)
        {
            foreach (var p in parameters)
            {
                ArgumentNullException.ThrowIfNull(p);
                sqlParams.Add(p);
            }
        }

        var rows = await dbSet
            .FromSqlRaw(sql, sqlParams.ToArray())
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        AmbitCursor? nextCursor = null;
        if (rows.Count > pageSize)
        {
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            nextCursor = new AmbitCursor(sortValueSelector(last), tieIdSelector(last));
        }

        return new AmbitPage<T>(rows, nextCursor);
    }

    /// <summary>
    /// Executes an indexed GiST KNN authorized page query against <paramref name="dbSet"/> for entities
    /// with string/UUID primary keys or text/timestamp/composite sort columns (requires pg_ambit 1.3+).
    /// Uses an inclusive GiST sort boundary (<c>p_cursor_id =&gt; NULL</c>) paired with exact SQL tie-breaking
    /// on <paramref name="tieColumn"/> so no rows are ever skipped or duplicated across equal sort keys.
    /// </summary>
    public static async Task<AmbitTextPage<T>> ToAmbitPageAsync<T>(
        this DbSet<T> dbSet,
        string permission,
        string keyColumn,
        string sortColumnSql,
        string tieColumn,
        Func<T, double> sortValueSelector,
        Func<T, string> tieIdSelector,
        string? whereClause = null,
        IEnumerable<NpgsqlParameter>? parameters = null,
        int pageSize = 20,
        AmbitTextCursor? cursor = null,
        bool descending = false,
        CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(dbSet);
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        ArgumentException.ThrowIfNullOrWhiteSpace(sortColumnSql);
        ArgumentNullException.ThrowIfNull(sortValueSelector);
        ArgumentNullException.ThrowIfNull(tieIdSelector);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);

        ValidateIdentifier(keyColumn, nameof(keyColumn));
        ValidateIdentifier(tieColumn, nameof(tieColumn));

        if (sortColumnSql.Contains(';'))
            throw new ArgumentException("Sort expression must not contain statement terminators (';').", nameof(sortColumnSql));
        if (!string.IsNullOrWhiteSpace(whereClause) && whereClause.Contains(';'))
            throw new ArgumentException("WHERE clause must not contain statement terminators (';').", nameof(whereClause));

        var entityType = dbSet.EntityType;
        var tableName = entityType.GetTableName()
            ?? throw new InvalidOperationException($"Entity {typeof(T).Name} is not mapped to a table.");
        var schema = entityType.GetSchema();
        var qualifiedTable = string.IsNullOrEmpty(schema)
            ? $"\"{tableName}\""
            : $"\"{schema}\".\"{tableName}\"";

        var storeObject = StoreObjectIdentifier.Table(tableName, schema);
        var selectColumns = string.Join(", ", entityType.GetProperties()
            .Select(p => p.GetColumnName(storeObject))
            .Where(c => !string.IsNullOrEmpty(c))
            .Select(c => $"\"{c}\""));

        var op = descending ? "<" : ">";
        var direction = descending ? "DESC" : "ASC";
        var cursorTieClause = cursor is null
            ? string.Empty
            : $"\n  AND ((ambit.to_sort_val({sortColumnSql}) {op} @__ambit_cval) OR (ambit.to_sort_val({sortColumnSql}) = @__ambit_cval AND \"{tieColumn}\" {op} @__ambit_ctie))";

        var extraPredicate = string.IsNullOrWhiteSpace(whereClause)
            ? string.Empty
            : $"\n  AND ({whereClause})";

        var sql = $"""
            SELECT {selectColumns} FROM {qualifiedTable}
            WHERE "{keyColumn}" @> ambit.auth_query(@__ambit_perm, @__ambit_cval, NULL::bigint, @__ambit_desc){cursorTieClause}{extraPredicate}
            ORDER BY "{keyColumn}" <-> ambit.auth_query(@__ambit_perm, @__ambit_cval, NULL::bigint, @__ambit_desc), "{tieColumn}" {direction}
            LIMIT @__ambit_limit
            """;

        var sqlParams = new List<object>
        {
            new NpgsqlParameter("__ambit_perm", NpgsqlDbType.Text) { Value = permission },
            new NpgsqlParameter("__ambit_cval", NpgsqlDbType.Double)
            {
                Value = cursor is null ? DBNull.Value : cursor.SortValue
            },
            new NpgsqlParameter("__ambit_desc", NpgsqlDbType.Boolean) { Value = descending },
            new NpgsqlParameter("__ambit_limit", NpgsqlDbType.Integer) { Value = pageSize + 1 }
        };

        if (cursor is not null)
            sqlParams.Add(new NpgsqlParameter("__ambit_ctie", NpgsqlDbType.Text) { Value = cursor.TieId });

        if (parameters is not null)
        {
            foreach (var p in parameters)
            {
                ArgumentNullException.ThrowIfNull(p);
                sqlParams.Add(p);
            }
        }

        var rows = await dbSet
            .FromSqlRaw(sql, sqlParams.ToArray())
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        AmbitTextCursor? nextCursor = null;
        if (rows.Count > pageSize)
        {
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            nextCursor = new AmbitTextCursor(sortValueSelector(last), tieIdSelector(last));
        }

        return new AmbitTextPage<T>(rows, nextCursor);
    }

    /// <summary>
    /// Executes keyset pagination on any LINQ <see cref="IQueryable{T}"/> (preserving <c>.Where()</c>,
    /// <c>.Include()</c>, joins, and PostgreSQL RLS) using an opaque URL-safe base64 cursor.
    /// </summary>
    public static async Task<AmbitKeysetPage<T>> ToAmbitKeysetPageAsync<T, TKey>(
        this IQueryable<T> query,
        Expression<Func<T, TKey>> keySelector,
        int pageSize = 20,
        string? cursor = null,
        bool descending = false,
        CancellationToken cancellationToken = default)
        where T : class
        where TKey : IComparable<TKey>
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);

        var filtered = query;
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            var payload = DecodeCursor<SingleKeyCursorPayload<TKey>>(cursor);
            var param = keySelector.Parameters[0];
            var box = new CursorBox<TKey>(payload.K);
            var valueExpr = Expression.Property(Expression.Constant(box), nameof(CursorBox<TKey>.Value));
            var comparison = BuildKeyComparison<TKey>(keySelector.Body, valueExpr, descending);
            var predicate = Expression.Lambda<Func<T, bool>>(comparison, param);
            filtered = filtered.Where(predicate);
        }

        var ordered = descending
            ? filtered.OrderByDescending(keySelector)
            : filtered.OrderBy(keySelector);

        var rows = await ordered
            .Take(pageSize + 1)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        string? nextCursor = null;
        var hasMore = rows.Count > pageSize;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
            var getKey = keySelector.Compile();
            nextCursor = EncodeCursor(new SingleKeyCursorPayload<TKey>(getKey(rows[^1])));
        }

        return new AmbitKeysetPage<T>(rows, nextCursor, hasMore);
    }

    /// <summary>
    /// Executes composite keyset pagination (<paramref name="sortSelector"/>, <paramref name="tieSelector"/>)
    /// on any LINQ <see cref="IQueryable{T}"/> with an opaque URL-safe base64 cursor.
    /// </summary>
    public static async Task<AmbitKeysetPage<T>> ToAmbitKeysetPageAsync<T, TSort, TTie>(
        this IQueryable<T> query,
        Expression<Func<T, TSort>> sortSelector,
        Expression<Func<T, TTie>> tieSelector,
        int pageSize = 20,
        string? cursor = null,
        bool descending = false,
        CancellationToken cancellationToken = default)
        where T : class
        where TSort : IComparable<TSort>
        where TTie : IComparable<TTie>
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(sortSelector);
        ArgumentNullException.ThrowIfNull(tieSelector);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);

        var filtered = query;
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            var payload = DecodeCursor<CompositeKeyCursorPayload<TSort, TTie>>(cursor);
            var param = sortSelector.Parameters[0];
            var tieBody = new ParameterReplacer(tieSelector.Parameters[0], param).Visit(tieSelector.Body);

            var sortBox = new CursorBox<TSort>(payload.S);
            var tieBox = new CursorBox<TTie>(payload.T);
            var sortVal = Expression.Property(Expression.Constant(sortBox), nameof(CursorBox<TSort>.Value));
            var tieVal = Expression.Property(Expression.Constant(tieBox), nameof(CursorBox<TTie>.Value));

            var sortStep = BuildKeyComparison<TSort>(sortSelector.Body, sortVal, descending);
            var sortEqual = Expression.Equal(sortSelector.Body, sortVal);
            var tieStep = BuildKeyComparison<TTie>(tieBody, tieVal, descending);

            var combined = Expression.OrElse(sortStep, Expression.AndAlso(sortEqual, tieStep));
            var predicate = Expression.Lambda<Func<T, bool>>(combined, param);
            filtered = filtered.Where(predicate);
        }

        var ordered = descending
            ? filtered.OrderByDescending(sortSelector).ThenByDescending(tieSelector)
            : filtered.OrderBy(sortSelector).ThenBy(tieSelector);

        var rows = await ordered
            .Take(pageSize + 1)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        string? nextCursor = null;
        var hasMore = rows.Count > pageSize;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
            var getSort = sortSelector.Compile();
            var getTie = tieSelector.Compile();
            var last = rows[^1];
            nextCursor = EncodeCursor(new CompositeKeyCursorPayload<TSort, TTie>(getSort(last), getTie(last)));
        }

        return new AmbitKeysetPage<T>(rows, nextCursor, hasMore);
    }

    /// <summary>
    /// Executes keyset pagination over an already-ordered LINQ <see cref="IQueryable{T}"/>
    /// (<c>OrderBy</c>/<c>OrderByDescending</c> and any <c>ThenBy</c>/<c>ThenByDescending</c> clauses),
    /// supporting arbitrary multi-column composite sort orders, string- or integer-stored enums, and
    /// opaque URL-safe base64 cursors with order fingerprinting.
    /// </summary>
    public static async Task<AmbitKeysetPage<T>> ToAmbitKeysetPageAsync<T>(
        this IQueryable<T> query,
        int pageSize = 20,
        string? cursor = null,
        CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);

        var (filtered, clauses, fingerprint) = PrepareOrderedKeysetQuery(
            query,
            pageSize,
            cursor,
            visiblePredicate: null,
            callerMethodName: nameof(ToAmbitKeysetPageAsync));

        return await MaterializeOrderedKeysetPageAsync(filtered, clauses, fingerprint, pageSize, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Filters <paramref name="query"/> using Track 1 stateless <c>ambit.visible(resource_id, principal_id, permission)</c>
    /// without requiring RLS or <c>ambit.set_principal</c>. Resolves <typeparamref name="T"/>'s resource property via
    /// <c>HasAmbitResource(...)</c> or a <c>ResourceId</c> property.
    /// </summary>
    public static IQueryable<T> WhereAmbitVisible<T>(
        this IQueryable<T> query,
        string principalId,
        string permission)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(principalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);

        var entityType = FindEntityType(query.Expression);
        var predicate = BuildVisiblePredicate<T>(entityType, principalId, permission);
        return query.Where(predicate);
    }

    /// <summary>
    /// Filters <paramref name="query"/> using Track 1 stateless <c>ambit.visible(resource_id, principal_ids, permission)</c>.
    /// </summary>
    public static IQueryable<T> WhereAmbitVisible<T>(
        this IQueryable<T> query,
        string[] principalIds,
        string permission)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(principalIds);
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);

        var entityType = FindEntityType(query.Expression);
        var predicate = BuildVisibleArrayPredicate<T>(entityType, principalIds, permission);
        return query.Where(predicate);
    }

    /// <summary>
    /// Builds the exact parameterized <see cref="IQueryable{T}"/> executed by
    /// <see cref="ToAmbitPageAsync{T}(IQueryable{T}, string, string, int, string?, CancellationToken)"/>
    /// (useful for <c>.ToQueryString()</c> inspection and <c>EXPLAIN</c> verification).
    /// </summary>
    public static IQueryable<T> AsAmbitPageQuery<T>(
        this IQueryable<T> orderedQuery,
        string principalId,
        string permission,
        int pageSize = 20,
        string? cursor = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(orderedQuery);
        ArgumentNullException.ThrowIfNull(principalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);

        var entityType = FindEntityType(orderedQuery.Expression);
        var visible = BuildVisiblePredicate<T>(entityType, principalId, permission);
        var (filtered, _, _) = PrepareOrderedKeysetQuery(
            orderedQuery,
            pageSize,
            cursor,
            visiblePredicate: visible,
            callerMethodName: nameof(ToAmbitPageAsync));

        return filtered.Take(pageSize + 1);
    }

    /// <summary>
    /// Executes Track 1 stateless authorized keyset pagination over an ordered LINQ <see cref="IQueryable{T}"/>
    /// (<c>OrderBy</c>/<c>OrderByDescending</c> + <c>ThenBy</c>/<c>ThenByDescending</c>).
    /// Injects <c>WHERE ambit.visible(resource_col, @principalId, @permission)</c> and deterministic multi-column
    /// keyset cursor bounds so PostgreSQL's <c>pg_ambit</c> planner hook executes <c>AmbitSubtreeIndexScan</c> in ~1 ms.
    /// </summary>
    public static async Task<AmbitKeysetPage<T>> ToAmbitPageAsync<T>(
        this IQueryable<T> orderedQuery,
        string principalId,
        string permission,
        int pageSize = 20,
        string? cursor = null,
        CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(orderedQuery);
        ArgumentNullException.ThrowIfNull(principalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);

        var entityType = FindEntityType(orderedQuery.Expression);
        var visible = BuildVisiblePredicate<T>(entityType, principalId, permission);
        var (filtered, clauses, fingerprint) = PrepareOrderedKeysetQuery(
            orderedQuery,
            pageSize,
            cursor,
            visiblePredicate: visible,
            callerMethodName: nameof(ToAmbitPageAsync));

        return await MaterializeOrderedKeysetPageAsync(filtered, clauses, fingerprint, pageSize, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Executes Track 1 stateless authorized keyset pagination over an ordered LINQ <see cref="IQueryable{T}"/>
    /// for an explicit set of <paramref name="principalIds"/>.
    /// </summary>
    public static async Task<AmbitKeysetPage<T>> ToAmbitPageAsync<T>(
        this IQueryable<T> orderedQuery,
        string[] principalIds,
        string permission,
        int pageSize = 20,
        string? cursor = null,
        CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(orderedQuery);
        ArgumentNullException.ThrowIfNull(principalIds);
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);

        var entityType = FindEntityType(orderedQuery.Expression);
        var visible = BuildVisibleArrayPredicate<T>(entityType, principalIds, permission);
        var (filtered, clauses, fingerprint) = PrepareOrderedKeysetQuery(
            orderedQuery,
            pageSize,
            cursor,
            visiblePredicate: visible,
            callerMethodName: nameof(ToAmbitPageAsync));

        return await MaterializeOrderedKeysetPageAsync(filtered, clauses, fingerprint, pageSize, cancellationToken)
            .ConfigureAwait(false);
    }

    private static (IQueryable<T> FilteredOrdered, List<OrderClause> Clauses, string Fingerprint) PrepareOrderedKeysetQuery<T>(
        IQueryable<T> query,
        int pageSize,
        string? cursor,
        Expression<Func<T, bool>>? visiblePredicate,
        string callerMethodName)
        where T : class
    {
        _ = pageSize;
        var (unordered, clauses) = ExtractOrderClauses(query);
        if (clauses.Count == 0)
        {
            throw new InvalidOperationException(
                $"{callerMethodName} requires an ordered query (OrderBy or OrderByDescending).");
        }

        var entityType = FindEntityType(query.Expression);
        if (typeof(T).GetProperty("Id") is { } idProp
            && typeof(IComparable).IsAssignableFrom(idProp.PropertyType)
            && !clauses.Any(c => c.Selector.Body is MemberExpression me && me.Member == idProp))
        {
            var idParam = Expression.Parameter(typeof(T), "x");
            var idLambda = Expression.Lambda(Expression.Property(idParam, idProp), idParam);
            var tieDesc = clauses[^1].Descending;
            clauses.Add(new OrderClause(
                idLambda,
                tieDesc,
                IsStringConvertedEnum(entityType, idLambda.Body),
                IsPropertyKnownNonNullable(entityType, idLambda.Body)));
        }

        if (visiblePredicate is not null)
            unordered = unordered.Where(visiblePredicate);

        var fingerprint = ComputeOrderFingerprint<T>(clauses);
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            var payload = DecodeCursor<OrderedKeysetCursorPayload>(cursor);
            if (!string.Equals(payload.F, fingerprint, StringComparison.Ordinal)
                || payload.V is null
                || payload.V.Length != clauses.Count)
            {
                throw new ArgumentException("Invalid pagination cursor.", nameof(cursor));
            }

            var values = new object?[clauses.Count];
            for (var i = 0; i < clauses.Count; i++)
            {
                values[i] = DeserializeKeyValue(payload.V[i], clauses[i].Selector.ReturnType, nameof(cursor));
            }

            var param = Expression.Parameter(typeof(T), "x");
            var predicate = BuildCompositeKeysetPredicate(param, clauses, values);
            unordered = unordered.Where(Expression.Lambda<Func<T, bool>>(predicate, param));
        }

        return (ApplyOrderClauses(unordered, clauses), clauses, fingerprint);
    }

    private static async Task<AmbitKeysetPage<T>> MaterializeOrderedKeysetPageAsync<T>(
        IQueryable<T> filteredOrdered,
        IReadOnlyList<OrderClause> clauses,
        string fingerprint,
        int pageSize,
        CancellationToken cancellationToken)
        where T : class
    {
        var rows = await filteredOrdered
            .Take(pageSize + 1)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        string? nextCursor = null;
        var hasMore = rows.Count > pageSize;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            var serialized = new JsonElement[clauses.Count];
            for (var i = 0; i < clauses.Count; i++)
            {
                var value = clauses[i].Selector.Compile().DynamicInvoke(last);
                serialized[i] = JsonSerializer.SerializeToElement(value, clauses[i].Selector.ReturnType, CursorJsonOptions);
            }
            nextCursor = EncodeCursor(new OrderedKeysetCursorPayload(fingerprint, serialized));
        }

        return new AmbitKeysetPage<T>(rows, nextCursor, hasMore);
    }

    private static Expression<Func<T, bool>> BuildVisiblePredicate<T>(
        IEntityType? entityType,
        string principalId,
        string permission)
        where T : class
    {
        var param = Expression.Parameter(typeof(T), "e");
        var resourceExpr = BuildResourcePropertyAccess<T>(param, entityType);
        var principalExpr = CreateBoxedValueExpression(typeof(string), principalId);
        var permissionExpr = CreateBoxedValueExpression(typeof(string), permission);
        var call = Expression.Call(AmbitDbFunctions.VisibleSingleMethod, resourceExpr, principalExpr, permissionExpr);
        return Expression.Lambda<Func<T, bool>>(call, param);
    }

    private static Expression<Func<T, bool>> BuildVisibleArrayPredicate<T>(
        IEntityType? entityType,
        string[] principalIds,
        string permission)
        where T : class
    {
        var param = Expression.Parameter(typeof(T), "e");
        var resourceExpr = BuildResourcePropertyAccess<T>(param, entityType);
        var principalsExpr = CreateBoxedValueExpression(typeof(string[]), principalIds);
        var permissionExpr = CreateBoxedValueExpression(typeof(string), permission);
        var call = Expression.Call(AmbitDbFunctions.VisibleArrayMethod, resourceExpr, principalsExpr, permissionExpr);
        return Expression.Lambda<Func<T, bool>>(call, param);
    }

    private static Expression BuildResourcePropertyAccess<T>(ParameterExpression param, IEntityType? entityType)
        where T : class
    {
        var propName = ResolveEntityResourcePropertyName<T>(entityType);
        if (typeof(T).GetProperty(propName, BindingFlags.Public | BindingFlags.Instance) is { } clrProp
            && clrProp.PropertyType == typeof(string))
        {
            return Expression.Property(param, clrProp);
        }

        return Expression.Call(EfPropertyStringMethod, param, Expression.Constant(propName));
    }

    private static string ResolveEntityResourcePropertyName<T>(IEntityType? entityType)
    {
        if (entityType?.FindAnnotation(AmbitModelAnnotations.ResourcePropertyName)?.Value is string annotated
            && !string.IsNullOrWhiteSpace(annotated))
        {
            return annotated;
        }

        if (typeof(T).GetProperty("ResourceId", BindingFlags.Public | BindingFlags.Instance) is { } clrExact)
            return clrExact.Name;

        if (entityType?.FindProperty("ResourceId") is { } modelExact)
            return modelExact.Name;

        if (entityType?.GetProperties().FirstOrDefault(
                p => string.Equals(p.Name, "ResourceId", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(p.Name, "resource_id", StringComparison.OrdinalIgnoreCase)) is { } modelCi)
        {
            return modelCi.Name;
        }

        if (typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance).FirstOrDefault(
                p => string.Equals(p.Name, "ResourceId", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(p.Name, "resource_id", StringComparison.OrdinalIgnoreCase)) is { } clrCi)
        {
            return clrCi.Name;
        }

        throw new InvalidOperationException(
            $"Entity '{typeof(T).Name}' does not have a 'ResourceId' property or HasAmbitResource(...) configuration.");
    }

    private static (IQueryable<T> Unordered, List<OrderClause> Clauses) ExtractOrderClauses<T>(IQueryable<T> query)
    {
        var entityType = FindEntityType(query.Expression);
        var outerWrappers = new Stack<MethodCallExpression>();
        var stack = new Stack<OrderClause>();
        var current = query.Expression;

        // Unwrap post-ordering filters/includes/tracking wrappers (e.g. ordered.Where(...).AsNoTracking()).
        while (current is MethodCallExpression wrapper
               && !(wrapper.Method.DeclaringType == typeof(Queryable)
                    && wrapper.Method.Name is nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending)
                        or nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending))
               && wrapper.Arguments.Count > 0
               && typeof(IQueryable<T>).IsAssignableFrom(wrapper.Arguments[0].Type))
        {
            outerWrappers.Push(wrapper);
            current = wrapper.Arguments[0];
        }

        while (current is MethodCallExpression call
               && call.Method.DeclaringType == typeof(Queryable)
               && call.Method.Name is nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending)
                   or nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending))
        {
            var lambda = UnwrapLambda(call.Arguments[1]);
            var descending = call.Method.Name is nameof(Queryable.OrderByDescending) or nameof(Queryable.ThenByDescending);
            stack.Push(new OrderClause(
                lambda,
                descending,
                IsStringConvertedEnum(entityType, lambda.Body),
                IsPropertyKnownNonNullable(entityType, lambda.Body)));
            current = call.Arguments[0];
        }

        while (outerWrappers.Count > 0)
        {
            var wrapper = outerWrappers.Pop();
            var args = wrapper.Arguments.ToArray();
            args[0] = current;
            current = Expression.Call(wrapper.Object, wrapper.Method, args);
        }

        return (query.Provider.CreateQuery<T>(current), stack.ToList());
    }

    private static IQueryable<T> ApplyOrderClauses<T>(IQueryable<T> source, IReadOnlyList<OrderClause> clauses)
    {
        var expr = source.Expression;
        for (var i = 0; i < clauses.Count; i++)
        {
            var clause = clauses[i];
            var methodName = i == 0
                ? (clause.Descending ? nameof(Queryable.OrderByDescending) : nameof(Queryable.OrderBy))
                : (clause.Descending ? nameof(Queryable.ThenByDescending) : nameof(Queryable.ThenBy));
            expr = Expression.Call(
                typeof(Queryable),
                methodName,
                [typeof(T), clause.Selector.ReturnType],
                expr,
                Expression.Quote(clause.Selector));
        }
        return source.Provider.CreateQuery<T>(expr);
    }

    private static LambdaExpression UnwrapLambda(Expression expression) => expression switch
    {
        UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression lambda } => lambda,
        LambdaExpression lambda => lambda,
        _ => throw new NotSupportedException($"Unsupported ordering expression '{expression}'.")
    };

    private static IEntityType? FindEntityType(Expression? expression)
    {
        while (expression is not null)
        {
            if (expression is EntityQueryRootExpression root)
                return root.EntityType;

            expression = expression switch
            {
                MethodCallExpression call when call.Arguments.Count > 0 => call.Arguments[0],
                UnaryExpression unary => unary.Operand,
                _ => null
            };
        }
        return null;
    }

    private static bool IsStringConvertedEnum(IEntityType? entityType, Expression body)
    {
        var type = Nullable.GetUnderlyingType(body.Type) ?? body.Type;
        if (!type.IsEnum)
            return false;

        if (entityType is not null && body is MemberExpression member)
        {
            var prop = entityType.FindProperty(member.Member.Name);
            if (prop is not null)
            {
                return prop.GetProviderClrType() == typeof(string)
                    || prop.GetValueConverter()?.ProviderClrType == typeof(string);
            }
        }
        return false;
    }

    private static bool IsPropertyKnownNonNullable(IEntityType? entityType, Expression body)
    {
        if (body.Type.IsValueType)
            return Nullable.GetUnderlyingType(body.Type) is null;

        while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary)
            body = unary.Operand;

        if (entityType is not null && body is MemberExpression member)
        {
            var prop = entityType.FindProperty(member.Member.Name);
            if (prop is not null)
                return !prop.IsNullable;
        }

        return false;
    }

    private static string ComputeOrderFingerprint<T>(IReadOnlyList<OrderClause> clauses)
    {
        var sb = new StringBuilder(typeof(T).FullName);
        foreach (var c in clauses)
        {
            sb.Append('|').Append(c.Descending ? "D:" : "A:").Append(c.Selector.Body);
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToBase64String(hash, 0, 9).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static object? DeserializeKeyValue(JsonElement element, Type targetType, string paramName)
    {
        try
        {
            if (element.ValueKind == JsonValueKind.Null)
            {
                if (!targetType.IsValueType || Nullable.GetUnderlyingType(targetType) is not null)
                    return null;
                throw new ArgumentException("Invalid pagination cursor.", paramName);
            }
            return element.Deserialize(targetType, CursorJsonOptions);
        }
        catch (ArgumentException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ArgumentException("Invalid pagination cursor.", paramName, ex);
        }
    }

    private static Expression BuildCompositeKeysetPredicate(
        ParameterExpression param,
        IReadOnlyList<OrderClause> clauses,
        IReadOnlyList<object?> values)
    {
        Expression? result = null;
        Expression? equalityPrefix = null;

        for (var i = 0; i < clauses.Count; i++)
        {
            var clause = clauses[i];
            var memberExpr = new ParameterReplacer(clause.Selector.Parameters[0], param).Visit(clause.Selector.Body);
            var step = BuildDynamicKeyComparison(
                memberExpr,
                clause.Selector.ReturnType,
                values[i],
                clause.Descending,
                clause.EnumAsString,
                clause.IsKnownNonNullable);

            var branch = equalityPrefix is null ? step : Expression.AndAlso(equalityPrefix, step);
            result = result is null ? branch : Expression.OrElse(result, branch);

            if (i + 1 < clauses.Count)
            {
                var eq = BuildDynamicKeyEquality(memberExpr, clause.Selector.ReturnType, values[i]);
                equalityPrefix = equalityPrefix is null ? eq : Expression.AndAlso(equalityPrefix, eq);
            }
        }

        return result ?? Expression.Constant(true);
    }

    private static Expression CreateBoxedValueExpression(Type type, object? value)
    {
        var boxType = typeof(CursorBox<>).MakeGenericType(type);
        var box = Activator.CreateInstance(boxType, value)!;
        return Expression.Property(Expression.Constant(box, boxType), nameof(CursorBox<object>.Value));
    }

    private static Expression BuildDynamicKeyEquality(Expression memberExpr, Type type, object? value)
    {
        if (value is null)
            return Expression.Equal(memberExpr, Expression.Constant(null, type));
        var valExpr = CreateBoxedValueExpression(type, value);
        return Expression.Equal(memberExpr, valExpr);
    }

    private static Expression BuildDynamicKeyComparison(
        Expression memberExpr,
        Type type,
        object? value,
        bool descending,
        bool enumAsString,
        bool isKnownNonNullable)
    {
        var underlying = Nullable.GetUnderlyingType(type);
        var effectiveType = underlying ?? type;

        // PostgreSQL default NULL ordering: ASC puts NULLS LAST; DESC puts NULLS FIRST.
        if (value is null)
        {
            return descending
                ? Expression.NotEqual(memberExpr, Expression.Constant(null, type))
                : Expression.Constant(false);
        }

        Expression nonNullStep;
        if (effectiveType.IsEnum)
        {
            nonNullStep = BuildEnumStepExpression(memberExpr, type, effectiveType, value, descending, enumAsString);
        }
        else if (effectiveType == typeof(string))
        {
            var valExpr = CreateBoxedValueExpression(type, value);
            var cmp = Expression.Call(StringCompareMethod, memberExpr, valExpr);
            nonNullStep = descending
                ? Expression.LessThan(cmp, Expression.Constant(0))
                : Expression.GreaterThan(cmp, Expression.Constant(0));
        }
        else if (effectiveType == typeof(bool))
        {
            var boolVal = (bool)value;
            if ((!descending && !boolVal) || (descending && boolVal))
            {
                var target = CreateBoxedValueExpression(type, !boolVal);
                nonNullStep = Expression.Equal(memberExpr, target);
            }
            else
            {
                nonNullStep = Expression.Constant(false);
            }
        }
        else if (HasBuiltInOrderingOperator(effectiveType))
        {
            var left = underlying is not null ? Expression.Property(memberExpr, nameof(Nullable<int>.Value)) : memberExpr;
            var right = CreateBoxedValueExpression(effectiveType, value);
            var cmp = descending ? Expression.LessThan(left, right) : Expression.GreaterThan(left, right);
            nonNullStep = underlying is not null
                ? Expression.AndAlso(Expression.Property(memberExpr, nameof(Nullable<int>.HasValue)), cmp)
                : cmp;
        }
        else
        {
            var left = underlying is not null ? Expression.Property(memberExpr, nameof(Nullable<int>.Value)) : memberExpr;
            var right = CreateBoxedValueExpression(effectiveType, value);
            var compareTo = effectiveType.GetMethod(nameof(IComparable.CompareTo), [effectiveType])
                ?? throw new NotSupportedException($"Key type '{effectiveType.FullName}' does not support ordering comparisons.");
            var call = Expression.Call(left, compareTo, right);
            var cmp = descending
                ? Expression.LessThan(call, Expression.Constant(0))
                : Expression.GreaterThan(call, Expression.Constant(0));
            nonNullStep = underlying is not null
                ? Expression.AndAlso(Expression.Property(memberExpr, nameof(Nullable<int>.HasValue)), cmp)
                : cmp;
        }

        if (isKnownNonNullable)
            return nonNullStep;

        // For ASC on nullable types, NULLs sort AFTER non-null values (NULLS LAST).
        if (!descending && (!type.IsValueType || underlying is not null))
        {
            return Expression.OrElse(nonNullStep, Expression.Equal(memberExpr, Expression.Constant(null, type)));
        }

        // For DESC on nullable reference types (like nullable string), exclude NULLs since NULLS FIRST already passed.
        if (descending && !type.IsValueType)
        {
            return Expression.AndAlso(Expression.NotEqual(memberExpr, Expression.Constant(null, type)), nonNullStep);
        }

        return nonNullStep;
    }

    private static Expression BuildEnumStepExpression(
        Expression memberExpr,
        Type columnType,
        Type enumType,
        object cursorValue,
        bool descending,
        bool enumAsString)
    {
        var all = Enum.GetValues(enumType).Cast<object>();
        var matching = all.Where(candidate =>
        {
            int cmp;
            if (enumAsString)
            {
                cmp = string.CompareOrdinal(candidate.ToString(), cursorValue.ToString());
            }
            else
            {
                cmp = Comparer<object>.Default.Compare(candidate, cursorValue);
            }
            return descending ? cmp < 0 : cmp > 0;
        }).ToArray();

        if (matching.Length == 0)
            return Expression.Constant(false);

        Expression? combined = null;
        foreach (var item in matching)
        {
            var eq = Expression.Equal(memberExpr, CreateBoxedValueExpression(columnType, item));
            combined = combined is null ? eq : Expression.OrElse(combined, eq);
        }
        return combined!;
    }

    private static BinaryExpression BuildKeyComparison<TKey>(Expression left, Expression right, bool descending)
    {
        var type = typeof(TKey);
        if (type == typeof(string))
        {
            var cmp = Expression.Call(StringCompareMethod, left, right);
            return descending
                ? Expression.LessThan(cmp, Expression.Constant(0))
                : Expression.GreaterThan(cmp, Expression.Constant(0));
        }

        if (HasBuiltInOrderingOperator(type))
        {
            return descending
                ? Expression.LessThan(left, right)
                : Expression.GreaterThan(left, right);
        }

        var compareTo = type.GetMethod(nameof(IComparable<TKey>.CompareTo), [type])
            ?? throw new NotSupportedException($"Key type '{type.FullName}' does not support ordering comparisons.");
        var call = Expression.Call(left, compareTo, right);
        return descending
            ? Expression.LessThan(call, Expression.Constant(0))
            : Expression.GreaterThan(call, Expression.Constant(0));
    }

    private static bool HasBuiltInOrderingOperator(Type type)
    {
        return type == typeof(byte)
            || type == typeof(sbyte)
            || type == typeof(short)
            || type == typeof(ushort)
            || type == typeof(int)
            || type == typeof(uint)
            || type == typeof(long)
            || type == typeof(ulong)
            || type == typeof(float)
            || type == typeof(double)
            || type == typeof(decimal)
            || type == typeof(DateTime)
            || type == typeof(DateTimeOffset)
            || type == typeof(DateOnly)
            || type == typeof(TimeOnly)
            || type == typeof(TimeSpan);
    }

    private static string EncodeCursor<TPayload>(TPayload payload)
    {
        var json = JsonSerializer.Serialize(payload, CursorJsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static TPayload DecodeCursor<TPayload>(string cursor)
    {
        try
        {
            var base64 = cursor.Replace('-', '+').Replace('_', '/');
            var pad = base64.Length % 4;
            if (pad == 2) base64 += "==";
            else if (pad == 3) base64 += "=";
            else if (pad != 0) throw new ArgumentException("Invalid pagination cursor.", nameof(cursor));

            var bytes = Convert.FromBase64String(base64);
            var payload = JsonSerializer.Deserialize<TPayload>(bytes, CursorJsonOptions);
            return payload ?? throw new ArgumentException("Invalid pagination cursor.", nameof(cursor));
        }
        catch (ArgumentException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ArgumentException("Invalid pagination cursor.", nameof(cursor), ex);
        }
    }

    private static void ValidateIdentifier(string identifier, string paramName)
    {
        if (string.IsNullOrWhiteSpace(identifier) || !SafeIdentifierRegex().IsMatch(identifier))
            throw new ArgumentException($"Invalid SQL identifier '{identifier}'.", paramName);
    }
}
