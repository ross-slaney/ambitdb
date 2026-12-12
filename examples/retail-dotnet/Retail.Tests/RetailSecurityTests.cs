using System.Net;
using AmbitDb.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;
using Retail.Api.Domain;

namespace Retail.Tests;

[TestClass]
public sealed class RetailSecurityTests
{
    [TestMethod]
    public async Task Track1_PrimaryTablesHaveZeroRls_AutoMirroredCkeyIndexes_AndZeroSetPrincipalCalls()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        await using var conn = new NpgsqlConnection(db.ConnectionString);
        await conn.OpenAsync();

        // 1. Primary Track 1 tables (retail.stores & retail.products) must have ZERO RLS enabled
        await using (var rlsCmd = new NpgsqlCommand(
            """
            SELECT count(*)
            FROM pg_class
            WHERE oid IN ('retail.stores'::regclass, 'retail.products'::regclass)
              AND (relrowsecurity OR relforcerowsecurity)
            """,
            conn))
        {
            var rlsCount = (long)(await rlsCmd.ExecuteScalarAsync())!;
            Assert.AreEqual(0L, rlsCount, "Track 1 tables must have zero RLS policies enabled.");
        }

        // 2. Zero legacy ambit.create_sort_index rows; normal EF Core B-tree indexes are auto-mirrored into ambit_sys.ckey_indexes
        await using (var legacyCmd = new NpgsqlCommand("SELECT count(*) FROM ambit_sys.sort_indexes", conn))
        {
            var legacyCount = (long)(await legacyCmd.ExecuteScalarAsync())!;
            Assert.AreEqual(0L, legacyCount, "Must not use legacy ambit.create_sort_index.");
        }

        await using (var ckeyCmd = new NpgsqlCommand(
            "SELECT count(*) FROM ambit_sys.ckey_indexes WHERE table_regclass = 'retail.products'::regclass",
            conn))
        {
            var ckeyCount = (long)(await ckeyCmd.ExecuteScalarAsync())!;
            Assert.IsTrue(ckeyCount >= 3, $"Expected auto-mirrored Subtree-Aware Sort+Bloom indexes on retail.products, got {ckeyCount}.");
        }

        var products = await db.As("region_mgr_west").GetProductsAsync();
        Assert.AreEqual(8, products.Count);
        Assert.AreEqual(0, db.SqlCounter.SetPrincipalCount, "Track 1 stateless mode must never call ambit.set_principal.");
    }

    [TestMethod]
    public async Task StoreManager_RegionManager_AndDirectProductGuest_SeeExactSubtrees()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        // Store 1 manager sees only Store 1 (5 products)
        var storeManagerProducts = await db.As("store_mgr_1").GetProductsAsync();
        Assert.AreEqual(5, storeManagerProducts.Count);
        Assert.IsTrue(storeManagerProducts.All(p => p.StoreId == db.Store1Id));
        Assert.AreEqual(0, (await db.As("store_mgr_1").GetStoreProductsAsync(db.Store3Id)).Count);

        // West region manager sees Store 1 + Store 2 (8 products) and zero from East Store 3
        var westProducts = await db.As("region_mgr_west").GetProductsAsync();
        Assert.AreEqual(8, westProducts.Count);
        Assert.IsTrue(westProducts.All(p => p.StoreId == db.Store1Id || p.StoreId == db.Store2Id));
        Assert.AreEqual(0, (await db.As("region_mgr_west").GetStoreProductsAsync(db.Store3Id)).Count);

        // Direct single-product share sees only that 1 product
        var guestProducts = await db.As("guest_shared").GetProductsAsync();
        Assert.AreEqual(1, guestProducts.Count);
        Assert.AreEqual(db.SharedProductId, guestProducts[0].Id);
        Assert.AreEqual("Organic Apples", guestProducts[0].Name);

        Assert.AreEqual(0, db.SqlCounter.SetPrincipalCount);
    }

    [TestMethod]
    public async Task AutomaticGroupInheritance_ZeroIdpUserSync_GrantsAndRevokesImmediately()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        // Seeded group member store_staff_maya inherits store:2 visibility via grp:store_2_staff
        var mayaProducts = await db.As("store_staff_maya").GetProductsAsync();
        Assert.AreEqual(3, mayaProducts.Count);
        Assert.IsTrue(mayaProducts.All(p => p.StoreId == db.Store2Id));

        // Dynamic external-IdP user (claire_from_entra) & group (grp:regional_directors) NEVER pre-synced to ambit.principals!
        Assert.AreEqual(0, (await db.As("claire_from_entra").GetProductsAsync()).Count);

        var addMemberStatus = await db.As("admin_1")
            .AddGroupMemberAsync("grp:regional_directors", "claire_from_entra");
        Assert.AreEqual(HttpStatusCode.OK, addMemberStatus);

        var (grantStatus, grant) = await db.As("admin_1")
            .GrantRoleAsync("grp:regional_directors", "region_manager", "region:west");
        Assert.AreEqual(HttpStatusCode.OK, grantStatus);
        Assert.IsNotNull(grant);
        Assert.IsFalse(string.IsNullOrWhiteSpace(grant.GrantId));

        // Claire immediately inherits region_manager on region:west (8 products + LINQ grant inspection)
        var claireProducts = await db.As("claire_from_entra").GetProductsAsync();
        Assert.AreEqual(8, claireProducts.Count);

        var westGrants = await db.As("claire_from_entra").GetResourceGrantsAsync("region:west");
        Assert.IsTrue(westGrants.Any(g => g.SubjectId == "grp:regional_directors" && g.RoleId == "region_manager"));

        // Revoking the group grant immediately removes Claire's inherited access
        var revokeStatus = await db.As("admin_1")
            .RevokeRoleAsync("grp:regional_directors", "region_manager", "region:west");
        Assert.AreEqual(HttpStatusCode.NoContent, revokeStatus);

        Assert.AreEqual(0, (await db.As("claire_from_entra").GetProductsAsync()).Count);
    }

    [TestMethod]
    public async Task RevokedGrant_ExpiredGrant_AndDeactivatedSubtrees_TakeEffectImmediately()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        // Expired grant denies access automatically by PostgreSQL clock
        Assert.AreEqual(0, (await db.As("expired_user").GetProductsAsync()).Count);

        // Deactivate Store 1 -> store_mgr_1 drops to 0, region_mgr_west drops from 8 to 3 (Store 2 only)
        await db.SetResourceActiveAsync("store:1", isActive: false);
        Assert.AreEqual(0, (await db.As("store_mgr_1").GetProductsAsync()).Count);

        var westAfterStoreOff = await db.As("region_mgr_west").GetProductsAsync();
        Assert.AreEqual(3, westAfterStoreOff.Count);
        Assert.IsTrue(westAfterStoreOff.All(p => p.StoreId == db.Store2Id));

        // Deactivate West Region -> region_mgr_west drops to 0, East Store 3 unaffected (4)
        await db.SetResourceActiveAsync("region:west", isActive: false);
        Assert.AreEqual(0, (await db.As("region_mgr_west").GetProductsAsync()).Count);
        Assert.AreEqual(4, (await db.As("store_mgr_3").GetProductsAsync()).Count);

        // Revoking store_mgr_3's grant immediately drops Store 3 visibility to 0
        await db.RevokeGrantAsync("store_mgr_3", "store_manager", "store:3");
        Assert.AreEqual(0, (await db.As("store_mgr_3").GetProductsAsync()).Count);
    }

    [TestMethod]
    public async Task Track1_WriteAuthorization_AntiOracle404ForUnseenRows_And403ForInsufficientPermissions()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        // Anti-oracle: Store 1 manager targeting East Store 3 product #9 gets 404 NotFound (never 403)
        var (crossPriceStatus, _, _) = await db.As("store_mgr_1").UpdatePriceAsync(9, 0.01);
        Assert.AreEqual(HttpStatusCode.NotFound, crossPriceStatus);

        var crossDeleteStatus = await db.As("store_mgr_1").DeleteProductAsync(9);
        Assert.AreEqual(HttpStatusCode.NotFound, crossDeleteStatus);

        // Confirm East Store 3 product #9 is untouched
        var eastProducts = await db.As("store_mgr_3").GetProductsAsync();
        Assert.AreEqual(12.00, eastProducts.Single(p => p.Id == 9).Price, 0.001);

        // Store 1 manager CAN create a product in Store 1 (ownsResource: true auto-allocates ResourceId)
        var (createStatus, created, _) = await db.As("store_mgr_1").CreateProductAsync(
            db.Store1Id, "W1-NEW", "Cold Brew", 5.25, "16oz bottle", "Beverages");
        Assert.AreEqual(HttpStatusCode.Created, createStatus);
        Assert.IsNotNull(created);
        Assert.IsFalse(string.IsNullOrWhiteSpace(created.ResourceId));

        // Store 1 manager CAN update price (products.update_price)
        var (priceStatus, repriced, _) = await db.As("store_mgr_1").UpdatePriceAsync(created.Id, 5.75);
        Assert.AreEqual(HttpStatusCode.OK, priceStatus);
        Assert.AreEqual(5.75, repriced!.Price, 0.001);

        // Store 1 manager CANNOT edit product details (requires products.update_details -> 403) or delete (403)
        var (detailStatus, _, rawBody) = await db.As("store_mgr_1").UpdateDetailsAsync(created.Id, "Unauthorized Rename");
        Assert.AreEqual(HttpStatusCode.Forbidden, detailStatus);
        Assert.IsFalse(rawBody.Contains("store_mgr_1", StringComparison.OrdinalIgnoreCase));

        Assert.AreEqual(HttpStatusCode.Forbidden, await db.As("store_mgr_1").DeleteProductAsync(created.Id));

        // Region manager CAN edit details and delete (and deleting cleans up the owned ambit.resources row!)
        var (regionDetailStatus, renamed, _) = await db.As("region_mgr_west")
            .UpdateDetailsAsync(created.Id, "Cold Brew Reserve", "Small batch");
        Assert.AreEqual(HttpStatusCode.OK, regionDetailStatus);
        Assert.AreEqual("Cold Brew Reserve", renamed!.Name);

        Assert.AreEqual(HttpStatusCode.NoContent, await db.As("region_mgr_west").DeleteProductAsync(created.Id));

        await using var ctx = db.CreateDbContext();
        Assert.IsFalse(await ctx.AmbitResources().AnyAsync(r => r.Id == created.ResourceId));
    }

    [TestMethod]
    public async Task Track1_ToAmbitPageAsync_PaginationAndExplain_SelectCustomScanAmbitSubtreeIndexScan()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        // 1. Ascending keyset pagination across West Region (8 products, pageSize = 3)
        var ascIds = new List<long>();
        var ascPrices = new List<double>();
        string? cursor = null;

        do
        {
            var page = await db.As("region_mgr_west").GetProductsPageAsync(pageSize: 3, cursor: cursor, descending: false);
            ascIds.AddRange(page.Items.Select(p => p.Id));
            ascPrices.AddRange(page.Items.Select(p => p.Price));
            Assert.IsTrue(page.Items.All(p => p.StoreId == db.Store1Id || p.StoreId == db.Store2Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        Assert.AreEqual(8, ascIds.Count);
        Assert.AreEqual(8, ascIds.Distinct().Count());
        CollectionAssert.AreEqual(ascPrices.OrderBy(p => p).ToList(), ascPrices);

        // 2. Descending keyset pagination across West Region
        var descIds = new List<long>();
        string? descCursor = null;
        do
        {
            var page = await db.As("region_mgr_west").GetProductsPageAsync(pageSize: 3, cursor: descCursor, descending: true);
            descIds.AddRange(page.Items.Select(p => p.Id));
            descCursor = page.NextCursor;
        }
        while (descCursor is not null);

        CollectionAssert.AreEqual(ascIds.AsEnumerable().Reverse().ToList(), descIds);

        // 3. Leading equality filter (category = 'Pantry') + keyset pagination
        var pantryPage = await db.As("region_mgr_west")
            .GetProductsPageAsync(pageSize: 5, descending: true, category: "Pantry");
        // West region Pantry items: Olive Oil (#5, $18.50) and Granola Crunch (#8, $8.25); East Store 3 Pantry items excluded!
        CollectionAssert.AreEqual(new long[] { 5, 8 }, pantryPage.Items.Select(p => p.Id).ToArray());

        // 4. Verify EXPLAIN selects Custom Scan (AmbitSubtreeIndexScan) for both primary and category-prefixed Track 1 queries!
        await using var ctx = db.CreateDbContext();
        var pricePageQuery = ctx.Products
            .AsNoTracking()
            .OrderBy(p => p.Price)
            .ThenBy(p => p.Id)
            .AsAmbitPageQuery("region_mgr_west", "products.read", pageSize: 3);

        var pricePlan = await db.ExplainQueryableAsync(pricePageQuery);
        StringAssert.Contains(
            pricePlan,
            "Custom Scan (AmbitSubtreeIndexScan)",
            $"Expected Custom Scan (AmbitSubtreeIndexScan) for Track 1 (price, id) query, got:\n{pricePlan}");

        var categoryPageQuery = ctx.Products
            .AsNoTracking()
            .Where(p => p.Category == "Pantry")
            .OrderByDescending(p => p.Price)
            .ThenByDescending(p => p.Id)
            .AsAmbitPageQuery("region_mgr_west", "products.read", pageSize: 5);

        var categoryPlan = await db.ExplainQueryableAsync(categoryPageQuery);
        StringAssert.Contains(
            categoryPlan,
            "Custom Scan (AmbitSubtreeIndexScan)",
            $"Expected Custom Scan (AmbitSubtreeIndexScan) for Track 1 (category, price DESC, id DESC) query, got:\n{categoryPlan}");

        Assert.AreEqual(0, db.SqlCounter.SetPrincipalCount);
    }

    [TestMethod]
    public async Task Track1_ConcurrentPooledRequests_50ParallelRequestsAcrossPrincipals_ZeroPoolBleed()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        var expectedByPrincipal = new Dictionary<string, HashSet<long>>
        {
            ["admin_1"] = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12],
            ["region_mgr_west"] = [1, 2, 3, 4, 5, 6, 7, 8],
            ["store_mgr_1"] = [1, 2, 3, 4, 5],
            ["store_staff_maya"] = [6, 7, 8],
            ["store_mgr_3"] = [9, 10, 11, 12],
            ["guest_shared"] = [1],
            ["expired_user"] = []
        };
        var principals = expectedByPrincipal.Keys.ToArray();

        var tasks = Enumerable.Range(0, 50).Select(async i =>
        {
            if (i % 7 == 0)
            {
                var (status, _, _) = await db.As("store_mgr_1").UpdateDetailsAsync(1, $"Denied {i}");
                Assert.AreEqual(HttpStatusCode.Forbidden, status);
                return;
            }

            var principal = principals[i % principals.Length];
            var products = await db.As(principal).GetProductsAsync();
            var actualIds = products.Select(p => p.Id).ToHashSet();
            var expectedIds = expectedByPrincipal[principal];

            Assert.IsTrue(
                actualIds.SetEquals(expectedIds),
                $"Principal mismatch for {principal} at request #{i}: expected [{string.Join(",", expectedIds)}], got [{string.Join(",", actualIds)}]");
        });

        await Task.WhenAll(tasks);
        Assert.AreEqual(0, db.SqlCounter.SetPrincipalCount);
    }

    [TestMethod]
    public async Task Track2A_CreatePrincipalLogin_DirectNpgsqlConnection_EnforcesStoreSubtree_UsesAmbitSubtreeIndexScan_AndRevokesCleanly()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        // Non-admin store manager cannot mint database logins
        var (deniedStatus, _) = await db.As("store_mgr_1").MintPrincipalLoginAsync("store_mgr_1", "store:1");
        Assert.AreEqual(HttpStatusCode.Forbidden, deniedStatus);

        // Global admin mints a revocable read-only PostgreSQL login for store_mgr_1 scoped to store:1
        var (mintStatus, minted) = await db.As("admin_1").MintPrincipalLoginAsync(
            targetPrincipalId: "store_mgr_1",
            scopeResourceId: "store:1",
            readOnly: true);

        Assert.AreEqual(HttpStatusCode.OK, mintStatus);
        Assert.IsNotNull(minted);
        Assert.AreEqual("store_mgr_1", minted.PrincipalId);
        Assert.AreEqual("store:1", minted.ScopeResourceId);
        Assert.IsTrue(minted.ReadOnly);
        StringAssert.StartsWith(minted.PgRole, "ambit_p_");

        var directConnStr = new NpgsqlConnectionStringBuilder(minted.ConnectionString)
        {
            Pooling = false
        }.ConnectionString;

        await using (var storeMgrConn = new NpgsqlConnection(directConnStr))
        {
            await storeMgrConn.OpenAsync();

            // 1. Direct SQL against opted-in retail.inventory_snapshots returns ONLY Store 1's 5 rows in exact sorted order!
            var visibleStoreIds = new List<long>();
            var visibleQtys = new List<int>();
            await using (var selectCmd = new NpgsqlCommand(
                """
                SELECT store_id, on_hand_qty
                FROM retail.inventory_snapshots
                ORDER BY on_hand_qty ASC, id ASC
                LIMIT 20
                """,
                storeMgrConn))
            {
                await using var reader = await selectCmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    visibleStoreIds.Add(reader.GetInt64(0));
                    visibleQtys.Add(reader.GetInt32(1));
                }
            }

            Assert.AreEqual(5, visibleStoreIds.Count);
            Assert.IsTrue(visibleStoreIds.All(id => id == db.Store1Id), "Store 1 manager login must only see Store 1 rows.");
            CollectionAssert.AreEqual(visibleQtys.OrderBy(q => q).ToList(), visibleQtys);

            // 2. EXPLAIN on that direct store-manager connection selects Custom Scan (AmbitSubtreeIndexScan)!
            var planLines = new List<string>();
            await using (var explainCmd = new NpgsqlCommand(
                """
                EXPLAIN (COSTS OFF)
                SELECT id, sku, on_hand_qty
                FROM retail.inventory_snapshots
                ORDER BY on_hand_qty ASC, id ASC
                LIMIT 20
                """,
                storeMgrConn))
            {
                await using var reader = await explainCmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    planLines.Add(reader.GetString(0));
            }

            var plan = string.Join(Environment.NewLine, planLines);
            StringAssert.Contains(
                plan,
                "Custom Scan (AmbitSubtreeIndexScan)",
                $"Expected Custom Scan (AmbitSubtreeIndexScan) for Track 2A direct login query, got:\n{plan}");

            // 3. Read-only direct login rejects writes on retail.inventory_snapshots (42501)
            //    and has zero table privileges on Track 1 backend-only retail.products (42501).
            var writeEx = await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var updateCmd = new NpgsqlCommand(
                    "UPDATE retail.inventory_snapshots SET on_hand_qty = 999 WHERE store_id = 1",
                    storeMgrConn);
                await updateCmd.ExecuteNonQueryAsync();
            });
            Assert.AreEqual("42501", writeEx.SqlState);

            var track1TableEx = await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var probeCmd = new NpgsqlCommand("SELECT count(*) FROM retail.products", storeMgrConn);
                await probeCmd.ExecuteScalarAsync();
            });
            Assert.AreEqual("42501", track1TableEx.SqlState);
        }

        // 4. Revoke the principal login via API and verify PostgreSQL rejects subsequent connection attempts
        var (revokeStatus, revoked) = await db.As("admin_1").RevokePrincipalLoginAsync("store_mgr_1");
        Assert.AreEqual(HttpStatusCode.OK, revokeStatus);
        Assert.IsNotNull(revoked);
        Assert.AreEqual(1, revoked.RevokedCount);

        await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var rejectedConn = new NpgsqlConnection(directConnStr);
            await rejectedConn.OpenAsync();
        });
    }

    [TestMethod]
    public async Task V070_IAmbitResourceEntity_AutoSyncsStoreLifecycle_And_DashboardAndAccessTraceEndpointsWorkEndToEnd()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        // 1. Verify IAmbitResourceEntity automatic Add, Move (RegionCode WEST -> EAST), and Delete on Store
        await using (var ctx = db.CreateDbContext())
        {
            var popupStore = new Store
            {
                Id = 4,
                ResourceId = "store:4",
                Name = "West Pop-Up",
                RegionCode = "WEST"
            };
            ctx.Stores.Add(popupStore);
            await ctx.SaveChangesAsync();

            var resAdded = await ctx.AmbitResources().SingleAsync(r => r.Id == "store:4");
            Assert.AreEqual("region:west", resAdded.ParentId);
            Assert.AreEqual("West Pop-Up", resAdded.Name);
            Assert.IsTrue(await ctx.AllowsAsync("region_mgr_west", "stores.read", "store:4"));

            // Reparent store:4 from WEST to EAST simply by updating the C# entity property!
            popupStore.RegionCode = "EAST";
            popupStore.Name = "East Pop-Up";
            await ctx.SaveChangesAsync();

            var resMoved = await ctx.AmbitResources().SingleAsync(r => r.Id == "store:4");
            Assert.AreEqual("region:east", resMoved.ParentId);
            Assert.AreEqual("East Pop-Up", resMoved.Name);
            Assert.IsFalse(await ctx.AllowsAsync("region_mgr_west", "stores.read", "store:4"));
            Assert.IsTrue(await ctx.AllowsAsync("admin_1", "stores.read", "store:4"));

            // Deleting the Store entity deletes the domain row first (no FK violation!) and then deletes store:4 from ambit.resources
            ctx.Stores.Remove(popupStore);
            await ctx.SaveChangesAsync();
            Assert.IsFalse(await ctx.AmbitResources().AnyAsync(r => r.Id == "store:4"));

            // Capability checks
            Assert.IsTrue(await ctx.HasCapabilityAsync("admin_1", "logins.manage", "root:1"));
            Assert.IsFalse(await ctx.HasCapabilityAsync("store_mgr_1", "logins.manage", "root:1"));
            Assert.IsTrue(await ctx.HasCapabilityAsync("store_mgr_1", "products.create", "root:1"));
        }

        // 2. Dashboard authorization callback fails closed (403) for non-admin & unauthenticated requests
        var unauthClient = db.As("");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await unauthClient.HttpClient.GetAsync("/ambit")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await db.As("store_mgr_1").HttpClient.GetAsync("/ambit")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await db.As("store_mgr_1").HttpClient.GetAsync("/ambit/api/tree")).StatusCode);

        // 3. Global admin accesses /ambit HTML console, /ambit/api/tree, /ambit/api/principals, /ambit/api/roles, and /ambit/api/trace
        var adminHttp = db.As("admin_1").HttpClient;

        var htmlResp = await adminHttp.GetAsync("/ambit");
        Assert.AreEqual(HttpStatusCode.OK, htmlResp.StatusCode);
        Assert.AreEqual("text/html", htmlResp.Content.Headers.ContentType?.MediaType);
        var html = await htmlResp.Content.ReadAsStringAsync();
        StringAssert.Contains(html, "Retail AmbitDB Console");
        StringAssert.Contains(html, "Access Trace Tester");
        Assert.IsTrue(htmlResp.Headers.TryGetValues("Content-Security-Policy", out var cspVals));
        StringAssert.Contains(string.Join(" ", cspVals), "script-src 'nonce-");

        var rootTreeJson = await adminHttp.GetStringAsync("/ambit/api/tree");
        StringAssert.Contains(rootTreeJson, "\"id\":\"root:1\"");
        StringAssert.Contains(rootTreeJson, "\"totalResources\":");

        var regionTreeJson = await adminHttp.GetStringAsync("/ambit/api/tree?parentId=region:west");
        StringAssert.Contains(regionTreeJson, "\"id\":\"store:1\"");
        StringAssert.Contains(regionTreeJson, "\"id\":\"store:2\"");

        var principalsJson = await adminHttp.GetStringAsync("/ambit/api/principals?search=maya");
        StringAssert.Contains(principalsJson, "store_staff_maya");

        var mayaDetailJson = await adminHttp.GetStringAsync("/ambit/api/principals?id=store_staff_maya");
        StringAssert.Contains(mayaDetailJson, "grp:store_2_staff");
        StringAssert.Contains(mayaDetailJson, "inheritedGroupGrants");

        var traceAllowedResp = await adminHttp.GetAsync("/ambit/api/trace?principalId=store_staff_maya&permission=products.read&resourceId=store:2");
        Assert.AreEqual(HttpStatusCode.OK, traceAllowedResp.StatusCode);
        var traceAllowed = await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<AmbitAccessTrace>(traceAllowedResp.Content);
        Assert.IsNotNull(traceAllowed);
        Assert.IsTrue(traceAllowed.Allowed);
        CollectionAssert.Contains(traceAllowed.EffectiveGroups.ToList(), "grp:store_2_staff");
        Assert.AreEqual(5, traceAllowed.AncestorChain.Count); // root:1 -> div:north -> chain:fresh -> region:west -> store:2
        Assert.AreEqual(1, traceAllowed.MatchingGrants.Count);
        Assert.AreEqual("grp:store_2_staff", traceAllowed.MatchingGrants[0].ViaGroupId);
        Assert.AreEqual("store:2", traceAllowed.MatchingGrants[0].GrantedOnResourceId);

        var traceDeniedResp = await adminHttp.GetAsync("/ambit/api/trace?principalId=store_staff_maya&permission=products.delete&resourceId=store:2");
        Assert.AreEqual(HttpStatusCode.OK, traceDeniedResp.StatusCode);
        var traceDenied = await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<AmbitAccessTrace>(traceDeniedResp.Content);
        Assert.IsNotNull(traceDenied);
        Assert.IsFalse(traceDenied.Allowed);
        Assert.IsFalse(string.IsNullOrWhiteSpace(traceDenied.DenialReason));
    }
}
