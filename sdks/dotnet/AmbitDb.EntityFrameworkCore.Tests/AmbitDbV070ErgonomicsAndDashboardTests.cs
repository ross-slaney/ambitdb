using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;

namespace AmbitDb.EntityFrameworkCore.Tests;

[TestClass]
public sealed class AmbitDbV070ErgonomicsAndDashboardTests
{
    private sealed class V070Org : IAmbitResourceEntity
    {
        public Guid Id { get; set; }
        public string ResourceId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool IsActive { get; set; } = true;

        public string ResourceType => "org";
        public string? ParentResourceId => "root";
        public string ResourceName => Name;
        public bool IsResourceActive => IsActive;
    }

    private sealed class V070Checklist : IAmbitResourceEntity
    {
        public string Id { get; set; } = string.Empty;
        public Guid OrganizationId { get; set; }
        public string OrganizationResourceId { get; set; } = string.Empty;
        public string ResourceId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;

        public string ResourceType => "checklist";
        public string? ParentResourceId => OrganizationResourceId;
        public string ResourceName => Title;
    }

    private sealed class V070Section : IAmbitResourceEntity
    {
        public string Id { get; set; } = string.Empty;
        public string ChecklistId { get; set; } = string.Empty;
        public string ChecklistResourceId { get; set; } = string.Empty;
        public string ResourceId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;

        public string ResourceType => "section";
        public string? ParentResourceId => ChecklistResourceId;
        public string ResourceName => Title;
    }

    private sealed class V070Item : IAmbitResourceEntity
    {
        public long Id { get; set; }
        public string SectionId { get; set; } = string.Empty;
        public string SectionResourceId { get; set; } = string.Empty;
        public string ResourceId { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public int SortOrder { get; set; }

        public string ResourceType => "item";
        public string? ParentResourceId => SectionResourceId;
        public string ResourceName => Text;
    }

    private sealed class V070BorrowedComment : IHasResourceId
    {
        public long Id { get; set; }
        public string ResourceId { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
    }

    private sealed class V070NonOwningTag : IAmbitResourceEntity
    {
        public long Id { get; set; }
        public string ResourceId { get; set; } = string.Empty;
        public string ParentResId { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;

        public string ResourceType => "item";
        public string? ParentResourceId => ParentResId;
    }

    private sealed class V070DbContext(DbContextOptions<V070DbContext> options) : DbContext(options)
    {
        public DbSet<V070Org> Orgs => Set<V070Org>();
        public DbSet<V070Checklist> Checklists => Set<V070Checklist>();
        public DbSet<V070Section> Sections => Set<V070Section>();
        public DbSet<V070Item> Items => Set<V070Item>();
        public DbSet<V070BorrowedComment> Comments => Set<V070BorrowedComment>();
        public DbSet<V070NonOwningTag> NonOwningTags => Set<V070NonOwningTag>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.AddAmbitCatalog();

            modelBuilder.Entity<V070Org>(b =>
            {
                b.ToTable("Orgs", "v070");
                b.HasKey(x => x.Id);
                b.HasIndex(x => x.ResourceId).IsUnique();
                b.HasAmbitResource(x => x.ResourceId, resourceType: "org", allowedParents: ["root"]);
            });

            modelBuilder.Entity<V070Checklist>(b =>
            {
                b.ToTable("Checklists", "v070");
                b.HasKey(x => x.Id);
                b.HasIndex(x => x.ResourceId).IsUnique();
                b.HasAmbitResource(x => x.ResourceId, resourceType: "checklist", allowedParents: ["org"]);
            });

            modelBuilder.Entity<V070Section>(b =>
            {
                b.ToTable("Sections", "v070");
                b.HasKey(x => x.Id);
                b.HasIndex(x => x.ResourceId).IsUnique();
                b.HasAmbitResource(x => x.ResourceId, resourceType: "section", allowedParents: ["checklist"]);
            });

            modelBuilder.Entity<V070Item>(b =>
            {
                b.ToTable("Items", "v070");
                b.HasKey(x => x.Id);
                b.HasIndex(x => new { x.SortOrder, x.Id });
                b.HasAmbitResource(x => x.ResourceId, resourceType: "item", allowedParents: ["section"]);
            });

            modelBuilder.Entity<V070BorrowedComment>(b =>
            {
                b.ToTable("Comments", "v070");
                b.HasKey(x => x.Id);
                b.HasAmbitResource(x => x.ResourceId);
            });

            modelBuilder.Entity<V070NonOwningTag>(b =>
            {
                b.ToTable("NonOwningTags", "v070");
                b.HasKey(x => x.Id);
                b.HasAmbitResource(x => x.ResourceId, resourceType: "item", ownsResource: false);
            });
        }
    }

    private static V070DbContext CreateV070Context(string connectionString)
    {
        var options = new DbContextOptionsBuilder<V070DbContext>()
            .UseNpgsql(connectionString)
            .UseAmbitDb()
            .Options;
        return new V070DbContext(options);
    }

    private static async Task BootstrapV070SchemaAsync(V070DbContext db)
    {
        await db.Database.ExecuteSqlRawAsync("CREATE EXTENSION IF NOT EXISTS pg_ambit; CREATE SCHEMA IF NOT EXISTS v070;");
        await db.Database.EnsureCreatedAsync();

        await db.SeedAmbitAsync(seed =>
        {
            seed.ResourceType("root", "Global Root", [])
                .ResourceType("org", "Organization", ["root"])
                .ResourceType("checklist", "Checklist", ["org"])
                .ResourceType("section", "Checklist Section", ["checklist"])
                .ResourceType("item", "Checklist Item", ["section"]);

            seed.Permission("tenant.billing", "Manage global billing", resourceType: "root")
                .Permission("orgs.read", "Read organizations", resourceType: "org")
                .Permission("checklists.read", "Read checklists", resourceType: "checklist")
                .Permission("items.read", "Read items", resourceType: "item")
                .Permission("items.edit", "Edit items", resourceType: "item")
                .Permission("items.delete", "Delete items", resourceType: "item");

            seed.Role("platform_admin", "Platform Admin")
                .Can("tenant.billing", "orgs.read", "checklists.read", "items.read", "items.edit", "items.delete");

            seed.Role("org_editor", "Organization Editor")
                .Can("orgs.read", "checklists.read")
                .Can("items.read", "items.edit");

            seed.Role("item_viewer", "Item Viewer")
                .Can("items.read");

            seed.EnsureRootResource(rootId: "root", rootType: "root", name: "Platform Root");
        });

        // Re-run SeedAmbitAsync to verify 100% idempotency
        await db.SeedAmbitAsync(seed =>
        {
            seed.ResourceType("org", "Organization", ["root"]);
            seed.Permission("items.edit", "Edit items", resourceType: "item");
            seed.Role("item_viewer", "Item Viewer").Can("items.read");
            seed.EnsureRootResource("root", "root", "Platform Root");
        });

        // Add strict SQL FK constraints to ambit.resources(id) so PreSave (add before insert)
        // and PostSave (delete after domain delete) ordering are enforced by PostgreSQL!
        await db.Database.ExecuteSqlRawAsync(
            """
            ALTER TABLE v070."Orgs" ADD CONSTRAINT fk_v070_orgs_res FOREIGN KEY ("ResourceId") REFERENCES ambit.resources(id);
            ALTER TABLE v070."Checklists" ADD CONSTRAINT fk_v070_chk_res FOREIGN KEY ("ResourceId") REFERENCES ambit.resources(id);
            ALTER TABLE v070."Sections" ADD CONSTRAINT fk_v070_sec_res FOREIGN KEY ("ResourceId") REFERENCES ambit.resources(id);
            ALTER TABLE v070."Items" ADD CONSTRAINT fk_v070_item_res FOREIGN KEY ("ResourceId") REFERENCES ambit.resources(id);
            ALTER TABLE v070."Comments" ADD CONSTRAINT fk_v070_cmt_res FOREIGN KEY ("ResourceId") REFERENCES ambit.resources(id);
            """);
    }

    [TestMethod]
    public async Task IAmbitResourceEntity_SingleSaveChangesTopologicalAdd_Deduplication_ReparentMove_AndChildBeforeParentDelete()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync(seedSchema: false);
        await using var db = CreateV070Context(testDb.AdminConnectionString);
        await BootstrapV070SchemaAsync(db);

        var org1Id = Guid.NewGuid();
        var org2Id = Guid.NewGuid();

        var org1 = new V070Org { Id = org1Id, ResourceId = "org:acme", Name = "Acme Org" };
        var org2 = new V070Org { Id = org2Id, ResourceId = "org:globex", Name = "Globex Org" };
        var chk = new V070Checklist
        {
            Id = "chk_1",
            OrganizationId = org1Id,
            OrganizationResourceId = "org:acme",
            ResourceId = "chk::001",
            Title = "Opening Checklist"
        };
        var sec = new V070Section
        {
            Id = "sec_1",
            ChecklistId = "chk_1",
            ChecklistResourceId = "chk::001",
            ResourceId = "sec::001",
            Title = "Kitchen Prep"
        };
        var item1 = new V070Item
        {
            Id = 1,
            SectionId = "sec_1",
            SectionResourceId = "sec::001",
            ResourceId = "chk_item::001",
            Text = "Check walk-in cooler temp",
            SortOrder = 10
        };
        var item2 = new V070Item
        {
            Id = 2,
            SectionId = "sec_1",
            SectionResourceId = "sec::001",
            ResourceId = "chk_item::002",
            Text = "Sanitize prep tables",
            SortOrder = 20
        };

        // Intentionally add leaves BEFORE parents + duplicate explicit EnsureResource on org:globex!
        db.Items.AddRange(item1, item2);
        db.Sections.Add(sec);
        db.Checklists.Add(chk);
        db.Orgs.AddRange(org1, org2);
        db.EnsureResource("org:globex", "org", parentId: "root", name: "Globex Explicit Name");

        db.Comments.Add(new V070BorrowedComment { Id = 1, ResourceId = "chk_item::001", Body = "Looks good!" });
        db.NonOwningTags.Add(new V070NonOwningTag { Id = 1, ResourceId = "chk_item::001", ParentResId = "sec::001", Label = "urgent" });

        db.GrantRole("user:acme_mgr", "org:acme", "org_editor");
        db.GrantRole("user:globex_mgr", "org:globex", "org_editor");

        await db.SaveChangesAsync();

        // Explicit EnsureResource won deduplication for org:globex while org:acme used IAmbitResourceEntity.ResourceName
        var globexRes = await db.AmbitResources().SingleAsync(r => r.Id == "org:globex");
        Assert.AreEqual("Globex Explicit Name", globexRes.Name);

        var acmeVisible = await db.Items
            .OrderBy(i => i.SortOrder)
            .ToAmbitPageAsync("user:acme_mgr", "items.read", pageSize: 10);
        Assert.AreEqual(2, acmeVisible.Items.Count);
        Assert.AreEqual(0, (await db.Items.OrderBy(i => i.SortOrder).ToAmbitPageAsync("user:globex_mgr", "items.read", pageSize: 10)).Items.Count);

        // Reparent chk::001 from org:acme to org:globex simply by mutating the C# entity and calling SaveChangesAsync!
        chk.OrganizationId = org2Id;
        chk.OrganizationResourceId = "org:globex";
        chk.Title = "Moved Opening Checklist";
        await db.SaveChangesAsync();

        var movedChkRes = await db.AmbitResources().SingleAsync(r => r.Id == "chk::001");
        Assert.AreEqual("org:globex", movedChkRes.ParentId);
        Assert.AreEqual("Moved Opening Checklist", movedChkRes.Name);

        // Subtree Euler intervals & composite _ambit_ck_* indexes rebalanced automatically!
        Assert.AreEqual(0, (await db.Items.OrderBy(i => i.SortOrder).ToAmbitPageAsync("user:acme_mgr", "items.read", pageSize: 10)).Items.Count);
        Assert.AreEqual(2, (await db.Items.OrderBy(i => i.SortOrder).ToAmbitPageAsync("user:globex_mgr", "items.read", pageSize: 10)).Items.Count);

        // Deleting IHasResourceId (Comment) and ownsResource:false (NonOwningTag) MUST NOT delete chk_item::001!
        var cmt = await db.Comments.SingleAsync();
        var tag = await db.NonOwningTags.SingleAsync();
        db.Comments.Remove(cmt);
        db.NonOwningTags.Remove(tag);
        await db.SaveChangesAsync();
        Assert.IsTrue(await db.AmbitResources().AnyAsync(r => r.Id == "chk_item::001"));

        // Delete entire 4-level hierarchy in parent-before-child tracker order in a SINGLE SaveChangesAsync:
        // PostSave deletes ambit.resources in child-before-parent order AFTER domain rows are deleted!
        db.Orgs.Remove(org2);
        db.Checklists.Remove(chk);
        db.Sections.Remove(sec);
        db.Items.RemoveRange(item1, item2);
        await db.SaveChangesAsync();

        var remainingIds = await db.AmbitResources().Select(r => r.Id).ToListAsync();
        CollectionAssert.AreEquivalent(new[] { "root", "org:acme" }, remainingIds);
    }

    [TestMethod]
    public async Task HasCapabilityAsync_TraceAccessAsync_AndCustomRolePermissionBoundaryValidation()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync(seedSchema: false);
        await using var db = CreateV070Context(testDb.AdminConnectionString);
        await BootstrapV070SchemaAsync(db);

        var org = new V070Org { Id = Guid.NewGuid(), ResourceId = "org:alpha", Name = "Alpha" };
        var chk = new V070Checklist { Id = "c1", OrganizationId = org.Id, OrganizationResourceId = "org:alpha", ResourceId = "chk:alpha1", Title = "Alpha Check" };
        var sec = new V070Section { Id = "s1", ChecklistId = "c1", ChecklistResourceId = "chk:alpha1", ResourceId = "sec:alpha1", Title = "Alpha Sec" };
        var item = new V070Item { Id = 10, SectionId = "s1", SectionResourceId = "sec:alpha1", ResourceId = "item:alpha10", Text = "Verify Locks", SortOrder = 1 };

        db.Orgs.Add(org);
        db.Checklists.Add(chk);
        db.Sections.Add(sec);
        db.Items.Add(item);

        // Nested group hierarchy: user:dana -> grp:squad_west -> grp:ops_leads -> granted org_editor on org:alpha
        db.AddGroupMember("grp:squad_west", "user:dana");
        db.AddGroupMember("grp:ops_leads", "grp:squad_west");
        db.GrantRole("grp:ops_leads", "org:alpha", "org_editor");

        // Direct grant on item:alpha10
        db.GrantRole("user:direct_bob", "item:alpha10", "item_viewer");

        // Platform admin on root
        db.GrantRole("user:root_admin", "root", "platform_admin");

        // Expired grant on org:alpha
        db.GrantRole(
            "user:expired_sam",
            "org:alpha",
            "org_editor",
            validFrom: DateTimeOffset.UtcNow.AddDays(-5),
            validUntil: DateTimeOffset.UtcNow.AddMinutes(-1));

        await db.SaveChangesAsync();

        // 1. HasCapabilityAsync
        Assert.IsTrue(await db.HasCapabilityAsync("user:root_admin", "tenant.billing", "root"));
        Assert.IsFalse(await db.HasCapabilityAsync("user:dana", "tenant.billing", "root"));
        Assert.IsTrue(await db.HasCapabilityAsync("user:dana", "items.edit", "root"));
        Assert.IsFalse(await db.HasCapabilityAsync("user:direct_bob", "items.edit", "root"));
        Assert.IsTrue(await db.HasCapabilityAsync("user:direct_bob", "items.read", "root"));

        // 2. TraceAccessAsync — Direct Grant
        var bobTrace = await db.TraceAccessAsync("user:direct_bob", "items.read", "item:alpha10");
        Assert.IsTrue(bobTrace.Allowed);
        Assert.IsNull(bobTrace.DenialReason);
        Assert.IsTrue(bobTrace.ResourceExists);
        Assert.IsTrue(bobTrace.ResourceIsActive);
        Assert.AreEqual("item", bobTrace.ResourceType);
        Assert.AreEqual("item", bobTrace.PermissionExpectedResourceType);
        Assert.AreEqual(5, bobTrace.AncestorChain.Count);
        CollectionAssert.AreEqual(
            new[] { "root", "org:alpha", "chk:alpha1", "sec:alpha1", "item:alpha10" },
            bobTrace.AncestorChain.Select(a => a.ResourceId).ToArray());
        Assert.AreEqual(1, bobTrace.MatchingGrants.Count);
        Assert.IsTrue(bobTrace.MatchingGrants[0].IsDirectGrant);
        Assert.IsNull(bobTrace.MatchingGrants[0].ViaGroupId);
        Assert.AreEqual("item:alpha10", bobTrace.MatchingGrants[0].GrantedOnResourceId);

        // 3. TraceAccessAsync — Transitive Group-Inherited Grant
        var danaTrace = await db.TraceAccessAsync("user:dana", "items.edit", "item:alpha10");
        Assert.IsTrue(danaTrace.Allowed);
        CollectionAssert.AreEquivalent(new[] { "grp:squad_west", "grp:ops_leads" }, danaTrace.EffectiveGroups.ToList());
        Assert.AreEqual(1, danaTrace.MatchingGrants.Count);
        Assert.IsFalse(danaTrace.MatchingGrants[0].IsDirectGrant);
        Assert.AreEqual("grp:ops_leads", danaTrace.MatchingGrants[0].ViaGroupId);
        Assert.AreEqual("org:alpha", danaTrace.MatchingGrants[0].GrantedOnResourceId);

        // 4. TraceAccessAsync — Denied Reasons (missing permission, expired grant, deactivated ancestor, missing resource)
        var bobEditDenied = await db.TraceAccessAsync("user:direct_bob", "items.delete", "item:alpha10");
        Assert.IsFalse(bobEditDenied.Allowed);
        Assert.AreEqual(0, bobEditDenied.MatchingGrants.Count);
        StringAssert.Contains(bobEditDenied.DenialReason!, "No active grant");

        var samExpiredTrace = await db.TraceAccessAsync("user:expired_sam", "items.edit", "item:alpha10");
        Assert.IsFalse(samExpiredTrace.Allowed);
        StringAssert.Contains(samExpiredTrace.DenialReason!, "expired");

        org.IsActive = false;
        await db.SaveChangesAsync();

        var danaInactiveAncTrace = await db.TraceAccessAsync("user:dana", "items.edit", "item:alpha10");
        Assert.IsFalse(danaInactiveAncTrace.Allowed);
        StringAssert.Contains(danaInactiveAncTrace.DenialReason!, "org:alpha");

        org.IsActive = true;
        await db.SaveChangesAsync();

        var missingResTrace = await db.TraceAccessAsync("user:dana", "items.read", "item:does_not_exist");
        Assert.IsFalse(missingResTrace.Allowed);
        Assert.IsFalse(missingResTrace.ResourceExists);

        // 5. Scoped Custom Role Helpers (UpsertRoleAsync + boundary enforcement + DeleteRoleAsync)
        var tenantAllowedBoundary = new[] { "orgs.read", "checklists.read", "items.read", "items.edit" };

        var boundaryEx = await Assert.ThrowsAsync<AmbitPermissionBoundaryException>(async () =>
        {
            await db.UpsertRoleAsync(
                roleKey: "org:alpha:rogue_role",
                permissions: ["items.read", "tenant.billing"],
                displayName: "Rogue Escalation Role",
                allowedPermissionsBoundary: tenantAllowedBoundary);
        });
        CollectionAssert.AreEqual(new[] { "tenant.billing" }, boundaryEx.DisallowedPermissions.ToArray());
        Assert.IsFalse(await db.AmbitRoles().AnyAsync(r => r.Id == "org:alpha:rogue_role"));

        await db.UpsertRoleAsync(
            roleKey: "org:alpha:auditor",
            permissions: ["orgs.read", "checklists.read", "items.read"],
            displayName: "Alpha Auditor",
            allowedPermissionsBoundary: tenantAllowedBoundary);

        db.GrantRole("user:custom_auditor", "org:alpha", "org:alpha:auditor");
        await db.SaveChangesAsync();

        Assert.IsTrue(await db.AllowsAsync("user:custom_auditor", "items.read", "item:alpha10"));
        Assert.IsFalse(await db.AllowsAsync("user:custom_auditor", "items.edit", "item:alpha10"));

        var deletedCount = await db.DeleteRoleAsync("org:alpha:auditor");
        Assert.AreEqual(1, deletedCount);
        Assert.AreEqual(0, await db.DeleteRoleAsync("org:alpha:auditor"));
        Assert.IsFalse(await db.AllowsAsync("user:custom_auditor", "items.read", "item:alpha10"));
    }

    [TestMethod]
    public async Task MapAmbitDashboard_FailClosedOutsideDevelopment_IframeCspHeaders_AndAllJsonEndpoints()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync(seedSchema: false);
        await using (var setupDb = CreateV070Context(testDb.AdminConnectionString))
        {
            await BootstrapV070SchemaAsync(setupDb);
            setupDb.Orgs.Add(new V070Org { Id = Guid.NewGuid(), ResourceId = "org:dash", Name = "Dashboard Org" });
            setupDb.AddGroupMember("grp:dash_admins", "user:dash_alice");
            setupDb.GrantRole("grp:dash_admins", "org:dash", "org_editor");
            await setupDb.SaveChangesAsync();
        }

        // 1. Default AuthorizationCallback == null in Production MUST fail closed with 403 Forbidden!
        await using (var prodApp = CreateDashboardTestApp(
            testDb.AdminConnectionString,
            environmentName: Environments.Production,
            configureDashboard: null))
        {
            await prodApp.StartAsync();
            using var prodClient = prodApp.GetTestClient();
            Assert.AreEqual(HttpStatusCode.Forbidden, (await prodClient.GetAsync("/ambit")).StatusCode);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await prodClient.GetAsync("/ambit/api/tree")).StatusCode);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await prodClient.GetAsync("/ambit/api/principals")).StatusCode);
        }

        // 2. Default AuthorizationCallback == null in Development allows access (200 OK)
        await using (var devApp = CreateDashboardTestApp(
            testDb.AdminConnectionString,
            environmentName: Environments.Development,
            configureDashboard: null))
        {
            await devApp.StartAsync();
            using var devClient = devApp.GetTestClient();
            Assert.AreEqual(HttpStatusCode.OK, (await devClient.GetAsync("/ambit")).StatusCode);
        }

        // 3. Production with explicit AuthorizationCallback + FrameAncestors + CrossOriginIsolationHeaders
        await using (var customApp = CreateDashboardTestApp(
            testDb.AdminConnectionString,
            environmentName: Environments.Production,
            configureDashboard: opts =>
            {
                opts.Title = "ChecklistSquad Security Console";
                opts.FrameAncestors = "'self' https://admin.checklistsquad.example";
                opts.EnableCrossOriginIsolationHeaders = true;
                opts.AuthorizationCallback = http =>
                    Task.FromResult(http.Request.Headers["X-Admin-Token"] == "secret-ok");
            }))
        {
            await customApp.StartAsync();
            using var unauthClient = customApp.GetTestClient();
            Assert.AreEqual(HttpStatusCode.Forbidden, (await unauthClient.GetAsync("/ambit")).StatusCode);

            using var adminClient = customApp.GetTestClient();
            adminClient.DefaultRequestHeaders.Add("X-Admin-Token", "secret-ok");

            var htmlResp = await adminClient.GetAsync("/ambit");
            Assert.AreEqual(HttpStatusCode.OK, htmlResp.StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await adminClient.GetAsync("/ambit/")).StatusCode);
            var html = await htmlResp.Content.ReadAsStringAsync();
            StringAssert.Contains(html, "ChecklistSquad Security Console");

            var csp = string.Join(" ", htmlResp.Headers.GetValues("Content-Security-Policy"));
            StringAssert.Contains(csp, "frame-ancestors 'self' https://admin.checklistsquad.example");
            StringAssert.Contains(csp, "script-src 'nonce-");
            Assert.AreEqual("require-corp", string.Join("", htmlResp.Headers.GetValues("Cross-Origin-Embedder-Policy")));
            Assert.AreEqual("same-site", string.Join("", htmlResp.Headers.GetValues("Cross-Origin-Resource-Policy")));

            // /api/tree (root + children + search)
            using var treeDoc = JsonDocument.Parse(await adminClient.GetStringAsync("/ambit/api/tree"));
            Assert.IsTrue(treeDoc.RootElement.GetProperty("stats").GetProperty("totalResources").GetInt64() >= 2);
            Assert.AreEqual("root", treeDoc.RootElement.GetProperty("nodes")[0].GetProperty("id").GetString());

            using var childDoc = JsonDocument.Parse(await adminClient.GetStringAsync("/ambit/api/tree?parentId=root"));
            Assert.AreEqual("org:dash", childDoc.RootElement.GetProperty("nodes")[0].GetProperty("id").GetString());

            // /api/resource?id=org:dash
            using var resDoc = JsonDocument.Parse(await adminClient.GetStringAsync("/ambit/api/resource?id=org:dash"));
            Assert.AreEqual("Dashboard Org", resDoc.RootElement.GetProperty("resource").GetProperty("name").GetString());
            Assert.AreEqual(2, resDoc.RootElement.GetProperty("ancestors").GetArrayLength());
            Assert.AreEqual(1, resDoc.RootElement.GetProperty("grants").GetArrayLength());

            // /api/principals & /api/principal?id=...
            using var princListDoc = JsonDocument.Parse(await adminClient.GetStringAsync("/ambit/api/principals?type=user"));
            Assert.IsTrue(princListDoc.RootElement.GetProperty("items").GetArrayLength() >= 1);

            using var aliceDoc = JsonDocument.Parse(await adminClient.GetStringAsync("/ambit/api/principal?id=user:dash_alice"));
            Assert.AreEqual("grp:dash_admins", aliceDoc.RootElement.GetProperty("effectiveGroups")[0].GetString());
            Assert.AreEqual(1, aliceDoc.RootElement.GetProperty("inheritedGroupGrants").GetArrayLength());

            // /api/roles
            using var rolesDoc = JsonDocument.Parse(await adminClient.GetStringAsync("/ambit/api/roles"));
            Assert.IsTrue(rolesDoc.RootElement.GetProperty("roles").GetArrayLength() >= 3);
            Assert.IsTrue(rolesDoc.RootElement.GetProperty("resourceTypes").GetArrayLength() >= 5);

            // /api/trace (400 on missing params, 200 on valid trace)
            Assert.AreEqual(HttpStatusCode.BadRequest, (await adminClient.GetAsync("/ambit/api/trace?principalId=user:dash_alice")).StatusCode);

            var trace = await adminClient.GetFromJsonAsync<AmbitAccessTrace>(
                "/ambit/api/trace?principalId=user:dash_alice&permission=orgs.read&resourceId=org:dash");
            Assert.IsNotNull(trace);
            Assert.IsTrue(trace.Allowed);
            Assert.AreEqual("grp:dash_admins", trace.MatchingGrants[0].ViaGroupId);
        }
    }

    private static WebApplication CreateDashboardTestApp(
        string connectionString,
        string environmentName,
        Action<AmbitDashboardOptions>? configureDashboard)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = environmentName
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<V070DbContext>(opts =>
            opts.UseNpgsql(connectionString).UseAmbitDb());

        var app = builder.Build();
        app.MapAmbitDashboard<V070DbContext>("/ambit", configureDashboard);
        return app;
    }
}
