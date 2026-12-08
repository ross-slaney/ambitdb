using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AmbitDb.EntityFrameworkCore.Tests;

[TestClass]
public sealed class AmbitDbPrincipalAndPoolingTests
{
    private sealed class HeaderPrincipalProvider(IHttpContextAccessor accessor) : IAmbitPrincipalProvider
    {
        public string? GetPrincipalId()
        {
            var header = accessor.HttpContext?.Request.Headers["X-Test-Principal"].ToString();
            return string.IsNullOrWhiteSpace(header) ? null : header.Trim();
        }
    }

    private sealed class StaticScopedProvider : IAmbitPrincipalProvider
    {
        public string? PrincipalId { get; set; }
        public string? GetPrincipalId() => PrincipalId;
    }

    private sealed class CommandCounterInterceptor : DbCommandInterceptor
    {
        public int SetPrincipalCount;
        public int TotalCommands;

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Count(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Count(DbCommand command)
        {
            Interlocked.Increment(ref TotalCommands);
            if (command.CommandText.Contains("ambit.set_principal", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref SetPrincipalCount);
        }
    }

    [TestMethod]
    public async Task AddAmbitDb_WithScopedProvider_ResolvesPerScope()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        var services = new ServiceCollection();
        services.AddAmbitDb<StaticScopedProvider>();
        services.AddDbContext<SdkTestDbContext>((sp, opts) =>
            opts.UseNpgsql(testDb.DelegatePooledConnectionString)
                .UseAmbitDb(sp));

        await using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        using (var scope1 = sp.CreateScope())
        {
            scope1.ServiceProvider.GetRequiredService<IAmbitPrincipalProvider>();
            ((StaticScopedProvider)scope1.ServiceProvider.GetRequiredService<IAmbitPrincipalProvider>()).PrincipalId = "user:alice";
            var db = scope1.ServiceProvider.GetRequiredService<SdkTestDbContext>();
            Assert.AreEqual(5, await db.Checklists.CountAsync());
        }

        using (var scope2 = sp.CreateScope())
        {
            ((StaticScopedProvider)scope2.ServiceProvider.GetRequiredService<IAmbitPrincipalProvider>()).PrincipalId = "user:dave";
            var db = scope2.ServiceProvider.GetRequiredService<SdkTestDbContext>();
            Assert.AreEqual(1, await db.Checklists.CountAsync());
        }
    }

    [TestMethod]
    public async Task AddDbContextPool_WithAmbitPrincipalScope_NestedAndParallel_ZeroBleed()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        var services = new ServiceCollection();
        services.AddAmbitDb();
        services.AddDbContextPool<SdkTestDbContext>((sp, opts) =>
            opts.UseNpgsql(testDb.DelegatePooledConnectionString)
                .UseAmbitDb(sp));

        await using var rootProvider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        // Nested scope overrides and unwinds cleanly
        using (AmbitPrincipalScope.Begin("user:alice"))
        {
            using (var scope = rootProvider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<SdkTestDbContext>();
                Assert.AreEqual(5, await db.Checklists.CountAsync());
            }

            using (AmbitPrincipalScope.Begin("user:dave"))
            {
                using var scope = rootProvider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<SdkTestDbContext>();
                Assert.AreEqual(1, await db.Checklists.CountAsync());
            }

            // Fail-closed null override hides outer principal
            using (AmbitPrincipalScope.Begin(null))
            {
                using var scope = rootProvider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<SdkTestDbContext>();
                var ex = await Assert.ThrowsAsync<Exception>(async () => _ = await db.Checklists.CountAsync());
                Assert.IsTrue(ex.IsAmbitAccessDenied(), $"Expected 42501, got: {ex}");
            }

            // Outer principal restored
            using (var scope = rootProvider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<SdkTestDbContext>();
                Assert.AreEqual(5, await db.Checklists.CountAsync());
            }
        }

        // Parallel pooled contexts across principals
        var expected = new Dictionary<string, int>
        {
            ["user:alice"] = 5,
            ["user:bob"] = 5,
            ["user:carol"] = 5,
            ["user:dave"] = 1
        };
        var principals = expected.Keys.ToArray();

        await Task.WhenAll(Enumerable.Range(0, 32).Select(async i =>
        {
            var principal = principals[i % principals.Length];
            using var _ = AmbitPrincipalScope.Begin(principal);
            using var scope = rootProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SdkTestDbContext>();
            var count = await db.Checklists.CountAsync();
            Assert.AreEqual(expected[principal], count, $"Principal bleed for {principal} at iteration {i}");
        }));
    }

    [TestMethod]
    public async Task AddDbContextPool_WithHttpScopedProvider_AndRequestTransaction_SharesOneTxPerRequest()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();
        var txCounts = new ConcurrentBag<(string Principal, string Xid1, string Xid2, int Count)>();

        using var host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder.UseTestServer();
                webBuilder.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddAmbitDb<HeaderPrincipalProvider>();
                    services.AddDbContextPool<SdkTestDbContext>((sp, opts) =>
                        opts.UseNpgsql(testDb.DelegatePooledConnectionString)
                            .UseAmbitDb(sp));
                });
                webBuilder.Configure(app =>
                {
                    app.UseAmbitExceptionHandling();
                    app.UseAmbitRequestTransaction<SdkTestDbContext>();
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapGet("/multi", async (SdkTestDbContext db, HttpContext ctx) =>
                        {
                            var xid1 = (await db.Database.SqlQueryRaw<string>("SELECT txid_current()::text AS \"Value\"").ToListAsync())[0];
                            var count = await db.Checklists.CountAsync();
                            var xid2 = (await db.Database.SqlQueryRaw<string>("SELECT txid_current()::text AS \"Value\"").ToListAsync())[0];
                            var principal = await db.CurrentPrincipalAsync();
                            txCounts.Add((principal, xid1, xid2, count));
                            return Results.Ok(new { principal, count, sameTx = xid1 == xid2 });
                        });
                    });
                });
            })
            .StartAsync();

        var client = host.GetTestClient();

        await Task.WhenAll(Enumerable.Range(0, 16).Select(async i =>
        {
            var principal = i % 2 == 0 ? "user:alice" : "user:dave";
            using var req = new HttpRequestMessage(HttpMethod.Get, "/multi");
            req.Headers.Add("X-Test-Principal", principal);
            var resp = await client.SendAsync(req);
            resp.EnsureSuccessStatusCode();
        }));

        Assert.AreEqual(16, txCounts.Count);
        foreach (var entry in txCounts)
        {
            Assert.AreEqual(entry.Xid1, entry.Xid2, "Expected all queries in HTTP request to share one transaction.");
            var expectedCount = entry.Principal == "user:alice" ? 5 : 1;
            Assert.AreEqual(expectedCount, entry.Count);
        }
    }

    [TestMethod]
    public async Task BeginAmbitTransactionAsync_AndExecuteInAmbitTransactionAsync_WorkWithRetryOnFailure()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        var options = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString, npgsql => npgsql.EnableRetryOnFailure(maxRetryCount: 3))
            .UseAmbitDb(() => "user:alice")
            .Options;

        await using var db = new SdkTestDbContext(options);

        var (xid1, xid2, count) = await db.ExecuteInAmbitTransactionAsync(async ct =>
        {
            var a = (await db.Database.SqlQueryRaw<string>("SELECT txid_current()::text AS \"Value\"").ToListAsync(ct))[0];
            var c = await db.Checklists.CountAsync(ct);
            var b = (await db.Database.SqlQueryRaw<string>("SELECT txid_current()::text AS \"Value\"").ToListAsync(ct))[0];
            return (a, b, c);
        });

        Assert.AreEqual(xid1, xid2);
        Assert.AreEqual(5, count);

        // Also test BeginAmbitTransactionAsync directly without retry strategy
        var plainOptions = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => "user:dave")
            .Options;
        await using var plainDb = new SdkTestDbContext(plainOptions);
        await using var tx = await plainDb.BeginAmbitTransactionAsync();
        var t1 = (await plainDb.Database.SqlQueryRaw<string>("SELECT txid_current()::text AS \"Value\"").ToListAsync())[0];
        var daveCount = await plainDb.Checklists.CountAsync();
        var t2 = (await plainDb.Database.SqlQueryRaw<string>("SELECT txid_current()::text AS \"Value\"").ToListAsync())[0];
        await tx.CommitAsync();

        Assert.AreEqual(t1, t2);
        Assert.AreEqual(1, daveCount);
    }
}
