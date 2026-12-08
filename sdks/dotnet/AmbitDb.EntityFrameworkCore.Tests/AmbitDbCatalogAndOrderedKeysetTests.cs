using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AmbitDb.EntityFrameworkCore.Tests;

[TestClass]
public sealed class AmbitDbCatalogAndOrderedKeysetTests
{
    public enum WorkState { InProgress, Completed }

    private sealed class WorkRow
    {
        public string Id { get; set; } = string.Empty;
        public string ResourceId { get; set; } = string.Empty;
        public WorkState State { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class OrderedTestDbContext(DbContextOptions<OrderedTestDbContext> options) : DbContext(options)
    {
        public DbSet<WorkRow> WorkRows => Set<WorkRow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.UseAmbitDbFunctions();
            modelBuilder.Entity<WorkRow>(e =>
            {
                e.ToTable("ordered_work_rows");
                e.HasKey(x => x.Id);
                e.Property(x => x.State).HasConversion<string>();
            });
        }
    }

    [TestMethod]
    public async Task OrderedKeysetPagination_StringEnumAndThreeColumns_AndDbFunctionAccessible()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        await using (var conn = new Npgsql.NpgsqlConnection(testDb.AdminConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE ordered_work_rows (
                    "Id" text PRIMARY KEY,
                    "ResourceId" text NOT NULL,
                    "State" text NOT NULL,
                    "CreatedAt" timestamptz NOT NULL
                );
                GRANT SELECT, INSERT, UPDATE, DELETE ON ordered_work_rows TO sdk_app;
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var adminOptions = new DbContextOptionsBuilder<OrderedTestDbContext>()
            .UseNpgsql(testDb.AdminConnectionString)
            .Options;

        var t0 = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        await using (var seed = new OrderedTestDbContext(adminOptions))
        {
            seed.WorkRows.AddRange(
                new WorkRow { Id = "w1", ResourceId = "ws:alpha", State = WorkState.InProgress, CreatedAt = t0.AddMinutes(1) },
                new WorkRow { Id = "w2", ResourceId = "ws:alpha", State = WorkState.InProgress, CreatedAt = t0.AddMinutes(2) },
                new WorkRow { Id = "w3", ResourceId = "ws:alpha", State = WorkState.Completed, CreatedAt = t0.AddMinutes(3) },
                new WorkRow { Id = "w4", ResourceId = "ws:alpha", State = WorkState.Completed, CreatedAt = t0.AddMinutes(4) },
                new WorkRow { Id = "w5", ResourceId = "ws:beta", State = WorkState.InProgress, CreatedAt = t0.AddMinutes(5) } // Bob's, not Alice's
            );
            await seed.SaveChangesAsync();
        }

        var delegateOptions = new DbContextOptionsBuilder<OrderedTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => "user:alice")
            .Options;

        await using var db = new OrderedTestDbContext(delegateOptions);

        // OrderByDescending(State) puts "InProgress" before "Completed" (string-converted enum!)
        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await db.WorkRows.AsNoTracking()
                .Where(x => AmbitDbFunctions.Accessible(x.ResourceId, "checklists.read"))
                .OrderByDescending(x => x.State)
                .ThenByDescending(x => x.CreatedAt)
                .ThenByDescending(x => x.Id)
                .ToAmbitKeysetPageAsync(pageSize: 2, cursor: cursor);

            seen.AddRange(page.Items.Select(x => x.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        // w5 belongs to ws:beta (Bob), so AmbitDbFunctions.Accessible filters it out;
        // w2, w1 are InProgress (newest first), then w4, w3 are Completed (newest first).
        CollectionAssert.AreEqual(new[] { "w2", "w1", "w4", "w3" }, seen);

        // Post-ordering Where(...) + AsNoTracking() wrapper (common in reusable paging helpers)
        var wrappedSeen = new List<string>();
        string? wrappedCursor = null;
        do
        {
            var page = await db.WorkRows
                .OrderByDescending(x => x.State)
                .ThenByDescending(x => x.CreatedAt)
                .ThenByDescending(x => x.Id)
                .Where(x => AmbitDbFunctions.Accessible(x.ResourceId, "checklists.read"))
                .AsNoTracking()
                .ToAmbitKeysetPageAsync(pageSize: 2, cursor: wrappedCursor);

            wrappedSeen.AddRange(page.Items.Select(x => x.Id));
            wrappedCursor = page.NextCursor;
        }
        while (wrappedCursor is not null);
        CollectionAssert.AreEqual(new[] { "w2", "w1", "w4", "w3" }, wrappedSeen);

        // Cursor from a different order must fail validation
        var firstPage = await db.WorkRows.AsNoTracking()
            .OrderByDescending(x => x.State).ThenByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .ToAmbitKeysetPageAsync(pageSize: 1);
        Assert.IsNotNull(firstPage.NextCursor);

        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await db.WorkRows.AsNoTracking()
                .OrderBy(x => x.Id)
                .ToAmbitKeysetPageAsync(pageSize: 1, cursor: firstPage.NextCursor));
    }

    [TestMethod]
    public async Task AdminClient_CatalogQueries_UpsertGrant_EnsureResource_EnsureDelegateRole()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();
        await using var admin = new AmbitAdminClient(testDb.AdminConnectionString);

        Assert.IsTrue(await admin.CanAsync("user:alice", "checklists.read", "ws:alpha"));
        Assert.IsFalse(await admin.CanAsync("user:alice", "checklists.read", "ws:beta"));

        // EnsureResourceAsync is idempotent and updates name
        await admin.EnsureResourceAsync("chk:a99", "checklist", "ws:alpha", "First Name");
        await admin.EnsureResourceAsync("chk:a99", "checklist", "ws:alpha", "Renamed");
        var resources = await admin.GetResourcesAsync(["chk:a99"]);
        Assert.AreEqual(1, resources.Count);
        Assert.AreEqual("Renamed", resources[0].Name);

        var subtree = await admin.GetSubtreeResourceIdsAsync("ws:alpha");
        Assert.IsTrue(subtree.Contains("ws:alpha"));
        Assert.IsTrue(subtree.Contains("chk:a99"));
        Assert.IsFalse(subtree.Contains("ws:beta"));

        // UpsertGrantAsync is idempotent and QueryGrantsAsync filters by activeAt
        await admin.UpsertPrincipalAsync("user:charlie", "user", "Charlie");
        var future = DateTimeOffset.UtcNow.AddDays(7);
        var g1 = await admin.UpsertGrantAsync("user:charlie", "viewer", "chk:a99", validFrom: future);
        var g2 = await admin.UpsertGrantAsync("user:charlie", "viewer", "chk:a99", validFrom: future);
        Assert.AreEqual(g1, g2);

        var activeNow = await admin.QueryGrantsAsync(subjectIds: ["user:charlie"], resourceIds: ["chk:a99"], activeAt: DateTimeOffset.UtcNow);
        Assert.AreEqual(0, activeNow.Count);

        var all = await admin.QueryGrantsAsync(subjectIds: ["user:charlie"], resourceIds: ["chk:a99"]);
        Assert.AreEqual(1, all.Count);

        // RevokeGrantsAsync + DeleteResourceAsync
        Assert.AreEqual(1, await admin.RevokeGrantsAsync(subjectIds: ["user:charlie"], resourceIds: ["chk:a99"]));
        Assert.AreEqual(1, await admin.DeleteResourceAsync("chk:a99"));

        // EnsureDelegateRoleAsync creates a non-superuser delegate role cleanly
        await admin.EnsureDelegateRoleAsync("sdk_app_role_test", "AppRole-Passw0rd!", ["public"]);
        var roles = await admin.GetRolesAsync(["viewer"]);
        Assert.AreEqual(1, roles.Count);
        Assert.IsTrue(roles[0].Permissions.Contains("checklists.read"));
    }
}
