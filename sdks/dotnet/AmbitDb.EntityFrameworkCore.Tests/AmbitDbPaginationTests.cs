using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;
using NpgsqlTypes;

namespace AmbitDb.EntityFrameworkCore.Tests;

[TestClass]
public sealed class AmbitDbPaginationTests
{
    [TestMethod]
    public async Task ToAmbitKeysetPageAsync_StringKey_WithWhereAndInclude_AscAndDesc()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        var options = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => "user:alice")
            .Options;

        await using var db = new SdkTestDbContext(options);

        // Ascending with .Where() + .Include()
        var ascCodes = new List<string>();
        string? cursor = null;
        do
        {
            var page = await db.Checklists
                .AsNoTracking()
                .Include(c => c.Workspace)
                .Where(c => c.Priority >= 20.0)
                .ToAmbitKeysetPageAsync(c => c.Code, pageSize: 2, cursor: cursor, descending: false);

            Assert.IsTrue(page.Items.All(c => c.Workspace is not null && c.Workspace.Name == "Alpha"));
            ascCodes.AddRange(page.Items.Select(c => c.Code));
            Assert.AreEqual(page.NextCursor is not null, page.HasMore);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        CollectionAssert.AreEqual(new[] { "CHK-02", "CHK-03", "CHK-04", "CHK-05" }, ascCodes);

        // Descending
        var descCodes = new List<string>();
        cursor = null;
        do
        {
            var page = await db.Checklists
                .AsNoTracking()
                .Where(c => c.Priority >= 20.0)
                .ToAmbitKeysetPageAsync(c => c.Code, pageSize: 2, cursor: cursor, descending: true);

            descCodes.AddRange(page.Items.Select(c => c.Code));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        CollectionAssert.AreEqual(new[] { "CHK-05", "CHK-04", "CHK-03", "CHK-02" }, descCodes);
    }

    [TestMethod]
    public async Task ToAmbitKeysetPageAsync_GuidLongDateTimeOffsetAndCompositeKeys()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        // Grant Alice access to ws:beta too so we have 2 workspaces for Guid pagination
        await using (var admin = new AmbitAdminClient(testDb.AdminConnectionString))
        {
            await admin.GrantAsync("user:alice", "viewer", "ws:beta");
        }

        var options = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => "user:alice")
            .Options;

        await using var db = new SdkTestDbContext(options);

        // Guid key ascending
        var guidIds = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await db.Workspaces
                .AsNoTracking()
                .ToAmbitKeysetPageAsync(w => w.Id, pageSize: 1, cursor: cursor, descending: false);
            guidIds.AddRange(page.Items.Select(w => w.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        CollectionAssert.AreEqual(new[] { testDb.WorkspaceAlphaId, testDb.WorkspaceBetaId }, guidIds);

        // Guid key descending
        var guidDesc = new List<Guid>();
        cursor = null;
        do
        {
            var page = await db.Workspaces
                .AsNoTracking()
                .ToAmbitKeysetPageAsync(w => w.Id, pageSize: 1, cursor: cursor, descending: true);
            guidDesc.AddRange(page.Items.Select(w => w.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        CollectionAssert.AreEqual(new[] { testDb.WorkspaceBetaId, testDb.WorkspaceAlphaId }, guidDesc);

        // DateTimeOffset key
        var createdOrder = new List<long>();
        cursor = null;
        do
        {
            var page = await db.Checklists
                .AsNoTracking()
                .ToAmbitKeysetPageAsync(c => c.CreatedAt, pageSize: 2, cursor: cursor, descending: false);
            createdOrder.AddRange(page.Items.Select(c => c.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        CollectionAssert.AreEqual(new long[] { 1, 2, 3, 4, 5, 6 }, createdOrder);

        // Composite (Priority, Id) descending
        var compositeIds = new List<long>();
        cursor = null;
        do
        {
            var page = await db.Checklists
                .AsNoTracking()
                .ToAmbitKeysetPageAsync(c => c.Priority, c => c.Id, pageSize: 2, cursor: cursor, descending: true);
            compositeIds.AddRange(page.Items.Select(c => c.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        // Priorities: 5(50), 4(40), 3(30), 2(20), 6(15), 1(10)
        CollectionAssert.AreEqual(new long[] { 5, 4, 3, 2, 6, 1 }, compositeIds);

        // Invalid cursor rejected
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await db.Checklists.ToAmbitKeysetPageAsync(c => c.Id, pageSize: 2, cursor: "!!!not-valid-base64!!!"));
    }

    [TestMethod]
    public async Task ToAmbitPageAsync_GistKnn_AscDescAndFilteredWhereClause()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        var options = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => "user:alice")
            .Options;

        await using var db = new SdkTestDbContext(options);

        // GiST KNN ascending
        var ascIds = new List<long>();
        AmbitCursor? cursor = null;
        do
        {
            var page = await db.Checklists.ToAmbitPageAsync(
                permission: "checklists.read",
                keyColumn: SdkTestDatabase.PrioritySortKeyColumn,
                tieColumn: "id",
                sortValueSelector: c => c.Priority,
                tieIdSelector: c => c.Id,
                pageSize: 2,
                cursor: cursor,
                descending: false);
            ascIds.AddRange(page.Items.Select(c => c.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        CollectionAssert.AreEqual(new long[] { 1, 2, 3, 4, 5 }, ascIds);

        // GiST KNN descending
        var descIds = new List<long>();
        cursor = null;
        do
        {
            var page = await db.Checklists.ToAmbitPageAsync(
                permission: "checklists.read",
                keyColumn: SdkTestDatabase.PrioritySortKeyColumn,
                tieColumn: "id",
                sortValueSelector: c => c.Priority,
                tieIdSelector: c => c.Id,
                pageSize: 2,
                cursor: cursor,
                descending: true);
            descIds.AddRange(page.Items.Select(c => c.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        CollectionAssert.AreEqual(new long[] { 5, 4, 3, 2, 1 }, descIds);

        // GiST KNN with optional WHERE predicate + parameters
        var filteredIds = new List<long>();
        cursor = null;
        do
        {
            var page = await db.Checklists.ToAmbitPageAsync(
                permission: "checklists.read",
                keyColumn: SdkTestDatabase.PrioritySortKeyColumn,
                tieColumn: "id",
                sortValueSelector: c => c.Priority,
                tieIdSelector: c => c.Id,
                whereClause: "priority >= @minPriority AND priority <= @maxPriority",
                parameters:
                [
                    new NpgsqlParameter("minPriority", NpgsqlDbType.Double) { Value = 20.0 },
                    new NpgsqlParameter("maxPriority", NpgsqlDbType.Double) { Value = 40.0 }
                ],
                pageSize: 2,
                cursor: cursor,
                descending: false);
            filteredIds.AddRange(page.Items.Select(c => c.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        CollectionAssert.AreEqual(new long[] { 2, 3, 4 }, filteredIds);

        // Rejects statement terminator in whereClause
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await db.Checklists.ToAmbitPageAsync(
                permission: "checklists.read",
                keyColumn: SdkTestDatabase.PrioritySortKeyColumn,
                tieColumn: "id",
                sortValueSelector: c => c.Priority,
                tieIdSelector: c => c.Id,
                whereClause: "1=1; DROP TABLE app.checklists"));
    }
}
