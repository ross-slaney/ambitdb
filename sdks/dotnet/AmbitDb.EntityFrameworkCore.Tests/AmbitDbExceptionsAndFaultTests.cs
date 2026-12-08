using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;

namespace AmbitDb.EntityFrameworkCore.Tests;

[TestClass]
public sealed class AmbitDbExceptionsAndFaultTests
{
    [TestMethod]
    public async Task NullPrincipal_FailsClosed_AndRequirePrincipalThrowsImmediately()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        // Default: delegate role fails closed in Postgres with 42501
        var defaultOptions = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => null)
            .Options;

        await using (var db = new SdkTestDbContext(defaultOptions))
        {
            var ex = await Assert.ThrowsAsync<Exception>(async () => _ = await db.Checklists.ToListAsync());
            Assert.IsTrue(ex.IsAmbitAccessDenied(), $"Expected 42501, got: {ex}");
        }

        // RequirePrincipal = true: throws InvalidOperationException before hitting Postgres
        var strictOptions = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => null, opt => opt.RequirePrincipal = true)
            .Options;

        await using (var db = new SdkTestDbContext(strictOptions))
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                _ = await db.Checklists.ToListAsync());
        }
    }

    [TestMethod]
    public async Task DataReaderFault_RollsBackOwnedTransactionAndKeepsPooledConnectionHealthy()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        // Force a 1-connection pool so any leaked/aborted transaction would immediately poison the next query!
        var singleConnPoolStr = $"{testDb.DelegatePooledConnectionString};Maximum Pool Size=1";

        var options = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(singleConnPoolStr)
            .UseAmbitDb(() => "user:alice")
            .Options;

        // 1. Mid-stream Postgres error inside DataReader on a write-with-RETURNING command
        await using (var db = new SdkTestDbContext(options))
        {
            await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                _ = await db.Database
                    .SqlQueryRaw<long>(
                        "UPDATE app.checklists SET title = 'ShouldRollback' RETURNING id / (CASE WHEN id = 2 THEN 0 ELSE 1 END) AS \"Value\"")
                    .ToListAsync();
            });
        }

        // Verify the faulted write-with-RETURNING was completely rolled back!
        await using (var db = new SdkTestDbContext(options))
        {
            var row1 = await db.Checklists.AsNoTracking().SingleAsync(c => c.Id == 1);
            Assert.AreEqual("Deploy API", row1.Title);
        }

        // 2. Caller throws mid-enumeration of an active DataReader (forces early reader disposal)
        await using (var db = new SdkTestDbContext(options))
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            {
                await foreach (var item in db.Checklists.OrderBy(c => c.Id).AsAsyncEnumerable())
                {
                    if (item.Id == 1)
                        throw new InvalidOperationException("Simulated consumer failure mid-stream.");
                }
            });
        }

        // 3. The single pooled connection must be clean and immediately usable for a normal query!
        await using (var db = new SdkTestDbContext(options))
        {
            var count = await db.Checklists.CountAsync();
            Assert.AreEqual(5, count);
        }
    }

    [TestMethod]
    public async Task ExceptionExtensions_DetectAccessDeniedAndExtractPermissionFromWrappedExceptions()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        var carolOptions = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => "user:carol")
            .Options;

        await using var carolDb = new SdkTestDbContext(carolOptions);

        // 1. DbUpdateException wrapping PostgresException on UPDATE (lacks checklists.edit)
        var checklist = await carolDb.Checklists.SingleAsync(c => c.Id == 1);
        checklist.Title = "Unauthorized Edit";
        var updateEx = await Assert.ThrowsExactlyAsync<DbUpdateException>(async () =>
            await carolDb.SaveChangesAsync());
        Assert.IsTrue(updateEx.IsAmbitAccessDenied());
        Assert.IsTrue(updateEx.TryGetDeniedPermission(out var editPerm));
        Assert.AreEqual("checklists.edit", editPerm);

        // Detach before next check
        carolDb.ChangeTracker.Clear();

        // 2. Direct DELETE denied (lacks checklists.delete)
        var deleteEx = await Assert.ThrowsAsync<PostgresException>(async () =>
            await carolDb.Checklists.Where(c => c.Id == 1).ExecuteDeleteAsync());
        Assert.IsTrue(deleteEx.IsAmbitAccessDenied());
        Assert.IsTrue(deleteEx.TryGetDeniedPermission(out var delPerm));
        Assert.AreEqual("checklists.delete", delPerm);

        // 3. AggregateException wrapping
        var agg = new AggregateException(updateEx);
        Assert.IsTrue(agg.IsAmbitAccessDenied());
        Assert.IsTrue(agg.TryGetDeniedPermission(out var aggPerm));
        Assert.AreEqual("checklists.edit", aggPerm);

        // 4. Non-permission 42501 (direct update of action_only column 'status' by Alice who IS owner)
        var aliceOptions = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => "user:alice")
            .Options;
        await using var aliceDb = new SdkTestDbContext(aliceOptions);
        var actionOnlyEx = await Assert.ThrowsAsync<PostgresException>(async () =>
            await aliceDb.Checklists.Where(c => c.Id == 1)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "finished")));
        Assert.IsTrue(actionOnlyEx.IsAmbitAccessDenied());
        Assert.IsFalse(actionOnlyEx.TryGetDeniedPermission(out var noPerm));
        Assert.IsNull(noPerm);
    }

    [TestMethod]
    public async Task UseAmbitExceptionHandling_Returns403WithoutLeakingRawPostgresMessageText()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        using var host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder.UseTestServer();
                webBuilder.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddAmbitDb();
                    services.AddDbContext<SdkTestDbContext>((sp, opts) =>
                        opts.UseNpgsql(testDb.DelegatePooledConnectionString)
                            .UseAmbitDb(() => "user:carol"));
                });
                webBuilder.Configure(app =>
                {
                    app.UseAmbitExceptionHandling();
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapDelete("/checklists/{id:long}", async (long id, SdkTestDbContext db) =>
                        {
                            await db.Checklists.Where(c => c.Id == id).ExecuteDeleteAsync();
                            return Results.NoContent();
                        });
                    });
                });
            })
            .StartAsync();

        var client = host.GetTestClient();
        var resp = await client.DeleteAsync("/checklists/1");
        Assert.AreEqual(HttpStatusCode.Forbidden, resp.StatusCode);

        var body = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.AreEqual("permission_denied", doc.RootElement.GetProperty("error").GetString());
        Assert.AreEqual("42501", doc.RootElement.GetProperty("sqlstate").GetString());
        Assert.AreEqual(AmbitHttpResults.DefaultForbiddenMessage, doc.RootElement.GetProperty("message").GetString());

        // Must NEVER leak internal principal IDs, table names, or pg_ambit internal messages
        Assert.IsFalse(body.Contains("user:carol", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(body.Contains("checklists.delete", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(body.Contains("ambit:", StringComparison.OrdinalIgnoreCase));
    }
}
