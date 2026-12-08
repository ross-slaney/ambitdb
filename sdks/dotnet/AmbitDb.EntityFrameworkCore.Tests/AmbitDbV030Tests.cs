using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;

namespace AmbitDb.EntityFrameworkCore.Tests;

[TestClass]
public sealed class AmbitDbV030Tests
{
    private sealed record ActionStatusResult(bool Ok, long Id, string Status);

    private sealed class ClientGenChecklistEntity
    {
        public long Id { get; set; }
        public Guid WorkspaceId { get; set; }
        public string ResourceId { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Status { get; set; } = "open";
        public double Priority { get; set; }
    }

    private sealed class ClientGenDbContext(DbContextOptions<ClientGenDbContext> options) : DbContext(options)
    {
        public DbSet<ClientGenChecklistEntity> Checklists => Set<ClientGenChecklistEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<ClientGenChecklistEntity>(b =>
            {
                b.ToTable("checklists", "app");
                b.HasKey(x => x.Id);
                b.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                b.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
                // Notice: client-supplied ResourceId (NOT ValueGeneratedOnAddOrUpdate!)
                b.Property(x => x.ResourceId).HasColumnName("resource_id");
                b.Property(x => x.Code).HasColumnName("code");
                b.Property(x => x.Title).HasColumnName("title");
                b.Property(x => x.Status).HasColumnName("status");
                b.Property(x => x.Priority).HasColumnName("priority");
            });
        }
    }

    [TestMethod]
    public async Task RunActionAndSyncAsync_AndSyncActionUpdatedProperties_KeepTrackedEntityInSyncWithSaveChanges()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        var bobOptions = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => "user:bob")
            .Options;

        // 1. Prove that mutating action_only column 'Status' directly via SaveChangesAsync fails with 42501
        await using (var db = new SdkTestDbContext(bobOptions))
        {
            var chk = await db.Checklists.SingleAsync(c => c.Id == 1);
            chk.Status = "finished";
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.IsTrue(ex.IsAmbitAccessDenied(), $"Expected 42501 on direct action_only update, got: {ex}");
        }

        // 2. RunActionAndSyncAsync reloads ONLY Status while preserving a pending Title edit, then SaveChangesAsync succeeds!
        await using (var db = new SdkTestDbContext(bobOptions))
        {
            var chk = await db.Checklists.SingleAsync(c => c.Id == 1);
            Assert.AreEqual("open", chk.Status);

            // Dirty a normal editable column AND dirty the action_only column before syncing
            chk.Title = "Deploy API v0.3.0";
            chk.Status = "stale_in_memory";

            var res = await db.RunActionAndSyncAsync<ActionStatusResult, ChecklistEntity>(
                "checklists.finish",
                new { resource_id = chk.ResourceId },
                chk,
                c => c.Status);

            Assert.IsNotNull(res);
            Assert.AreEqual("finished", res.Status);
            Assert.AreEqual("finished", chk.Status, "RunActionAndSyncAsync must reload action_only column from DB.");
            Assert.AreEqual("Deploy API v0.3.0", chk.Title, "RunActionAndSyncAsync must preserve unrelated dirty edits.");
            Assert.IsFalse(db.Entry(chk).Property(c => c.Status).IsModified);
            Assert.IsTrue(db.Entry(chk).Property(c => c.Title).IsModified);

            // SaveChangesAsync must succeed cleanly without touching action_only 'status'
            await db.SaveChangesAsync();
        }

        // 3. Verify both persisted in DB + test SyncActionUpdatedProperties helper with applyUpdatedValues
        var aliceOptions = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => "user:alice")
            .Options;

        await using (var db = new SdkTestDbContext(aliceOptions))
        {
            var chk = await db.Checklists.SingleAsync(c => c.Id == 1);
            Assert.AreEqual("finished", chk.Status);
            Assert.AreEqual("Deploy API v0.3.0", chk.Title);

            var reopenRes = await db.RunActionAsync<ActionStatusResult>(
                "checklists.reopen",
                new { resource_id = chk.ResourceId });
            Assert.AreEqual("open", reopenRes!.Status);

            chk.Title = "Deploy API v0.3.0 (Reopened)";
            db.ApplyAndSyncActionProperties(chk, e => e.Status = reopenRes.Status, e => e.Status);
            Assert.IsFalse(db.Entry(chk).Property(c => c.Status).IsModified);
            Assert.AreEqual("open", db.Entry(chk).Property(c => c.Status).OriginalValue);

            await db.SaveChangesAsync();

            var verify = await db.Checklists.AsNoTracking().SingleAsync(c => c.Id == 1);
            Assert.AreEqual("open", verify.Status);
            Assert.AreEqual("Deploy API v0.3.0 (Reopened)", verify.Title);

            // Also verify direct SyncActionUpdatedProperties overload
            chk.Status = "open";
            db.SyncActionUpdatedProperties(chk, e => e.Status);
            Assert.IsFalse(db.Entry(chk).Property(c => c.Status).IsModified);
        }
    }

    [TestMethod]
    public async Task DelegateAtomicLifecycle_ClientGeneratedResourceId_CatalogActions_AndCascadeDeleteCleanup()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        var services = new ServiceCollection();
        services.AddAmbitAdminClient(testDb.AdminConnectionString);
        await using var sp = services.BuildServiceProvider();
        var admin = sp.GetRequiredService<IAmbitAdminClient>();

        // Register catalog-enabled onboarding + query actions via IAmbitAdminClient (allowCatalogOps: true)
        await admin.RegisterActionAsync(
            actionKey: "sdk.catalog_setup",
            requiredPermission: "checklists.share",
            handlerSql: """
                WITH
                  p AS (SELECT ambit.action_upsert_principal($1->>'new_user', 'user', 'SDK Newbie') AS r),
                  g AS (SELECT ambit.action_upsert_principal($1->>'group_id', 'group', 'SDK Group') AS r FROM p),
                  m AS (SELECT ambit.action_add_group_member($1->>'group_id', $1->>'new_user') AS r FROM g),
                  rl AS (SELECT ambit.action_upsert_role($1->>'role_key', ARRAY['workspaces.read', 'checklists.read']) AS r FROM m),
                  gr AS (SELECT ambit.action_grant($1->>'resource_id', $1->>'group_id', $1->>'role_key', now() + interval '1 day') AS r FROM rl)
                SELECT gr.r FROM gr
                """,
            allowedGrantRoles: ["*"],
            allowCatalogOps: true);

        await admin.RegisterActionAsync(
            actionKey: "sdk.catalog_inspect",
            requiredPermission: "checklists.share",
            handlerSql: """
                SELECT jsonb_build_object(
                    'grants', ambit.action_query_grants(ARRAY[$1->>'resource_id'], NULL, NULL),
                    'members', ambit.action_list_group_members(ARRAY[$1->>'group_id'], NULL),
                    'roles', ambit.action_list_roles(ARRAY[$1->>'role_key']),
                    'subtree', ambit.action_get_subtree_resource_ids('org:acme')
                )
                """,
            allowedGrantRoles: null,
            allowCatalogOps: true);

        var aliceOpts = new DbContextOptionsBuilder<ClientGenDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => "user:alice")
            .Options;

        const string clientResId = "chk:client-generated-030";

        // 1. Insert with client-generated resource_id + run atomic catalog actions in delegate transactions (no admin writes!)
        await using (var db = new ClientGenDbContext(aliceOpts))
        {
            var entity = new ClientGenChecklistEntity
            {
                WorkspaceId = testDb.WorkspaceAlphaId,
                ResourceId = clientResId,
                Code = "CG-030",
                Title = "Offline-First Checklist",
                Priority = 5.0
            };

            db.Checklists.Add(entity);
            await db.SaveChangesAsync();

            Assert.AreEqual(clientResId, entity.ResourceId);

            var setupRes = await db.RunActionAsync(
                "sdk.catalog_setup",
                new
                {
                    resource_id = clientResId,
                    new_user = "user:sdk_newbie",
                    group_id = "group:sdk_squad",
                    role_key = "sdk_custom_reader"
                });
            Assert.IsTrue(setupRes.GetProperty("ok").GetBoolean());

            var inspectRes = await db.RunActionAsync(
                "sdk.catalog_inspect",
                new
                {
                    resource_id = clientResId,
                    group_id = "group:sdk_squad",
                    role_key = "sdk_custom_reader"
                });
            Assert.IsTrue(inspectRes.GetProperty("grants").GetRawText().Contains("group:sdk_squad", StringComparison.Ordinal));
            Assert.IsTrue(inspectRes.GetProperty("members").GetRawText().Contains("user:sdk_newbie", StringComparison.Ordinal));
            Assert.IsTrue(inspectRes.GetProperty("roles").GetRawText().Contains("sdk_custom_reader", StringComparison.Ordinal));
            Assert.IsTrue(inspectRes.GetProperty("subtree").GetRawText().Contains(clientResId, StringComparison.Ordinal));
        }

        // 2. Verify newly created user sees the client-generated checklist via the new group + custom role!
        var newbieOpts = new DbContextOptionsBuilder<ClientGenDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => "user:sdk_newbie")
            .Options;

        await using (var newbieDb = new ClientGenDbContext(newbieOpts))
        {
            var visible = await newbieDb.Checklists.Where(c => c.ResourceId == clientResId).ToListAsync();
            Assert.AreEqual(1, visible.Count);
        }

        // 3. Delete via EF Core delegate connection -> automatically deletes ambit.resources + ambit.grants atomically!
        await using (var db = new ClientGenDbContext(aliceOpts))
        {
            var toDelete = await db.Checklists.SingleAsync(c => c.ResourceId == clientResId);
            db.Checklists.Remove(toDelete);
            await db.SaveChangesAsync();
        }

        var leftoverResources = await admin.GetResourcesAsync(resourceIds: [clientResId]);
        Assert.AreEqual(0, leftoverResources.Count, "Deleting an owned entity must atomically clean up its ambit.resources row.");

        var leftoverGrants = await admin.QueryGrantsAsync(resourceIds: [clientResId]);
        Assert.AreEqual(0, leftoverGrants.Count, "Deleting an owned entity must atomically clean up its ambit.grants rows.");
    }

    [TestMethod]
    public async Task MigrationBuilderV030Extensions_GrantDelegatePrivileges_AllowCatalogOps_AndOwnerColumn()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync(seedSchema: false);

        var mb = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");

        // Security validation: AmbitGrantDelegatePrivileges MUST reject internal schemas & invalid identifiers
        Assert.Throws<ArgumentException>(() => mb.AmbitGrantDelegatePrivileges("mig_app", "ambit"));
        Assert.Throws<ArgumentException>(() => mb.AmbitGrantDelegatePrivileges("mig_app", "ambit_sys"));
        Assert.Throws<ArgumentException>(() => mb.AmbitGrantDelegatePrivileges("bad-role!", "mig"));
        Assert.Throws<ArgumentException>(() => mb.AmbitGrantDelegatePrivileges("mig_app", Array.Empty<string>()));

        mb.AmbitEnsureExtension();
        mb.Sql("""
            CREATE SCHEMA IF NOT EXISTS mig030;
            DO $$ BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'mig030_app') THEN
                    CREATE ROLE mig030_app LOGIN;
                END IF;
            END $$;
            CREATE TABLE mig030.user_prefs (
                id           bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                principal_id text NOT NULL,
                theme        text NOT NULL DEFAULT 'light'
            );
            """);
        mb.AmbitRegisterDbRole("mig030_app", "delegate");
        mb.AmbitGrantDelegatePrivileges("mig030_app", "mig030");
        mb.AmbitProtectTable(
            tableName: "mig030.user_prefs",
            resourceType: "user_pref",
            selectPermission: "",
            ownsResource: false,
            ownerColumn: "principal_id");
        mb.AmbitRegisterAction(
            actionKey: "mig030.onboard",
            requiredPermission: "",
            handlerSql: "SELECT ambit.action_list_roles(NULL)",
            allowedGrantRoles: ["*"],
            allowCatalogOps: true);

        await using var adminConn = new NpgsqlConnection(testDb.AdminConnectionString);
        await adminConn.OpenAsync();
        foreach (var op in mb.Operations.OfType<SqlOperation>())
        {
            await using var cmd = new NpgsqlCommand(op.Sql, adminConn);
            await cmd.ExecuteNonQueryAsync();
        }

        // Verify catalog state
        await using (var checkCmd = new NpgsqlCommand("""
            SELECT tp.owner_column, a.allow_catalog_ops
            FROM ambit.table_policies tp
            CROSS JOIN ambit.actions a
            WHERE tp.table_regclass = 'mig030.user_prefs'::regclass
              AND a.action_key = 'mig030.onboard'
            """, adminConn))
        await using (var reader = await checkCmd.ExecuteReaderAsync())
        {
            Assert.IsTrue(await reader.ReadAsync());
            Assert.AreEqual("principal_id", reader.GetString(0));
            Assert.IsTrue(reader.GetBoolean(1));
        }

        // Verify mig030_app (delegate granted via AmbitGrantDelegatePrivileges) can insert/read own user_prefs and run allowCatalogOps action
        var builder = new NpgsqlConnectionStringBuilder(testDb.AdminConnectionString) { Username = "mig030_app", Pooling = false };
        await using var delConn = new NpgsqlConnection(builder.ConnectionString);
        await delConn.OpenAsync();
        await using var tx = await delConn.BeginTransactionAsync();
        await using (var bindCmd = new NpgsqlCommand("SELECT ambit.set_principal('user:mig_alice')", delConn, tx))
            await bindCmd.ExecuteNonQueryAsync();
        await using (var insCmd = new NpgsqlCommand("INSERT INTO mig030.user_prefs (principal_id, theme) VALUES ('user:mig_alice', 'dark')", delConn, tx))
            await insCmd.ExecuteNonQueryAsync();
        await using (var actCmd = new NpgsqlCommand("SELECT ambit.run('mig030.onboard', '{}'::jsonb)::text", delConn, tx))
        {
            var rolesJson = (string)(await actCmd.ExecuteScalarAsync())!;
            Assert.AreEqual("[]", rolesJson);
        }
        await tx.CommitAsync();
    }

    [TestMethod]
    public async Task ActionPrimitivesV030_ValidFromUpsert_SubtreeScope_DeactivatePrincipal_DisplayName_AndRename()
    {
        await using var testDb = await SdkTestDatabase.CreateAsync();

        var services = new ServiceCollection();
        services.AddAmbitAdminClient(testDb.AdminConnectionString);
        await using var sp = services.BuildServiceProvider();
        var admin = sp.GetRequiredService<IAmbitAdminClient>();

        // Register an action on workspace (owner has checklists.share on org:acme -> inherits to ws:alpha and chk:1)
        await admin.RegisterActionAsync(
            actionKey: "sdk.subtree_grant_and_rename",
            requiredPermission: "checklists.share",
            handlerSql: """
                WITH
                  p AS (SELECT ambit.action_upsert_principal($1->>'user_id', 'user', 'Temp User', true) AS r),
                  rl AS (SELECT ambit.action_upsert_role($1->>'role_key', ARRAY['checklists.read'], 'Custom Display Name') AS r FROM p),
                  rn AS (SELECT ambit.action_update_resource_name($1->>'child_res', 'Renamed Checklist') AS r FROM rl),
                  g1 AS (SELECT ambit.action_grant($1->>'child_res', $1->>'user_id', $1->>'role_key', NULL, now() + interval '1 hour') AS r FROM rn)
                SELECT g1.r FROM g1
                """,
            allowedGrantRoles: ["*"],
            allowCatalogOps: true);

        await admin.RegisterActionAsync(
            actionKey: "sdk.activate_and_deactivate",
            requiredPermission: "checklists.share",
            handlerSql: """
                WITH
                  g2 AS (SELECT ambit.action_grant($1->>'child_res', $1->>'user_id', $1->>'role_key', NULL, now() - interval '1 minute') AS r),
                  p2 AS (SELECT ambit.action_upsert_principal($1->>'user_id', 'user', NULL, ($1->>'active')::boolean) AS r FROM g2)
                SELECT p2.r FROM p2
                """,
            allowedGrantRoles: ["*"],
            allowCatalogOps: true);

        var aliceOpts = new DbContextOptionsBuilder<SdkTestDbContext>()
            .UseNpgsql(testDb.DelegatePooledConnectionString)
            .UseAmbitDb(() => "user:alice")
            .Options;

        string chk1ResId;
        await using (var db = new SdkTestDbContext(aliceOpts))
        {
            chk1ResId = (await db.Checklists.SingleAsync(c => c.Id == 1)).ResourceId!;

            // Authorize on parent ws:alpha, act on descendant chk1ResId!
            await db.RunActionAsync("sdk.subtree_grant_and_rename", new
            {
                resource_id = "ws:alpha",
                child_res = chk1ResId,
                user_id = "user:future_worker",
                role_key = "custom_named_role"
            });

            // Cross-subtree denial: ws:beta is NOT in ws:alpha's subtree -> 42501!
            var ex = await Assert.ThrowsAsync<PostgresException>(() => db.RunActionAsync("sdk.subtree_grant_and_rename", new
            {
                resource_id = "ws:alpha",
                child_res = "ws:beta",
                user_id = "user:future_worker",
                role_key = "custom_named_role"
            }));
            Assert.IsTrue(ex.IsAmbitAccessDenied());
        }

        // Verify: future valid_from -> NOT accessible yet, display name & resource rename persisted
        Assert.IsFalse(await admin.CanAsync("user:future_worker", "checklists.read", chk1ResId));
        var roleRec = (await admin.GetRolesAsync(["custom_named_role"])).Single();
        Assert.AreEqual("Custom Display Name", roleRec.Name);
        var resRec = (await admin.GetResourcesAsync([chk1ResId])).Single();
        Assert.AreEqual("Renamed Checklist", resRec.Name);

        // Idempotent upsert updates valid_from to past (1 grant row, not 2!) and keeps active=true
        await using (var db = new SdkTestDbContext(aliceOpts))
        {
            await db.RunActionAsync("sdk.activate_and_deactivate", new
            {
                resource_id = "ws:alpha",
                child_res = chk1ResId,
                user_id = "user:future_worker",
                role_key = "custom_named_role",
                active = true
            });
        }

        Assert.IsTrue(await admin.CanAsync("user:future_worker", "checklists.read", chk1ResId));
        var grants = await admin.QueryGrantsAsync(subjectIds: ["user:future_worker"], roleIds: ["custom_named_role"], resourceIds: [chk1ResId]);
        Assert.AreEqual(1, grants.Count, "action_grant must upsert idempotently without creating duplicate rows.");

        // Deactivate principal -> immediately loses access!
        await using (var db = new SdkTestDbContext(aliceOpts))
        {
            await db.RunActionAsync("sdk.activate_and_deactivate", new
            {
                resource_id = "ws:alpha",
                child_res = chk1ResId,
                user_id = "user:future_worker",
                role_key = "custom_named_role",
                active = false
            });
        }
        Assert.IsFalse(await admin.CanAsync("user:future_worker", "checklists.read", chk1ResId));
    }
}
