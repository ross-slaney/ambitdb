using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AmbitDb.EntityFrameworkCore.Tests;

[TestClass]
public sealed class AmbitDbRuntimeAndActionsTests
{
    private sealed record ChecklistActionResult(bool Ok, long Id, string Status);

    private sealed record ShareActionResult(bool Ok, string GrantId, string SubjectId, string RoleId, string ResourceId);

    private sealed class QueryCountingInterceptor : DbCommandInterceptor
    {
        public int ExecutedSelectCount;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("ambit.can", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref ExecutedSelectCount);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [TestMethod]
    public void IsReadOnlySql_CorrectlyClassifiesPureReadsAndRejectsMutatingOrLockingQueries()
    {
        // Pure reads -> true
        Assert.IsTrue(AmbitDbCommandInterceptor.IsReadOnlySql("SELECT id, title FROM app.checklists"));
        Assert.IsTrue(AmbitDbCommandInterceptor.IsReadOnlySql("  \n\t SELECT id FROM app.checklists;"));
        Assert.IsTrue(AmbitDbCommandInterceptor.IsReadOnlySql("-- leading comment\nSELECT id FROM app.checklists"));
        Assert.IsTrue(AmbitDbCommandInterceptor.IsReadOnlySql("/* block comment */ SELECT id FROM app.checklists"));
        Assert.IsTrue(AmbitDbCommandInterceptor.IsReadOnlySql("/* outer /* nested */ comment */ \n -- line\n\tSELECT ambit.can('a', 'b')"));
        Assert.IsTrue(AmbitDbCommandInterceptor.IsReadOnlySql("SELECT ambit.accessible('ws:alpha', 'workspaces.read')"));
        Assert.IsTrue(AmbitDbCommandInterceptor.IsReadOnlySql("WITH cte AS (SELECT id FROM app.checklists) SELECT * FROM cte"));

        // Mutating functions / locking / DML / multi-statement -> false
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql("SELECT ambit.run('checklists.finish', '{}'::jsonb)"));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql("/* comment */ SELECT ambit.run('x', '{}'::jsonb)"));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql("-- comment\n\tSELECT\n\tambit.run('x', '{}'::jsonb)"));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql("SELECT \"ambit\".\"run\"('x', '{}'::jsonb)"));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql("SELECT ambit.action_grant('r', 'u', 'viewer')"));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql("SELECT ambit.action_revoke('r', 'u', 'viewer')"));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql("SELECT nextval('app.checklists_id_seq')"));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql("SELECT setval('app.checklists_id_seq', 10)"));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql("SELECT * FROM app.checklists FOR UPDATE"));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql("SELECT * FROM app.checklists FOR\n\tNO KEY UPDATE"));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql("SELECT * FROM app.checklists FOR SHARE"));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql("SELECT * FROM app.checklists FOR KEY SHARE"));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql("WITH u AS (UPDATE app.checklists SET title = 'x' RETURNING *) SELECT * FROM u"));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql("SELECT 1; DELETE FROM app.checklists"));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql("/* unclosed comment SELECT 1"));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql("UPDATE app.checklists SET title = 'x'"));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql(""));
        Assert.IsFalse(AmbitDbCommandInterceptor.IsReadOnlySql(null));
    }

    [TestMethod]
    public async Task RunActionAsync_ExecutesFinishReopenAndShare_AndEnforcesPermissions()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        var bobOptions = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => "user:bob")
            .Options;

        var aliceOptions = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => "user:alice")
            .Options;

        var daveOptions = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => "user:dave")
            .Options;

        string checklistResId;
        await using (var bobDb = new SdkTestDbContext(bobOptions))
        {
            var chk = await bobDb.Checklists.SingleAsync(c => c.Id == 1);
            checklistResId = chk.ResourceId!;

            // Bob (editor) CAN finish checklist via RunActionAsync<T>
            var finishRes = await bobDb.RunActionAsync<ChecklistActionResult>(
                "checklists.finish",
                new { resource_id = checklistResId });
            Assert.IsNotNull(finishRes);
            Assert.IsTrue(finishRes.Ok);
            Assert.AreEqual(1, finishRes.Id);
            Assert.AreEqual("finished", finishRes.Status);

            // Confirm persisted in DB
            var reloaded = await bobDb.Checklists.AsNoTracking().SingleAsync(c => c.Id == 1);
            Assert.AreEqual("finished", reloaded.Status);

            // Bob (editor) CANNOT reopen (lacks checklists.reopen) -> 42501
            var ex = await Assert.ThrowsAsync<Exception>(async () =>
                await bobDb.RunActionAsync<ChecklistActionResult>(
                    "checklists.reopen",
                    new { resource_id = checklistResId }));
            Assert.IsTrue(ex.IsAmbitAccessDenied());
            Assert.IsTrue(ex.TryGetDeniedPermission(out var deniedPerm));
            Assert.AreEqual("checklists.reopen", deniedPerm);
        }

        // Alice (owner) CAN reopen and CAN share with Dave via action_grant
        await using (var aliceDb = new SdkTestDbContext(aliceOptions))
        {
            var reopenRes = await aliceDb.RunActionAsync<ChecklistActionResult>(
                "checklists.reopen",
                new { resource_id = checklistResId });
            Assert.IsNotNull(reopenRes);
            Assert.AreEqual("open", reopenRes.Status);

            var shareJson = await aliceDb.RunActionAsync(
                "checklists.share",
                new
                {
                    resource_id = checklistResId,
                    target_principal = "user:dave",
                    role_key = "viewer"
                });
            Assert.IsTrue(shareJson.GetProperty("ok").GetBoolean());
            Assert.AreEqual("user:dave", shareJson.GetProperty("subject_id").GetString());
            Assert.AreEqual("viewer", shareJson.GetProperty("role_id").GetString());
        }

        // Dave now sees checklist #1 in addition to his own checklist #6
        await using (var daveDb = new SdkTestDbContext(daveOptions))
        {
            var ids = await daveDb.Checklists.OrderBy(c => c.Id).Select(c => c.Id).ToListAsync();
            CollectionAssert.AreEqual(new long[] { 1, 6 }, ids);
        }
    }

    [TestMethod]
    public async Task CanAsync_AccessibleAsync_AndCanBatchAsync_SingleQueryAndAntiProbing()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        var counter = new QueryCountingInterceptor();
        var bobOptions = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .AddInterceptors(counter)
            .UseAmbitDb(() => "user:bob")
            .Options;

        await using var bobDb = new SdkTestDbContext(bobOptions);

        // CurrentPrincipalAsync
        Assert.AreEqual("user:bob", await bobDb.CurrentPrincipalAsync());

        // CanAsync
        Assert.IsTrue(await bobDb.CanAsync("checklists.edit", "ws:alpha"));
        Assert.IsTrue(await bobDb.CanAsync("checklists.finish", "ws:alpha"));
        Assert.IsFalse(await bobDb.CanAsync("checklists.delete", "ws:alpha"));
        Assert.IsFalse(await bobDb.CanAsync("checklists.read", "ws:beta"));

        // AccessibleAsync (verifies parameter order permissionKey, resourceId -> SQL ambit.accessible(resourceId, permissionKey))
        Assert.IsTrue(await bobDb.AccessibleAsync("checklists.read", "ws:alpha"));
        Assert.IsFalse(await bobDb.AccessibleAsync("checklists.read", "ws:beta"));

        // CanBatchAsync: 6 permissions x 3 resources in ONE single SQL query
        var checklists = await bobDb.Checklists.OrderBy(c => c.Id).Take(2).ToListAsync();
        var resources = new[] { checklists[0].ResourceId!, checklists[1].ResourceId!, "ws:beta" };
        var perms = new[]
        {
            "checklists.read",
            "checklists.edit",
            "checklists.delete",
            "checklists.finish",
            "checklists.reopen",
            "checklists.share"
        };

        Interlocked.Exchange(ref counter.ExecutedSelectCount, 0);
        var matrix = await bobDb.CanBatchAsync(perms, resources);

        Assert.AreEqual(1, counter.ExecutedSelectCount, "CanBatchAsync must evaluate the full matrix in ONE SQL query.");
        Assert.AreEqual(perms.Length * resources.Length, matrix.Count);

        foreach (var alphaRes in new[] { checklists[0].ResourceId!, checklists[1].ResourceId! })
        {
            Assert.IsTrue(matrix.Can("checklists.read", alphaRes));
            Assert.IsTrue(matrix.Can("checklists.edit", alphaRes));
            Assert.IsTrue(matrix.Can("checklists.finish", alphaRes));
            Assert.IsFalse(matrix.Can("checklists.delete", alphaRes));
            Assert.IsFalse(matrix.Can("checklists.reopen", alphaRes));
            Assert.IsFalse(matrix.Can("checklists.share", alphaRes));

            var byRes = matrix.ForResource(alphaRes);
            Assert.AreEqual(6, byRes.Count);
            Assert.IsTrue(byRes["checklists.edit"]);
            Assert.IsFalse(byRes["checklists.delete"]);
        }

        // Beta workspace: all false for Bob
        foreach (var perm in perms)
            Assert.IsFalse(matrix[perm, "ws:beta"]);

        var editable = matrix.AllowedResources("checklists.edit");
        Assert.AreEqual(2, editable.Count);
        Assert.IsFalse(editable.Contains("ws:beta"));

        // Empty input returns empty matrix with 0 DB queries
        Interlocked.Exchange(ref counter.ExecutedSelectCount, 0);
        var empty = await bobDb.CanBatchAsync([], resources);
        Assert.AreEqual(0, empty.Count);
        Assert.AreEqual(0, counter.ExecutedSelectCount);

        // Security invariant: non-admin delegate cannot probe another principal via 3-arg ambit.can(other, perm, res)
        var probeEx = await Assert.ThrowsAsync<Exception>(async () =>
        {
            _ = await bobDb.Database
                .SqlQueryRaw<bool>("SELECT ambit.can('user:dave', 'checklists.read', 'ws:beta') AS \"Value\"")
                .ToListAsync();
        });
        Assert.IsTrue(probeEx.IsAmbitAccessDenied(), $"Expected 42501 when probing another principal, got: {probeEx}");
    }
}
