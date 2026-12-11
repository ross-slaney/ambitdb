using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;

namespace AmbitDb.EntityFrameworkCore.Tests;

[TestClass]
public sealed class AmbitDbV060Track1AndLoginsTests
{
    public enum Track1Status
    {
        Archived = 0,
        Completed = 1,
        InProgress = 2
    }

    private sealed class Track1Org
    {
        public Guid Id { get; set; }
        public string ResourceId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public List<Track1Checklist> Checklists { get; set; } = [];
    }

    private sealed class Track1Checklist
    {
        public string Id { get; set; } = string.Empty;
        public Guid OrganizationId { get; set; }
        public Track1Org Organization { get; set; } = null!;
        public string ResourceId { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public Track1Status Status { get; set; } = Track1Status.InProgress;
        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class Track1OwnedNote
    {
        public long Id { get; set; }
        public Guid OrganizationId { get; set; }
        public string? ResourceId { get; set; }
        public string Title { get; set; } = string.Empty;
    }

    private sealed class Track2ScopedItem
    {
        public long Id { get; set; }
        public string ResourceId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class Track1AppDbContext(DbContextOptions<Track1AppDbContext> options) : DbContext(options)
    {
        public DbSet<Track1Org> Organizations => Set<Track1Org>();
        public DbSet<Track1Checklist> Checklists => Set<Track1Checklist>();
        public DbSet<Track1OwnedNote> OwnedNotes => Set<Track1OwnedNote>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.AddAmbitCatalog();

            modelBuilder.Entity<Track1Org>(b =>
            {
                b.ToTable("Organizations", "track1");
                b.HasKey(x => x.Id);
                b.HasIndex(x => x.ResourceId).IsUnique();
                b.HasAmbitResource(
                    resourceColumn: x => x.ResourceId,
                    resourceType: "org",
                    ownsResource: false);
            });

            modelBuilder.Entity<Track1Checklist>(b =>
            {
                b.ToTable("Checklists", "track1");
                b.HasKey(x => x.Id);
                b.Property(x => x.Code).IsRequired();
                b.Property(x => x.Title).IsRequired();
                b.Property(x => x.ResourceId).IsRequired();
                b.Property(x => x.Status).HasConversion<string>();
                b.HasIndex(x => x.Code).IsUnique();
                b.HasIndex(x => new { x.Status, x.CreatedAt, x.Id }).IsDescending(true, true, true);
                b.HasIndex(x => new { x.Title, x.Id });
                b.HasOne(x => x.Organization)
                    .WithMany(o => o.Checklists)
                    .HasForeignKey(x => x.OrganizationId);
                b.HasAmbitResource(
                    resourceColumn: x => x.ResourceId,
                    resourceType: "checklist",
                    ownsResource: false,
                    parentColumn: x => x.OrganizationId);
            });

            modelBuilder.Entity<Track1OwnedNote>(b =>
            {
                b.ToTable("OwnedNotes", "track1");
                b.HasKey(x => x.Id);
                b.Property(x => x.Id).ValueGeneratedOnAdd();
                b.Property(x => x.ResourceId).ValueGeneratedOnAddOrUpdate();
                b.HasIndex(x => new { x.Title, x.Id });
                b.HasOne<Track1Org>()
                    .WithMany()
                    .HasForeignKey(x => x.OrganizationId);
                b.HasAmbitResource(
                    resourceColumn: x => x.ResourceId,
                    resourceType: "note",
                    ownsResource: true,
                    parentColumn: x => x.OrganizationId);
            });
        }
    }

    private sealed class Track2ScopedDbContext(DbContextOptions<Track2ScopedDbContext> options) : DbContext(options)
    {
        public DbSet<Track2ScopedItem> Items => Set<Track2ScopedItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Track2ScopedItem>(b =>
            {
                b.ToTable("scoped_items", "track2");
                b.HasKey(x => x.Id);
                b.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                b.Property(x => x.ResourceId).HasColumnName("resource_id");
                b.Property(x => x.Title).HasColumnName("title");
                b.Property(x => x.CreatedAt).HasColumnName("created_at");
                b.HasIndex(x => new { x.CreatedAt, x.Id }).IsDescending(true, true);
            });
        }
    }

    private sealed class SqlCaptureInterceptor : DbCommandInterceptor
    {
        public int SetPrincipalCallCount;
        public string? LastSelectCommandText;
        public List<NpgsqlParameter> LastSelectParameters { get; } = [];

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Inspect(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Inspect(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            Inspect(command);
            return base.NonQueryExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Inspect(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Inspect(DbCommand command)
        {
            if (command.CommandText.Contains("set_principal", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref SetPrincipalCallCount);

            if (command.CommandText.Contains("ambit.visible", StringComparison.OrdinalIgnoreCase))
            {
                LastSelectCommandText = command.CommandText;
                LastSelectParameters.Clear();
                foreach (DbParameter p in command.Parameters)
                {
                    if (p is NpgsqlParameter npg)
                        LastSelectParameters.Add(npg.Clone());
                }
            }
        }
    }

    [TestMethod]
    public void AddAmbitCatalog_ExcludesCatalogTablesFromDdl_AndMigrationBuilderEmitsIndexTable()
    {
        var opts = new DbContextOptionsBuilder<Track1AppDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=offline_ddl_check;Username=postgres")
            .UseAmbitDb()
            .Options;

        using var db = new Track1AppDbContext(opts);
        var ddl = db.Database.GenerateCreateScript();

        StringAssert.Contains(ddl, "\"Organizations\"");
        StringAssert.Contains(ddl, "\"Checklists\"");
        Assert.IsFalse(
            ddl.Contains("CREATE TABLE ambit.", StringComparison.OrdinalIgnoreCase)
            || ddl.Contains("CREATE TABLE \"ambit\".", StringComparison.OrdinalIgnoreCase),
            $"Expected AddAmbitCatalog() tables to be excluded from DDL, but got:\n{ddl}");

        // Verify AsAmbitPageQuery translates AmbitDbFunctions.Visible cleanly to ambit.visible(...)
        var querySql = db.Checklists
            .AsNoTracking()
            .Where(x => x.Status == Track1Status.InProgress)
            .OrderByDescending(x => x.Status)
            .ThenByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .AsAmbitPageQuery("usr_maya", "CHECKLIST_VIEW", pageSize: 20)
            .ToQueryString();

        StringAssert.Contains(querySql, "ambit.visible");

        var mb = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        mb.AmbitIndexTable("track1.\"Checklists\"", "ResourceId", "checklist", ownsResource: false, parentColumn: "OrganizationId");
        var op = mb.Operations.OfType<SqlOperation>().Single();
        StringAssert.Contains(op.Sql, "ambit.index_table");
    }

    private sealed class MinimalNoCatalogContext(DbContextOptions<MinimalNoCatalogContext> options) : DbContext(options)
    {
        public DbSet<Track2ScopedItem> Items => Set<Track2ScopedItem>();
    }

    [TestMethod]
    public void UseAmbitDb_AutoTranslatesVisibleAndAllows_WithoutAddAmbitCatalog_AndBuildsLoginConnStr()
    {
        var opts = new DbContextOptionsBuilder<MinimalNoCatalogContext>()
            .UseNpgsql("Host=127.0.0.1;Database=offline_minimal;Username=postgres")
            .UseAmbitDb()
            .Options;

        using var db = new MinimalNoCatalogContext(opts);

        var singleVisibleSql = db.Items
            .AsNoTracking()
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .AsAmbitPageQuery("usr_maya", "items.read", pageSize: 10)
            .ToQueryString();
        StringAssert.Contains(singleVisibleSql, "ambit.visible");

        var principals = new[] { "usr_maya", "grp_ops" };
        var arrayVisibleSql = db.Items
            .AsNoTracking()
            .WhereAmbitVisible(principals, "items.read")
            .Where(x => AmbitDbFunctions.Allows("usr_maya", "items.edit", x.ResourceId))
            .OrderBy(x => x.Id)
            .ToQueryString();
        StringAssert.Contains(arrayVisibleSql, "ambit.visible");
        StringAssert.Contains(arrayVisibleSql, "ambit.allows");

        var login = new AmbitPrincipalLogin("ambit_p_usr_alice", "s3cr3t-p@ss!", "usr_alice", "org::acme");
        var built = login.BuildConnectionString("Host=db.ambitdb.com;Port=5432;Database=app;Username=postgres;Password=root");
        var parsed = new NpgsqlConnectionStringBuilder(built);
        Assert.AreEqual("ambit_p_usr_alice", parsed.Username);
        Assert.AreEqual("s3cr3t-p@ss!", parsed.Password);
        Assert.AreEqual("db.ambitdb.com", parsed.Host);
        Assert.AreEqual("app", parsed.Database);
        Assert.IsTrue(parsed.NoResetOnClose);
    }

    [TestMethod]
    public async Task Track1Stateless_CatalogUoW_AutoPrincipals_GroupInheritance_Expiration_AndAtomicRollback()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync(seedSchema: false);
        var sqlCapture = new SqlCaptureInterceptor();

        var options = new DbContextOptionsBuilder<Track1AppDbContext>()
            .UseNpgsql(testDb.AdminConnectionString)
            .UseAmbitDb()
            .AddInterceptors(sqlCapture)
            .Options;

        await using (var setupDb = new Track1AppDbContext(options))
        {
            await using (var raw = new NpgsqlConnection(testDb.AdminConnectionString))
            {
                await raw.OpenAsync();
                await using var extCmd = new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS pg_ambit;", raw);
                await extCmd.ExecuteNonQueryAsync();
            }

            await setupDb.Database.EnsureCreatedAsync();
            await setupDb.EnsureAmbitSchemaAsync();

            await setupDb.DefineRoleAsync(
                "org_admin",
                ["ORG_VIEW", "CHECKLIST_VIEW", "CHECKLIST_EDIT", "CHECKLIST_ASSIGN", "NOTE_VIEW"],
                "Organization Admin");
            await setupDb.DefineRoleAsync(
                "squad_member",
                ["CHECKLIST_VIEW", "NOTE_VIEW"],
                "Squad Member");
            await setupDb.DefineRoleAsync(
                "checklist_assignee",
                ["CHECKLIST_VIEW", "CHECKLIST_EDIT"],
                "Checklist Assignee");
        }

        var orgAcmeId = Guid.Parse("10000000-0000-4000-8000-000000000001");
        var orgGlobexId = Guid.Parse("20000000-0000-4000-8000-000000000002");

        // 1. Atomic same-transaction creation of resources + domain entities + auto-created principals + grants
        await using (var db = new Track1AppDbContext(options))
        {
            db.EnsureResource("org::acme", "org", parentId: null, name: "Acme Corp");
            db.EnsureResource("org::globex", "org", parentId: null, name: "Globex Corp");
            db.EnsureResource("chk::acme_1", "checklist", parentId: "org::acme", name: "Kitchen Opening");
            db.EnsureResource("chk::globex_1", "checklist", parentId: "org::globex", name: "Globex Audit");

            db.Organizations.AddRange(
                new Track1Org { Id = orgAcmeId, ResourceId = "org::acme", Name = "Acme Corp" },
                new Track1Org { Id = orgGlobexId, ResourceId = "org::globex", Name = "Globex Corp" });

            db.Checklists.AddRange(
                new Track1Checklist
                {
                    Id = "c_acme_1",
                    OrganizationId = orgAcmeId,
                    ResourceId = "chk::acme_1",
                    Code = "ACME-001",
                    Title = "Kitchen Opening",
                    Status = Track1Status.InProgress,
                    CreatedAt = new DateTimeOffset(2026, 6, 1, 8, 0, 0, TimeSpan.Zero)
                },
                new Track1Checklist
                {
                    Id = "c_globex_1",
                    OrganizationId = orgGlobexId,
                    ResourceId = "chk::globex_1",
                    Code = "GLBX-001",
                    Title = "Globex Audit",
                    Status = Track1Status.InProgress,
                    CreatedAt = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.Zero)
                });

            // Notice usr_idp_alice, grp_squad_kitchen, and usr_idp_maya were NEVER pre-created in ambit.principals!
            var aliceGrant = db.GrantRole("usr_idp_alice", "org::acme", "org_admin");
            db.AddGroupMember("grp_squad_kitchen", "usr_idp_maya");
            var squadGrant = db.GrantRole("grp_squad_kitchen", "org::acme", "squad_member");
            squadGrant.ValidFrom = DateTimeOffset.UtcNow.AddMinutes(-10);

            await db.SaveChangesAsync();

            Assert.IsFalse(string.IsNullOrWhiteSpace(aliceGrant.GrantId));
            Assert.IsFalse(string.IsNullOrWhiteSpace(squadGrant.GrantId));
        }

        // 2. Test owns_resource = true table (OwnedNotes) where INSERT creates ambit.resources row via trigger
        //    and GrantRole in the SAME SaveChangesAsync grants access on that newly created resource!
        await using (var db = new Track1AppDbContext(options))
        {
            var note = new Track1OwnedNote
            {
                OrganizationId = orgAcmeId,
                Title = "Shift Handoff Note"
            };
            db.OwnedNotes.Add(note);
            await db.SaveChangesAsync();

            Assert.IsFalse(string.IsNullOrWhiteSpace(note.ResourceId));
            Assert.IsTrue(await db.AllowsAsync("usr_idp_maya", "NOTE_VIEW", note.ResourceId!));
            Assert.IsFalse(await db.AllowsAsync("usr_stranger", "NOTE_VIEW", note.ResourceId!));
        }

        // 3. Queryable catalog entities via LINQ (AmbitGrants, AmbitPrincipals, AmbitGroupMembers, AmbitResources, AmbitRoles)
        await using (var db = new Track1AppDbContext(options))
        {
            var autoCreatedPrincipals = await db.AmbitPrincipals()
                .Where(p => p.Id == "usr_idp_alice" || p.Id == "usr_idp_maya" || p.Id == "grp_squad_kitchen")
                .Select(p => p.Id)
                .ToListAsync();
            Assert.AreEqual(3, autoCreatedPrincipals.Count);

            var acmeGrants = await db.AmbitGrants()
                .Where(g => g.ResourceId == "org::acme")
                .ToListAsync();
            Assert.AreEqual(2, acmeGrants.Count);

            var members = await db.AmbitGroupMembers()
                .Where(gm => gm.GroupId == "grp_squad_kitchen")
                .ToListAsync();
            Assert.AreEqual(1, members.Count);
            Assert.AreEqual("usr_idp_maya", members[0].MemberId);

            var roles = await db.AmbitRoles().Where(r => r.Id == "org_admin").ToListAsync();
            Assert.AreEqual(1, roles.Count);

            var resources = await db.AmbitResources().Where(r => r.ParentId == "org::acme").ToListAsync();
            Assert.IsTrue(resources.Count >= 2);

            // Group-inherited permission check + batch matrix check
            Assert.IsTrue(await db.AllowsAsync("usr_idp_maya", "CHECKLIST_VIEW", "chk::acme_1"));
            Assert.IsFalse(await db.AllowsAsync("usr_idp_maya", "CHECKLIST_EDIT", "chk::acme_1"));
            Assert.IsFalse(await db.AllowsAsync("usr_idp_maya", "CHECKLIST_VIEW", "chk::globex_1"));

            var matrix = await db.AllowsBatchAsync(
                "usr_idp_alice",
                ["CHECKLIST_VIEW", "CHECKLIST_EDIT", "CHECKLIST_ASSIGN"],
                ["chk::acme_1", "chk::globex_1"]);
            Assert.IsTrue(matrix.Can("CHECKLIST_VIEW", "chk::acme_1"));
            Assert.IsTrue(matrix.Can("CHECKLIST_ASSIGN", "chk::acme_1"));
            Assert.IsFalse(matrix.Can("CHECKLIST_VIEW", "chk::globex_1"));
        }

        // 4. Principal expiresAt expiration enforcement in C
        await using (var db = new Track1AppDbContext(options))
        {
            db.UpsertPrincipal(
                "svc_active_key",
                principalType: "service",
                displayName: "Valid Key",
                isActive: true,
                expiresAt: DateTimeOffset.UtcNow.AddHours(2));
            db.GrantRole("svc_active_key", "org::acme", "squad_member");

            db.UpsertPrincipal(
                "svc_expired_key",
                principalType: "service",
                displayName: "Expired Key",
                isActive: true,
                expiresAt: DateTimeOffset.UtcNow.AddMinutes(-5));
            db.GrantRole("svc_expired_key", "org::acme", "squad_member");

            await db.SaveChangesAsync();

            Assert.IsTrue(await db.AllowsAsync("svc_active_key", "CHECKLIST_VIEW", "chk::acme_1"));
            Assert.IsFalse(await db.AllowsAsync("svc_expired_key", "CHECKLIST_VIEW", "chk::acme_1"));

            var activePage = await db.Checklists.AsNoTracking()
                .OrderBy(x => x.Title).ThenBy(x => x.Id)
                .ToAmbitPageAsync("svc_active_key", "CHECKLIST_VIEW", pageSize: 10);
            Assert.AreEqual(1, activePage.Items.Count);

            var expiredPage = await db.Checklists.AsNoTracking()
                .OrderBy(x => x.Title).ThenBy(x => x.Id)
                .ToAmbitPageAsync("svc_expired_key", "CHECKLIST_VIEW", pageSize: 10);
            Assert.AreEqual(0, expiredPage.Items.Count);
        }

        // 5. Atomic SaveChangesAsync rollback when an entity save fails (duplicate unique Code = "ACME-001")
        await using (var db = new Track1AppDbContext(options))
        {
            db.UpsertPrincipal("usr_ghost_rollback", "user", "Should Rollback");
            db.EnsureResource("chk::ghost_rollback", "checklist", "org::acme", "Should Rollback");
            db.AddGroupMember("grp_ghost_rollback", "usr_ghost_rollback");
            db.GrantRole("usr_ghost_rollback", "org::acme", "org_admin");

            db.Checklists.Add(new Track1Checklist
            {
                Id = "c_duplicate_fail",
                OrganizationId = orgAcmeId,
                ResourceId = "chk::ghost_rollback",
                Code = "ACME-001", // Violates unique index on Code!
                Title = "Conflicting Code",
                Status = Track1Status.InProgress,
                CreatedAt = DateTimeOffset.UtcNow
            });

            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            db.ChangeTracker.Clear();

            Assert.IsFalse(await db.AmbitPrincipals().AnyAsync(p => p.Id == "usr_ghost_rollback"));
            Assert.IsFalse(await db.AmbitResources().AnyAsync(r => r.Id == "chk::ghost_rollback"));
            Assert.IsFalse(await db.AmbitGroupMembers().AnyAsync(g => g.GroupId == "grp_ghost_rollback"));
            Assert.IsFalse(await db.AmbitGrants().AnyAsync(g => g.SubjectId == "usr_ghost_rollback"));

            // Ensure failed staged operations were cleared and do NOT replay on subsequent SaveChangesAsync!
            await db.SaveChangesAsync();
            Assert.IsFalse(await db.AmbitPrincipals().AnyAsync(p => p.Id == "usr_ghost_rollback"));
        }

        // Verify ZERO ambit.set_principal calls were ever issued in Track 1 stateless mode!
        Assert.AreEqual(0, sqlCapture.SetPrincipalCallCount, "Track 1 stateless mode must never emit ambit.set_principal.");
    }

    [TestMethod]
    public async Task Track1Stateless_ToAmbitPageAsync_MultiColumnDescAndAsc_SelectsAmbitSubtreeIndexScan()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync(seedSchema: false);
        var sqlCapture = new SqlCaptureInterceptor();

        var options = new DbContextOptionsBuilder<Track1AppDbContext>()
            .UseNpgsql(testDb.AdminConnectionString)
            .UseAmbitDb()
            .AddInterceptors(sqlCapture)
            .Options;

        await using var db = new Track1AppDbContext(options);

        await using (var raw = new NpgsqlConnection(testDb.AdminConnectionString))
        {
            await raw.OpenAsync();
            await using var extCmd = new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS pg_ambit;", raw);
            await extCmd.ExecuteNonQueryAsync();
        }

        await db.Database.EnsureCreatedAsync();
        await db.Database.EnsureAmbitIndexedTablesAsync();
        await db.DefineRoleAsync("viewer", ["CHECKLIST_VIEW"], "Checklist Viewer");

        // Seed 12 organizations x 60 checklists = 720 rows; grant usr_maya viewer on 2 orgs (120 rows total)
        var t0 = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);
        var expectedAllVisible = new List<Track1Checklist>();

        for (var orgIdx = 0; orgIdx < 12; orgIdx++)
        {
            var orgGuid = Guid.Parse($"30000000-0000-4000-8000-{orgIdx + 1:D12}");
            var orgRes = $"org::t1_{orgIdx:D2}";
            db.EnsureResource(orgRes, "org", null, $"Org {orgIdx:D2}");
            db.Organizations.Add(new Track1Org { Id = orgGuid, ResourceId = orgRes, Name = $"Org {orgIdx:D2}" });

            var isMayaOrg = orgIdx is 2 or 9;
            if (isMayaOrg)
                db.GrantRole("usr_maya", orgRes, "viewer");

            for (var i = 0; i < 60; i++)
            {
                var chkId = $"chk_{orgIdx:D2}_{i:D3}";
                var chkRes = $"res::{chkId}";
                db.EnsureResource(chkRes, "checklist", orgRes, chkId);

                var row = new Track1Checklist
                {
                    Id = chkId,
                    OrganizationId = orgGuid,
                    ResourceId = chkRes,
                    Code = $"CODE-{orgIdx:D2}-{i:D3}",
                    // Deliberate tie timestamps & titles across items to stress composite keyset tiebreaking!
                    Title = $"Task-{(i * 7 + orgIdx) % 25:D2}",
                    Status = (i % 3) switch
                    {
                        0 => Track1Status.InProgress,
                        1 => Track1Status.Completed,
                        _ => Track1Status.Archived
                    },
                    CreatedAt = t0.AddMinutes((i * 5 + orgIdx) % 30)
                };
                db.Checklists.Add(row);
                if (isMayaOrg)
                    expectedAllVisible.Add(row);
            }
        }

        await db.SaveChangesAsync();

        await using (var raw = new NpgsqlConnection(testDb.AdminConnectionString))
        {
            await raw.OpenAsync();
            await using var analyzeCmd = new NpgsqlCommand("ANALYZE track1.\"Checklists\"; ANALYZE ambit.resources; ANALYZE ambit.grants;", raw);
            await analyzeCmd.ExecuteNonQueryAsync();
        }

        // 1. Multi-column (Status DESC, CreatedAt DESC, Id DESC) pagination across all 120 visible items
        var expectedDesc = expectedAllVisible
            .OrderByDescending(x => x.Status.ToString(), StringComparer.Ordinal)
            .ThenByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id, StringComparer.Ordinal)
            .Select(x => x.Id)
            .ToList();

        var actualDesc = new List<string>();
        string? descCursor = null;
        string? firstDescSql = null;
        List<NpgsqlParameter>? firstDescParams = null;

        do
        {
            var page = await db.Checklists
                .AsNoTracking()
                .OrderByDescending(x => x.Status)
                .ThenByDescending(x => x.CreatedAt)
                .ThenByDescending(x => x.Id)
                .ToAmbitPageAsync("usr_maya", "CHECKLIST_VIEW", pageSize: 15, cursor: descCursor);

            if (firstDescSql is null && sqlCapture.LastSelectCommandText is not null)
            {
                firstDescSql = sqlCapture.LastSelectCommandText;
                firstDescParams = sqlCapture.LastSelectParameters.Select(p => p.Clone()).ToList();
            }

            actualDesc.AddRange(page.Items.Select(x => x.Id));
            descCursor = page.NextCursor;
        }
        while (descCursor is not null);

        CollectionAssert.AreEqual(expectedDesc, actualDesc);

        // Verify EXPLAIN selects AmbitSubtreeIndexScan for (Status DESC, CreatedAt DESC, Id DESC)
        Assert.IsNotNull(firstDescSql);
        var descPlan = await ExplainQueryAsync(testDb.AdminConnectionString, firstDescSql!, firstDescParams!);
        StringAssert.Contains(descPlan, "AmbitSubtreeIndexScan", $"Expected AmbitSubtreeIndexScan in DESC plan:\n{descPlan}");

        // 2. Multi-column with leading equality filter: WHERE Status == InProgress ORDER BY Status DESC, CreatedAt DESC, Id DESC
        var expectedFilteredDesc = expectedAllVisible
            .Where(x => x.Status == Track1Status.InProgress)
            .OrderByDescending(x => x.Status.ToString(), StringComparer.Ordinal)
            .ThenByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id, StringComparer.Ordinal)
            .Select(x => x.Id)
            .ToList();

        var actualFilteredDesc = new List<string>();
        string? filteredCursor = null;
        do
        {
            var page = await db.Checklists
                .AsNoTracking()
                .Where(x => x.Status == Track1Status.InProgress)
                .OrderByDescending(x => x.Status)
                .ThenByDescending(x => x.CreatedAt)
                .ThenByDescending(x => x.Id)
                .ToAmbitPageAsync("usr_maya", "CHECKLIST_VIEW", pageSize: 11, cursor: filteredCursor);

            actualFilteredDesc.AddRange(page.Items.Select(x => x.Id));
            filteredCursor = page.NextCursor;
        }
        while (filteredCursor is not null);

        CollectionAssert.AreEqual(expectedFilteredDesc, actualFilteredDesc);

        // 3. Multi-column (Title ASC, Id ASC) pagination + EXPLAIN verification
        var expectedAsc = expectedAllVisible
            .OrderBy(x => x.Title, StringComparer.Ordinal)
            .ThenBy(x => x.Id, StringComparer.Ordinal)
            .Select(x => x.Id)
            .ToList();

        var actualAsc = new List<string>();
        string? ascCursor = null;
        string? firstAscSql = null;
        List<NpgsqlParameter>? firstAscParams = null;

        do
        {
            var page = await db.Checklists
                .AsNoTracking()
                .OrderBy(x => x.Title)
                .ThenBy(x => x.Id)
                .ToAmbitPageAsync("usr_maya", "CHECKLIST_VIEW", pageSize: 17, cursor: ascCursor);

            if (firstAscSql is null && sqlCapture.LastSelectCommandText is not null)
            {
                firstAscSql = sqlCapture.LastSelectCommandText;
                firstAscParams = sqlCapture.LastSelectParameters.Select(p => p.Clone()).ToList();
            }

            actualAsc.AddRange(page.Items.Select(x => x.Id));
            ascCursor = page.NextCursor;
        }
        while (ascCursor is not null);

        CollectionAssert.AreEqual(expectedAsc, actualAsc);

        Assert.IsNotNull(firstAscSql);
        var ascPlan = await ExplainQueryAsync(testDb.AdminConnectionString, firstAscSql!, firstAscParams!);
        StringAssert.Contains(ascPlan, "AmbitSubtreeIndexScan", $"Expected AmbitSubtreeIndexScan in ASC plan:\n{ascPlan}");

        Assert.AreEqual(0, sqlCapture.SetPrincipalCallCount);
    }

    [TestMethod]
    public async Task Track2_CreatePrincipalLogin_ScopedSubtree_ReadOnlyEnforcement_AndRevokePrincipalLogin()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync(seedSchema: false);

        await using (var raw = new NpgsqlConnection(testDb.AdminConnectionString))
        {
            await raw.OpenAsync();
            await using var setupCmd = new NpgsqlCommand("""
                CREATE EXTENSION IF NOT EXISTS pg_ambit;
                CREATE SCHEMA track2;

                SELECT ambit.define_resource_type('org', '{}'::text[]);
                SELECT ambit.define_resource_type('workspace', ARRAY['org']);
                SELECT ambit.define_resource_type('item', ARRAY['workspace']);

                SELECT ambit.define_role('item_editor', ARRAY['items.read', 'items.create', 'items.edit'], 'Item Editor');

                CREATE TABLE track2.scoped_items (
                    id          bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                    resource_id text NOT NULL UNIQUE REFERENCES ambit.resources(id),
                    title       text NOT NULL,
                    created_at  timestamptz NOT NULL DEFAULT now()
                );
                CREATE INDEX idx_track2_scoped_items_created ON track2.scoped_items (created_at DESC, id DESC);

                SELECT ambit.protect_table(
                    p_table                     => 'track2.scoped_items'::regclass,
                    p_resource_type             => 'item',
                    p_select_permission         => 'items.read',
                    p_insert_permission         => 'items.create',
                    p_update_default_permission => 'items.edit',
                    p_owns_resource             => false
                );
                """, raw);
            await setupCmd.ExecuteNonQueryAsync();
        }

        var adminOpts = new DbContextOptionsBuilder<Track2ScopedDbContext>()
            .UseNpgsql(testDb.AdminConnectionString)
            .UseAmbitDb()
            .Options;

        await using var adminDb = new Track2ScopedDbContext(adminOpts);

        // Create two workspaces under org::acme plus a second org::beta, and grant usr_alice editor on ALL of org::acme
        adminDb.EnsureResource("org::acme", "org", null, "Acme");
        adminDb.EnsureResource("ws::acme_east", "workspace", "org::acme", "Acme East");
        adminDb.EnsureResource("ws::acme_west", "workspace", "org::acme", "Acme West");
        adminDb.EnsureResource("item::east_1", "item", "ws::acme_east", "East 1");
        adminDb.EnsureResource("item::east_2", "item", "ws::acme_east", "East 2");
        adminDb.EnsureResource("item::west_1", "item", "ws::acme_west", "West 1");
        adminDb.EnsureResource("org::beta", "org", null, "Beta");
        adminDb.EnsureResource("ws::beta_main", "workspace", "org::beta", "Beta Main");
        adminDb.EnsureResource("item::beta_1", "item", "ws::beta_main", "Beta 1");

        var baseTime = new DateTimeOffset(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
        adminDb.Items.AddRange(
            new Track2ScopedItem { ResourceId = "item::east_1", Title = "East Item 1", CreatedAt = baseTime.AddMinutes(1) },
            new Track2ScopedItem { ResourceId = "item::east_2", Title = "East Item 2", CreatedAt = baseTime.AddMinutes(2) },
            new Track2ScopedItem { ResourceId = "item::west_1", Title = "West Item 1", CreatedAt = baseTime.AddMinutes(3) },
            new Track2ScopedItem { ResourceId = "item::beta_1", Title = "Beta Item 1", CreatedAt = baseTime.AddMinutes(4) });

        adminDb.AddGroupMember("grp::acme_analysts", "usr_alice");
        adminDb.GrantRole("usr_alice", "org::acme", "item_editor");
        await adminDb.SaveChangesAsync();

        // Mint a read-only per-principal PostgreSQL login for usr_alice capped specifically to ws::acme_east!
        var login = await adminDb.CreatePrincipalLoginAsync(
            principalId: "usr_alice",
            scopeResourceId: "ws::acme_east",
            readOnly: true);

        Assert.IsFalse(string.IsNullOrWhiteSpace(login.PgRole));
        Assert.IsFalse(string.IsNullOrWhiteSpace(login.Password));
        Assert.AreEqual("usr_alice", login.PrincipalId);
        Assert.AreEqual("ws::acme_east", login.ScopeResourceId);

        var aliceConnStr = login.BuildConnectionString(
            new NpgsqlConnectionStringBuilder(testDb.AdminConnectionString) { Pooling = false }.ConnectionString);

        try
        {
            var aliceOpts = new DbContextOptionsBuilder<Track2ScopedDbContext>()
                .UseNpgsql(aliceConnStr)
                .UseAmbitDb() // Zero set_principal callback — identity is bound to the Postgres login role itself!
                .Options;

            await using var aliceDb = new Track2ScopedDbContext(aliceOpts);

            Assert.AreEqual("usr_alice", await aliceDb.CurrentPrincipalAsync());

            var myGroups = await aliceDb.MyGroupsAsync();
            CollectionAssert.Contains(myGroups.ToList(), "grp::acme_analysts");

            var myGrants = await aliceDb.MyGrantsAsync();
            Assert.IsTrue(myGrants.Any(g => g.SubjectId == "usr_alice" && g.RoleId == "item_editor"));

            // Even though usr_alice holds item_editor on ALL of org::acme (including ws::acme_west),
            // this login is scoped to ws::acme_east — so only east_2 and east_1 are visible!
            var visibleItems = await aliceDb.Items
                .AsNoTracking()
                .OrderByDescending(x => x.CreatedAt)
                .ThenByDescending(x => x.Id)
                .ToListAsync();

            CollectionAssert.AreEqual(
                new[] { "item::east_2", "item::east_1" },
                visibleItems.Select(x => x.ResourceId).ToArray());

            // Read-only login must reject writes!
            await Assert.ThrowsAsync<Exception>(async () =>
                await aliceDb.Items
                    .Where(x => x.ResourceId == "item::east_1")
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Title, "Illegal ReadOnly Write")));
        }
        finally
        {
            var revoked = await adminDb.RevokePrincipalLoginAsync("usr_alice");
            Assert.AreEqual(1, revoked);
        }

        // Reconnecting with the revoked login must fail authentication / role lookup
        await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var revokedConn = new NpgsqlConnection(aliceConnStr);
            await revokedConn.OpenAsync();
        });
    }

    private static async Task<string> ExplainQueryAsync(
        string connectionString,
        string commandText,
        IReadOnlyList<NpgsqlParameter> parameters)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("EXPLAIN (COSTS OFF) " + commandText, conn);
        foreach (var p in parameters)
            cmd.Parameters.Add(p.Clone());

        var lines = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            lines.Add(reader.GetString(0));

        return string.Join(Environment.NewLine, lines);
    }
}
