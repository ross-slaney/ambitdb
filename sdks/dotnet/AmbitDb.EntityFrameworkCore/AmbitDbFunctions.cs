using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.Extensions.DependencyInjection;

namespace AmbitDb.EntityFrameworkCore;

/// <summary>
/// EF Core database function mappings for <c>pg_ambit</c> SQL functions.
/// Automatically translated whenever <c>UseAmbitDb(...)</c>, <c>AddAmbitCatalog()</c>, <c>HasAmbitResource(...)</c>,
/// or <see cref="AmbitDbModelBuilderExtensions.UseAmbitDbFunctions"/> is used.
/// </summary>
public static class AmbitDbFunctions
{
    internal static readonly MethodInfo VisibleSingleMethod =
        typeof(AmbitDbFunctions).GetMethod(nameof(Visible), [typeof(string), typeof(string), typeof(string)])!;

    internal static readonly MethodInfo VisibleArrayMethod =
        typeof(AmbitDbFunctions).GetMethod(nameof(Visible), [typeof(string), typeof(string[]), typeof(string)])!;

    internal static readonly MethodInfo AllowsMethod =
        typeof(AmbitDbFunctions).GetMethod(nameof(Allows), [typeof(string), typeof(string), typeof(string)])!;

    internal static readonly MethodInfo AccessibleMethod =
        typeof(AmbitDbFunctions).GetMethod(nameof(Accessible), [typeof(string), typeof(string)])!;

    internal static readonly MethodInfo CanMethod =
        typeof(AmbitDbFunctions).GetMethod(nameof(Can), [typeof(string), typeof(string)])!;

    /// <summary>
    /// Translates to <c>ambit.visible(resource_id, principal_id, permission)</c> in PostgreSQL SQL (Track 1 stateless).
    /// Resolves <paramref name="principalId"/> and all active group memberships in C and accelerates sorted
    /// <c>ORDER BY ... LIMIT</c> queries via <c>AmbitSubtreeIndexScan</c>.
    /// </summary>
    public static bool Visible(string? resourceId, string principalId, string permission)
        => throw new NotSupportedException("AmbitDbFunctions.Visible is only supported inside EF Core LINQ queries translated to PostgreSQL.");

    /// <summary>
    /// Translates to <c>ambit.visible(resource_id, principal_ids, permission)</c> in PostgreSQL SQL (Track 1 stateless).
    /// </summary>
    public static bool Visible(string? resourceId, string[] principalIds, string permission)
        => throw new NotSupportedException("AmbitDbFunctions.Visible is only supported inside EF Core LINQ queries translated to PostgreSQL.");

    /// <summary>
    /// Translates to <c>ambit.allows(principal_id, permission, resource_id)</c> in PostgreSQL SQL (Track 1 stateless).
    /// </summary>
    public static bool Allows(string principalId, string permission, string? resourceId)
        => throw new NotSupportedException("AmbitDbFunctions.Allows is only supported inside EF Core LINQ queries translated to PostgreSQL.");

    /// <summary>
    /// Translates to <c>ambit.accessible(resource_id, permission_id)</c> in PostgreSQL SQL (Track 2 connection-bound).
    /// Evaluates whether the active transaction principal holds <paramref name="permissionId"/>
    /// on <paramref name="resourceId"/> (or any active ancestor).
    /// </summary>
    public static bool Accessible(string? resourceId, string permissionId)
        => throw new NotSupportedException("AmbitDbFunctions.Accessible is only supported inside EF Core LINQ queries translated to PostgreSQL.");

    /// <summary>
    /// Translates to <c>ambit.can(permission_key, resource_id)</c> in PostgreSQL SQL (Track 2 connection-bound).
    /// </summary>
    public static bool Can(string permissionKey, string? resourceId)
        => throw new NotSupportedException("AmbitDbFunctions.Can is only supported inside EF Core LINQ queries translated to PostgreSQL.");
}

public static class AmbitDbModelBuilderExtensions
{
    /// <summary>
    /// Registers <see cref="AmbitDbFunctions"/> (<c>ambit.visible</c>, <c>ambit.allows</c>, <c>ambit.accessible</c>,
    /// and <c>ambit.can</c>) on <paramref name="modelBuilder"/> so EF Core LINQ queries can invoke them directly in SQL.
    /// </summary>
    public static ModelBuilder UseAmbitDbFunctions(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        EnsureAmbitDbFunctionsRegistered(modelBuilder.Model);
        return modelBuilder;
    }

    internal static void EnsureAmbitDbFunctionsRegistered(IMutableModel model)
    {
        RegisterIfMissing(model, AmbitDbFunctions.VisibleSingleMethod, "visible");
        RegisterIfMissing(model, AmbitDbFunctions.VisibleArrayMethod, "visible");
        RegisterIfMissing(model, AmbitDbFunctions.AllowsMethod, "allows");
        RegisterIfMissing(model, AmbitDbFunctions.AccessibleMethod, "accessible");
        RegisterIfMissing(model, AmbitDbFunctions.CanMethod, "can");
    }

    private static void RegisterIfMissing(IMutableModel model, MethodInfo method, string sqlName)
    {
        if (model.FindDbFunction(method) is not null)
            return;

        var fn = model.AddDbFunction(method);
        fn.Schema = "ambit";
        fn.Name = sqlName;
    }
}

internal sealed class AmbitMethodCallTranslator(ISqlExpressionFactory sqlExpressionFactory) : IMethodCallTranslator
{
    public SqlExpression? Translate(
        SqlExpression? instance,
        MethodInfo method,
        IReadOnlyList<SqlExpression> arguments,
        IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        if (method.DeclaringType != typeof(AmbitDbFunctions))
            return null;

        var sqlName = method.Name switch
        {
            nameof(AmbitDbFunctions.Visible) => "visible",
            nameof(AmbitDbFunctions.Allows) => "allows",
            nameof(AmbitDbFunctions.Accessible) => "accessible",
            nameof(AmbitDbFunctions.Can) => "can",
            _ => null
        };

        if (sqlName is null)
            return null;

        var propagateNullability = new bool[arguments.Count];
        return sqlExpressionFactory.Function(
            schema: "ambit",
            name: sqlName,
            arguments: arguments,
            nullable: false,
            argumentsPropagateNullability: propagateNullability,
            returnType: typeof(bool));
    }
}

internal sealed class AmbitMethodCallTranslatorPlugin(ISqlExpressionFactory sqlExpressionFactory)
    : IMethodCallTranslatorPlugin
{
    public IEnumerable<IMethodCallTranslator> Translators { get; } =
        [new AmbitMethodCallTranslator(sqlExpressionFactory)];
}

internal sealed class AmbitDbFunctionsOptionsExtension : IDbContextOptionsExtension
{
    public static readonly AmbitDbFunctionsOptionsExtension Instance = new();

    private DbContextOptionsExtensionInfo? _info;

    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services)
    {
        new EntityFrameworkRelationalServicesBuilder(services)
            .TryAdd<IMethodCallTranslatorPlugin, AmbitMethodCallTranslatorPlugin>();
    }

    public void Validate(IDbContextOptions options)
    {
    }

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension)
        : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;
        public override string LogFragment => "using AmbitDB ";
        public override int GetServiceProviderHashCode() => 0;
        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other)
            => other is ExtensionInfo;
        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
            => debugInfo["AmbitDb:Functions"] = "1";
    }
}
