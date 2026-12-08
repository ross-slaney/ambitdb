using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;
using NpgsqlTypes;

namespace AmbitDb.EntityFrameworkCore.Tests;

[TestClass]
public sealed class AmbitDbRegressionTests
{
    [TestMethod]
    public async Task SelectAmbitRun_DoesNotFailWithReadOnlyTransactionError25006()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        var options = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegateConnectionString)
            .UseAmbitDb(() => "user:alice")
            .Options;

        await using var db = new SdkTestDbContext(options);
        var checklist = await db.Checklists.SingleAsync(c => c.Id == 1);
        Assert.IsNotNull(checklist.ResourceId);

        var pAction = new NpgsqlParameter("p_action", NpgsqlDbType.Text) { Value = "checklists.finish" };
        var pPayload = new NpgsqlParameter("p_payload", NpgsqlDbType.Jsonb)
        {
            Value = $"{{\"resource_id\":\"{checklist.ResourceId}\"}}"
        };

        var json = await db.Database
            .SqlQueryRaw<string>("SELECT ambit.run(@p_action, @p_payload)::text AS \"Value\"", pAction, pPayload)
            .ToListAsync();

        Assert.AreEqual(1, json.Count);
        StringAssert.Contains(json[0], "\"finished\"");
    }

    [TestMethod]
    public async Task PrincipalChangedMidTransaction_ThrowsInvalidOperationException()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        string? currentPrincipal = "user:alice";
        var options = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegateConnectionString)
            .UseAmbitDb(() => currentPrincipal)
            .Options;

        await using var db = new SdkTestDbContext(options);
        await using var tx = await db.Database.BeginTransactionAsync();

        var aliceCount = await db.Checklists.CountAsync();
        Assert.AreEqual(5, aliceCount);

        currentPrincipal = "user:dave";
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
        {
            _ = await db.Checklists.CountAsync();
        });
    }

    [TestMethod]
    public async Task PrincipalClearedMidTransaction_ThrowsInvalidOperationException()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        string? currentPrincipal = "user:alice";
        var options = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegateConnectionString)
            .UseAmbitDb(() => currentPrincipal)
            .Options;

        await using var db = new SdkTestDbContext(options);
        await using var tx = await db.Database.BeginTransactionAsync();

        var aliceCount = await db.Checklists.CountAsync();
        Assert.AreEqual(5, aliceCount);

        currentPrincipal = null;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
        {
            _ = await db.Checklists.CountAsync();
        });
    }

    [TestMethod]
    public async Task PooledDelegateConnection_ReusedAcrossQueries_DoesNotFailOnDiscardAll()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        var options = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => "user:alice")
            .Options;

        for (var i = 0; i < 5; i++)
        {
            await using var db = new SdkTestDbContext(options);
            var count = await db.Checklists.CountAsync();
            Assert.AreEqual(5, count);
        }
    }
}
