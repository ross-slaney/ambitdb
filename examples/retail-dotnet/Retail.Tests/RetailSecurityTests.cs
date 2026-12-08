using System.Net;
using System.Text.Json;
using AmbitDb.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Retail.Tests;

[TestClass]
public sealed class RetailSecurityTests
{
    [TestMethod]
    public async Task StoreManager_SeesOnlyOwnStoreProducts()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        var storeManagerProducts = await db.As("store_mgr_1").GetProductsAsync();

        Assert.AreEqual(5, storeManagerProducts.Count);
        Assert.IsTrue(storeManagerProducts.All(p => p.StoreId == db.Store1Id));

        var otherStoreProducts = await db.As("store_mgr_1").GetStoreProductsAsync(db.Store3Id);
        Assert.AreEqual(0, otherStoreProducts.Count);
    }

    [TestMethod]
    public async Task RegionManager_SeesAllStoresInOwnRegion_AndZeroFromOtherRegion()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        var westProducts = await db.As("region_mgr_west").GetProductsAsync();

        Assert.AreEqual(8, westProducts.Count);
        Assert.IsTrue(westProducts.All(p => p.StoreId == db.Store1Id || p.StoreId == db.Store2Id));
        Assert.IsFalse(westProducts.Any(p => p.StoreId == db.Store3Id));

        var eastStoreQuery = await db.As("region_mgr_west").GetStoreProductsAsync(db.Store3Id);
        Assert.AreEqual(0, eastStoreQuery.Count);
    }

    [TestMethod]
    public async Task DirectProductShare_SeesOnlyThatSingleProduct()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        var guestProducts = await db.As("guest_shared").GetProductsAsync();

        Assert.AreEqual(1, guestProducts.Count);
        Assert.AreEqual(db.SharedProductId, guestProducts[0].Id);
        Assert.AreEqual("Organic Apples", guestProducts[0].Name);
    }

    [TestMethod]
    public async Task RevokedGrant_ImmediatelyRemovesAccess()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        var beforeRevoke = await db.As("store_mgr_1").GetProductsAsync();
        Assert.AreEqual(5, beforeRevoke.Count);

        await db.RevokeGrantAsync("store_mgr_1", "store_manager", "store:1");

        var afterRevoke = await db.As("store_mgr_1").GetProductsAsync();
        Assert.AreEqual(0, afterRevoke.Count);
    }

    [TestMethod]
    public async Task ExpiredGrant_DeniesAllAccess()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        var expiredProducts = await db.As("expired_user").GetProductsAsync();
        Assert.AreEqual(0, expiredProducts.Count);
    }

    [TestMethod]
    public async Task DeactivatedStoreAndRegion_HideSubtreesImmediately()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        // Deactivate Store 1 -> store_mgr_1 sees 0, region_mgr_west drops from 8 to 3 (Store 2 only)
        await db.SetResourceActiveAsync("store:1", isActive: false);

        Assert.AreEqual(0, (await db.As("store_mgr_1").GetProductsAsync()).Count);
        var westAfterStoreOff = await db.As("region_mgr_west").GetProductsAsync();
        Assert.AreEqual(3, westAfterStoreOff.Count);
        Assert.IsTrue(westAfterStoreOff.All(p => p.StoreId == db.Store2Id));

        // Deactivate entire West region -> region_mgr_west sees 0, East store_mgr_3 unaffected (4)
        await db.SetResourceActiveAsync("region:west", isActive: false);

        Assert.AreEqual(0, (await db.As("region_mgr_west").GetProductsAsync()).Count);
        Assert.AreEqual(4, (await db.As("store_mgr_3").GetProductsAsync()).Count);
    }

    [TestMethod]
    public async Task CrossTenantUpdateAndDelete_ReturnZeroRows_AntiOracleProof()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        // Store 1 manager tries to UPDATE and DELETE product #9 in East Store 3.
        // Anti-oracle invariant: RLS filters unseen rows to 0 affected rows (HTTP 404, never 403!).
        var updateAffected = await db.ExecuteNonQueryAsPrincipalAsync(
            "store_mgr_1",
            "UPDATE retail.products SET price = 0.01 WHERE id = 9");
        Assert.AreEqual(0, updateAffected);

        var deleteAffected = await db.ExecuteNonQueryAsPrincipalAsync(
            "store_mgr_1",
            "DELETE FROM retail.products WHERE id = 9");
        Assert.AreEqual(0, deleteAffected);

        var (patchPriceStatus, _, _) = await db.As("store_mgr_1").UpdatePriceAsync(9, 0.01);
        Assert.AreEqual(HttpStatusCode.NotFound, patchPriceStatus);

        var deleteStatus = await db.As("store_mgr_1").DeleteProductAsync(9);
        Assert.AreEqual(HttpStatusCode.NotFound, deleteStatus);

        // Confirm East Store 3 product #9 is completely untouched.
        var eastProducts = await db.As("store_mgr_3").GetProductsAsync();
        var maple = eastProducts.Single(p => p.Id == 9);
        Assert.AreEqual(12.00, maple.Price, 0.001);
    }

    [TestMethod]
    public async Task UnauthorizedColumnEdit_Returns403SqlState42501_WhileAllowedColumnsAndCreateSucceed()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        // Store 1 manager CAN create a product in Store 1 (auto-allocates ambit.resources + GiST key)
        var (createStatus, created, _) = await db.As("store_mgr_1").CreateProductAsync(
            db.Store1Id, "W1-NEW", "Cold Brew", 5.25, "16oz bottle");
        Assert.AreEqual(HttpStatusCode.Created, createStatus);
        Assert.IsNotNull(created);
        Assert.IsFalse(string.IsNullOrWhiteSpace(created.ResourceId));

        // Store 1 manager CAN update price on Store 1 product
        var (priceStatus, repriced, _) = await db.As("store_mgr_1").UpdatePriceAsync(created.Id, 5.75);
        Assert.AreEqual(HttpStatusCode.OK, priceStatus);
        Assert.AreEqual(5.75, repriced!.Price, 0.001);

        // Store 1 manager CANNOT edit product details (name/description require products.update_details -> 42501)
        var (detailStatus, _, rawBody) = await db.As("store_mgr_1").UpdateDetailsAsync(created.Id, "Hacked Name");
        Assert.AreEqual(HttpStatusCode.Forbidden, detailStatus);
        using var doc = JsonDocument.Parse(rawBody);
        Assert.AreEqual("42501", doc.RootElement.GetProperty("sqlstate").GetString());
        Assert.AreEqual("Access denied.", doc.RootElement.GetProperty("message").GetString());
        Assert.IsFalse(rawBody.Contains("ambit:", StringComparison.OrdinalIgnoreCase), "403 body must not leak raw Postgres error text.");
        Assert.IsFalse(rawBody.Contains("store_mgr_1", StringComparison.OrdinalIgnoreCase), "403 body must not leak internal principal ID.");

        // Store 1 manager CANNOT delete product (requires products.delete -> 42501)
        var deleteStatus = await db.As("store_mgr_1").DeleteProductAsync(created.Id);
        Assert.AreEqual(HttpStatusCode.Forbidden, deleteStatus);

        // Region manager CAN edit details and delete the product
        var (regionDetailStatus, renamed, _) = await db.As("region_mgr_west").UpdateDetailsAsync(created.Id, "Cold Brew Reserve");
        Assert.AreEqual(HttpStatusCode.OK, regionDetailStatus);
        Assert.AreEqual("Cold Brew Reserve", renamed!.Name);

        var regionDeleteStatus = await db.As("region_mgr_west").DeleteProductAsync(created.Id);
        Assert.AreEqual(HttpStatusCode.NoContent, regionDeleteStatus);
    }

    [TestMethod]
    public async Task KeysetPagination_UsesGistIndexAndNeverLeaksRows()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        var collectedIds = new List<long>();
        var collectedPrices = new List<double>();
        AmbitCursor? cursor = null;

        do
        {
            var page = await db.As("region_mgr_west").GetProductsPageAsync(pageSize: 3, cursor: cursor);
            collectedIds.AddRange(page.Items.Select(p => p.Id));
            collectedPrices.AddRange(page.Items.Select(p => p.Price));
            Assert.IsTrue(page.Items.All(p => p.StoreId == db.Store1Id || p.StoreId == db.Store2Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        Assert.AreEqual(8, collectedIds.Count);
        Assert.AreEqual(8, collectedIds.Distinct().Count());
        CollectionAssert.AreEqual(collectedPrices.OrderBy(p => p).ToList(), collectedPrices);
    }

    [TestMethod]
    public async Task ConcurrentPooledRequests_50ParallelRequestsAcrossPrincipals_ZeroPoolBleed()
    {
        await using var db = await RetailTestDb.CreateAsync();
        await db.SeedRetailAsync();

        var expectedByPrincipal = new Dictionary<string, HashSet<long>>
        {
            ["admin_1"] = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12],
            ["region_mgr_west"] = [1, 2, 3, 4, 5, 6, 7, 8],
            ["store_mgr_1"] = [1, 2, 3, 4, 5],
            ["store_mgr_3"] = [9, 10, 11, 12],
            ["guest_shared"] = [1],
            ["expired_user"] = []
        };
        var principals = expectedByPrincipal.Keys.ToArray();

        var tasks = Enumerable.Range(0, 50).Select(async i =>
        {
            if (i % 7 == 0)
            {
                // Mix in denied writes that trigger 42501 rollbacks on pooled connections.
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
                $"Principal bleed for {principal} at request #{i}: expected [{string.Join(",", expectedIds)}], got [{string.Join(",", actualIds)}]");
        });

        await Task.WhenAll(tasks);
    }
}
