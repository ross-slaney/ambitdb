using System.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace AmbitDb.EntityFrameworkCore;

internal sealed class DelegateAmbitPrincipalProvider(Func<IServiceProvider, string?> factory, IServiceProvider sp)
    : IAmbitPrincipalProvider
{
    public string? GetPrincipalId() => factory(sp);
}

public static class AmbitDbOptionsExtensions
{
    /// <summary>
    /// Configures AmbitDB in Track 1 stateless backend mode (zero <c>ambit.set_principal</c> overhead on normal
    /// pooled connections, automatic <see cref="AmbitDbFunctions"/> LINQ translation, and same-transaction
    /// flushing of staged catalog operations during <c>SaveChanges</c> / <c>SaveChangesAsync</c>).
    /// Also honors ambient <see cref="AmbitPrincipalScope"/> overrides if explicitly entered.
    /// </summary>
    public static DbContextOptionsBuilder UseAmbitDb(
        this DbContextOptionsBuilder optionsBuilder,
        Action<AmbitDbOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        var options = new AmbitDbOptions();
        configure?.Invoke(options);

        return ConfigureAmbitInterceptors(optionsBuilder, getPrincipalId: null, options);
    }

    /// <summary>
    /// Configures AmbitDB in Track 1 stateless backend mode on <typeparamref name="TContext"/>.
    /// </summary>
    public static DbContextOptionsBuilder<TContext> UseAmbitDb<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        Action<AmbitDbOptions>? configure = null)
        where TContext : DbContext
    {
        ((DbContextOptionsBuilder)optionsBuilder).UseAmbitDb(configure);
        return optionsBuilder;
    }

    public static DbContextOptionsBuilder UseAmbitDb(
        this DbContextOptionsBuilder optionsBuilder,
        Func<string?> getPrincipalId)
    {
        return optionsBuilder.UseAmbitDb(getPrincipalId, configure: null);
    }

    public static DbContextOptionsBuilder UseAmbitDb(
        this DbContextOptionsBuilder optionsBuilder,
        Func<string?> getPrincipalId,
        Action<AmbitDbOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentNullException.ThrowIfNull(getPrincipalId);

        var options = new AmbitDbOptions();
        configure?.Invoke(options);

        return ConfigureAmbitInterceptors(optionsBuilder, getPrincipalId, options);
    }

    public static DbContextOptionsBuilder<TContext> UseAmbitDb<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        Func<string?> getPrincipalId)
        where TContext : DbContext
    {
        ((DbContextOptionsBuilder)optionsBuilder).UseAmbitDb(getPrincipalId);
        return optionsBuilder;
    }

    public static DbContextOptionsBuilder<TContext> UseAmbitDb<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        Func<string?> getPrincipalId,
        Action<AmbitDbOptions>? configure)
        where TContext : DbContext
    {
        ((DbContextOptionsBuilder)optionsBuilder).UseAmbitDb(getPrincipalId, configure);
        return optionsBuilder;
    }

    /// <summary>
    /// Configures AmbitDB principal binding using <see cref="IAmbitPrincipalProvider"/> resolved from DI.
    /// Safe for both <c>AddDbContext</c> and <c>AddDbContextPool</c> (resolves per-request providers via
    /// <see cref="IHttpContextAccessor"/> and supports <see cref="AmbitPrincipalScope"/> overrides).
    /// </summary>
    public static DbContextOptionsBuilder UseAmbitDb(
        this DbContextOptionsBuilder optionsBuilder,
        IServiceProvider serviceProvider,
        Action<AmbitDbOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentNullException.ThrowIfNull(serviceProvider);

        var configured = serviceProvider.GetService<IOptions<AmbitDbOptions>>()?.Value;
        var options = configured is null
            ? new AmbitDbOptions()
            : new AmbitDbOptions
            {
                ReadOnlyOptimization = configured.ReadOnlyOptimization,
                RequirePrincipal = configured.RequirePrincipal,
                DisableConnectionResetOnClose = configured.DisableConnectionResetOnClose
            };
        configure?.Invoke(options);

        var httpContextAccessor = serviceProvider.GetService<IHttpContextAccessor>();
        IAmbitPrincipalProvider? directProvider = null;
        try
        {
            directProvider = serviceProvider.GetService<IAmbitPrincipalProvider>();
        }
        catch (InvalidOperationException)
        {
            // When called from AddDbContextPool with ValidateScopes enabled, serviceProvider is the root
            // provider while IAmbitPrincipalProvider may be scoped. Per-request resolution happens via
            // IHttpContextAccessor.HttpContext.RequestServices (or AmbitPrincipalScope).
        }

        Func<string?> principalResolver = () =>
        {
            var requestProvider = httpContextAccessor?.HttpContext?.RequestServices
                .GetService<IAmbitPrincipalProvider>();
            if (requestProvider is not null)
                return requestProvider.GetPrincipalId();

            return directProvider?.GetPrincipalId();
        };

        return ConfigureAmbitInterceptors(optionsBuilder, principalResolver, options);
    }

    public static DbContextOptionsBuilder<TContext> UseAmbitDb<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        IServiceProvider serviceProvider,
        Action<AmbitDbOptions>? configure = null)
        where TContext : DbContext
    {
        ((DbContextOptionsBuilder)optionsBuilder).UseAmbitDb(serviceProvider, configure);
        return optionsBuilder;
    }

    private static DbContextOptionsBuilder ConfigureAmbitInterceptors(
        DbContextOptionsBuilder optionsBuilder,
        Func<string?>? getPrincipalId,
        AmbitDbOptions options)
    {
        if (options.DisableConnectionResetOnClose)
            NormalizeNpgsqlConnectionString(optionsBuilder);

        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder)
            .AddOrUpdateExtension(AmbitDbFunctionsOptionsExtension.Instance);

        var binder = new AmbitPrincipalBinder(getPrincipalId, options);
        return optionsBuilder.AddInterceptors(
            AmbitSaveChangesInterceptor.Instance,
            new AmbitDbCommandInterceptor(binder),
            new AmbitDbTransactionInterceptor(binder));
    }

    private static void NormalizeNpgsqlConnectionString(DbContextOptionsBuilder optionsBuilder)
    {
        var relationalExt = optionsBuilder.Options.Extensions
            .OfType<RelationalOptionsExtension>()
            .FirstOrDefault();

        if (relationalExt is null || string.IsNullOrWhiteSpace(relationalExt.ConnectionString))
            return;

        var normalized = AmbitDbConnectionString.NormalizeForDelegate(relationalExt.ConnectionString);
        if (!string.Equals(normalized, relationalExt.ConnectionString, StringComparison.Ordinal))
        {
            ((IDbContextOptionsBuilderInfrastructure)optionsBuilder)
                .AddOrUpdateExtension(relationalExt.WithConnectionString(normalized));
        }
    }
}

public static class AmbitDbServiceCollectionExtensions
{
    /// <summary>
    /// Registers core AmbitDB services (<see cref="IHttpContextAccessor"/> and <see cref="AmbitDbOptions"/>).
    /// </summary>
    public static IServiceCollection AddAmbitDb(
        this IServiceCollection services,
        Action<AmbitDbOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddHttpContextAccessor();
        if (configure is not null)
            services.Configure(configure);
        else
            services.AddOptions<AmbitDbOptions>();

        return services;
    }

    /// <summary>
    /// Registers core AmbitDB services and a scoped <see cref="IAmbitPrincipalProvider"/> implementation.
    /// </summary>
    public static IServiceCollection AddAmbitDb<TPrincipalProvider>(
        this IServiceCollection services,
        Action<AmbitDbOptions>? configure = null)
        where TPrincipalProvider : class, IAmbitPrincipalProvider
    {
        services.AddAmbitDb(configure);
        services.Replace(ServiceDescriptor.Scoped<IAmbitPrincipalProvider, TPrincipalProvider>());
        return services;
    }

    /// <summary>
    /// Registers core AmbitDB services and a scoped delegate-based <see cref="IAmbitPrincipalProvider"/>.
    /// </summary>
    public static IServiceCollection AddAmbitDb(
        this IServiceCollection services,
        Func<IServiceProvider, string?> principalFactory,
        Action<AmbitDbOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(principalFactory);

        services.AddAmbitDb(configure);
        services.Replace(ServiceDescriptor.Scoped<IAmbitPrincipalProvider>(
            sp => new DelegateAmbitPrincipalProvider(principalFactory, sp)));
        return services;
    }

    /// <summary>
    /// Registers a singleton <see cref="IAmbitAdminClient"/> backed by a dedicated admin connection pool
    /// (separate from the fail-closed delegate pool used by <see cref="DbContext"/>).
    /// </summary>
    public static IServiceCollection AddAmbitAdminClient(
        this IServiceCollection services,
        string adminConnectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(adminConnectionString);

        services.TryAddSingleton<IAmbitAdminClient>(_ => new AmbitAdminClient(adminConnectionString));
        return services;
    }

    /// <summary>
    /// Registers a singleton <see cref="IAmbitAdminClient"/> backed by an externally managed admin
    /// <see cref="NpgsqlDataSource"/>.
    /// </summary>
    public static IServiceCollection AddAmbitAdminClient(
        this IServiceCollection services,
        NpgsqlDataSource adminDataSource)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(adminDataSource);

        services.TryAddSingleton<IAmbitAdminClient>(_ => new AmbitAdminClient(adminDataSource, ownsDataSource: false));
        return services;
    }

    /// <summary>
    /// Registers a singleton <see cref="IAmbitAdminClient"/> using a factory for the admin <see cref="NpgsqlDataSource"/>.
    /// </summary>
    public static IServiceCollection AddAmbitAdminClient(
        this IServiceCollection services,
        Func<IServiceProvider, NpgsqlDataSource> adminDataSourceFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(adminDataSourceFactory);

        services.TryAddSingleton<IAmbitAdminClient>(sp => new AmbitAdminClient(adminDataSourceFactory(sp), ownsDataSource: false));
        return services;
    }
}

public static class AmbitApplicationBuilderExtensions
{
    /// <summary>
    /// Opens one database transaction per HTTP request on <typeparamref name="TDbContext"/> so all queries and
    /// commands in the request share a single <c>BEGIN</c>, a single <c>ambit.set_principal()</c>, and a single
    /// <c>COMMIT</c>/<c>ROLLBACK</c>.
    /// </summary>
    public static IApplicationBuilder UseAmbitRequestTransaction<TDbContext>(
        this IApplicationBuilder app,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(app);

        return app.Use(async (context, next) =>
        {
            var db = context.RequestServices.GetService<TDbContext>();
            if (db is null || db.Database.CurrentTransaction is not null)
            {
                await next().ConfigureAwait(false);
                return;
            }

            // Only pre-open a transaction when a principal is resolvable (or scope active);
            // otherwise let the endpoint/interceptor handle anonymous/fail-closed behavior.
            var hasPrincipal = AmbitPrincipalScope.HasCurrent
                ? AmbitPrincipalScope.Current is not null
                : !string.IsNullOrWhiteSpace(
                    context.RequestServices.GetService<IAmbitPrincipalProvider>()?.GetPrincipalId());

            if (!hasPrincipal)
            {
                await next().ConfigureAwait(false);
                return;
            }

            await using var tx = await db.Database
                .BeginTransactionAsync(isolationLevel, context.RequestAborted)
                .ConfigureAwait(false);
            try
            {
                await next().ConfigureAwait(false);

                if (context.Response.StatusCode >= 400 || context.RequestAborted.IsCancellationRequested)
                {
                    await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await tx.CommitAsync(context.RequestAborted).ConfigureAwait(false);
                }
            }
            catch
            {
                try
                {
                    await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Transaction may already be aborted by PostgreSQL.
                }
                throw;
            }
        });
    }
}
