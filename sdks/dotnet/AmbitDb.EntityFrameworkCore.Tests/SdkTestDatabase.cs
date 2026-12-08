using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AmbitDb.EntityFrameworkCore.Tests;

public sealed class WorkspaceEntity
{
    public Guid Id { get; set; }
    public string ResourceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public List<ChecklistEntity> Checklists { get; set; } = [];
}

public sealed class ChecklistEntity
{
    public long Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public WorkspaceEntity Workspace { get; set; } = null!;
    public string? ResourceId { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Status { get; set; } = "open";
    public double Priority { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class SdkTestDbContext(DbContextOptions<SdkTestDbContext> options) : DbContext(options)
{
    public DbSet<WorkspaceEntity> Workspaces => Set<WorkspaceEntity>();
    public DbSet<ChecklistEntity> Checklists => Set<ChecklistEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<WorkspaceEntity>(b =>
        {
            b.ToTable("workspaces", "app");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.ResourceId).HasColumnName("resource_id");
            b.Property(x => x.Name).HasColumnName("name");
        });

        modelBuilder.Entity<ChecklistEntity>(b =>
        {
            b.ToTable("checklists", "app");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            b.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            b.Property(x => x.ResourceId).HasColumnName("resource_id").ValueGeneratedOnAddOrUpdate();
            b.Property(x => x.Code).HasColumnName("code");
            b.Property(x => x.Title).HasColumnName("title");
            b.Property(x => x.Status).HasColumnName("status");
            b.Property(x => x.Priority).HasColumnName("priority");
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.HasOne(x => x.Workspace)
                .WithMany(w => w.Checklists)
                .HasForeignKey(x => x.WorkspaceId);
        });
    }
}

public sealed class SdkTestDatabase : IAsyncDisposable
{
    public const string PrioritySortKeyColumn = "_ambit_k_idx_app_checklists_priority";

    public string AdminServerConnectionString { get; }
    public string AdminConnectionString { get; }
    public string DelegateConnectionString { get; }
    public string DelegatePooledConnectionString { get; }
    public string DatabaseName { get; }

    public Guid WorkspaceAlphaId { get; } = Guid.Parse("11111111-1111-4111-8111-111111111111");
    public Guid WorkspaceBetaId { get; } = Guid.Parse("22222222-2222-4222-8222-222222222222");

    private SdkTestDatabase(
        string adminServerConnStr,
        string adminConnStr,
        string delegateConnStr,
        string delegatePooledConnStr,
        string dbName)
    {
        AdminServerConnectionString = adminServerConnStr;
        AdminConnectionString = adminConnStr;
        DelegateConnectionString = delegateConnStr;
        DelegatePooledConnectionString = delegatePooledConnStr;
        DatabaseName = dbName;
    }

    public static async Task<SdkTestDatabase> CreateAsync(bool seedSchema = true, CancellationToken ct = default)
    {
        var host = Environment.GetEnvironmentVariable("AMBIT_PG_HOST") ?? "127.0.0.1";
        var port = Environment.GetEnvironmentVariable("AMBIT_PG_PORT") ?? "5432";
        var dbName = $"sdk_test_{Guid.NewGuid():N}"[..26];

        var adminServerConnStr = $"Host={host};Port={port};Database=postgres;Username=postgres;Pooling=false";
        var adminConnStr = $"Host={host};Port={port};Database={dbName};Username=postgres;Pooling=true;Maximum Pool Size=10";
        var delegateConnStr = $"Host={host};Port={port};Database={dbName};Username=sdk_app;Pooling=false";
        var delegatePooledConnStr = $"Host={host};Port={port};Database={dbName};Username=sdk_app;Pooling=true;Maximum Pool Size=10";

        await using (var conn = new NpgsqlConnection(adminServerConnStr))
        {
            await conn.OpenAsync(ct);

            await using var tplCheck = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = 'ambit_template' AND datistemplate)", conn);
            var hasTemplate = (bool)(await tplCheck.ExecuteScalarAsync(ct))!;

            var createSql = hasTemplate
                ? $"CREATE DATABASE \"{dbName}\" TEMPLATE ambit_template"
                : $"CREATE DATABASE \"{dbName}\"";

            await using var createCmd = new NpgsqlCommand(createSql, conn);
            await createCmd.ExecuteNonQueryAsync(ct);
        }

        var db = new SdkTestDatabase(adminServerConnStr, adminConnStr, delegateConnStr, delegatePooledConnStr, dbName);
        if (seedSchema)
            await db.BootstrapSchemaAndDataAsync(ct);

        return db;
    }

    private async Task BootstrapSchemaAndDataAsync(CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(AdminConnectionString);
        await conn.OpenAsync(ct);

        await using var cmd = new NpgsqlCommand("""
            CREATE EXTENSION IF NOT EXISTS pg_ambit;
            CREATE SCHEMA IF NOT EXISTS app;

            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'sdk_app') THEN
                    CREATE ROLE sdk_app LOGIN;
                END IF;
            END $$;

            INSERT INTO ambit.db_roles (pg_role, mode, principal_id, allowed_scope_resource_id)
            VALUES ('sdk_app', 'delegate', NULL, NULL)
            ON CONFLICT (pg_role) DO UPDATE
                SET mode = EXCLUDED.mode,
                    principal_id = EXCLUDED.principal_id,
                    allowed_scope_resource_id = EXCLUDED.allowed_scope_resource_id;

            INSERT INTO ambit.resource_types (id, allowed_parents) VALUES
                ('org',       '{}'),
                ('workspace', ARRAY['org']),
                ('checklist', ARRAY['workspace'])
            ON CONFLICT (id) DO NOTHING;

            INSERT INTO ambit.permissions (id, resource_type) VALUES
                ('workspaces.read',     'workspace'),
                ('checklists.read',     'checklist'),
                ('checklists.create',   'checklist'),
                ('checklists.edit',     'checklist'),
                ('checklists.delete',   'checklist'),
                ('checklists.finish',   'checklist'),
                ('checklists.reopen',   'checklist'),
                ('checklists.share',    'checklist')
            ON CONFLICT (id) DO NOTHING;

            INSERT INTO ambit.roles (id, name) VALUES
                ('owner',  'Owner'),
                ('editor', 'Editor'),
                ('viewer', 'Viewer')
            ON CONFLICT (id) DO NOTHING;

            INSERT INTO ambit.role_permissions (role_id, permission_id) VALUES
                ('owner',  'workspaces.read'),
                ('owner',  'checklists.read'),
                ('owner',  'checklists.create'),
                ('owner',  'checklists.edit'),
                ('owner',  'checklists.delete'),
                ('owner',  'checklists.finish'),
                ('owner',  'checklists.reopen'),
                ('owner',  'checklists.share'),
                ('editor', 'workspaces.read'),
                ('editor', 'checklists.read'),
                ('editor', 'checklists.edit'),
                ('editor', 'checklists.finish'),
                ('viewer', 'workspaces.read'),
                ('viewer', 'checklists.read')
            ON CONFLICT (role_id, permission_id) DO NOTHING;

            CREATE TABLE app.workspaces (
                id          uuid PRIMARY KEY,
                resource_id text NOT NULL UNIQUE REFERENCES ambit.resources(id),
                name        text NOT NULL
            );

            CREATE TABLE app.checklists (
                id           bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                workspace_id uuid NOT NULL REFERENCES app.workspaces(id) ON DELETE CASCADE,
                resource_id  text UNIQUE REFERENCES ambit.resources(id),
                code         text NOT NULL,
                title        text NOT NULL,
                status       text NOT NULL DEFAULT 'open',
                priority     double precision NOT NULL DEFAULT 1.0,
                created_at   timestamptz NOT NULL DEFAULT now()
            );

            GRANT USAGE ON SCHEMA app TO sdk_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON app.workspaces, app.checklists TO sdk_app;
            GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA app TO sdk_app;

            SELECT ambit.protect_table(
                p_table             => 'app.workspaces'::regclass,
                p_resource_type     => 'workspace',
                p_select_permission => 'workspaces.read',
                p_owns_resource     => true
            );

            SELECT ambit.protect_table(
                p_table                     => 'app.checklists'::regclass,
                p_resource_type             => 'checklist',
                p_select_permission         => 'checklists.read',
                p_insert_permission         => 'checklists.create',
                p_delete_permission         => 'checklists.delete',
                p_update_default_permission => 'checklists.edit',
                p_resource_column           => 'resource_id',
                p_owns_resource             => true,
                p_parent_column             => 'workspace_id',
                p_parent_table              => 'app.workspaces'::regclass,
                p_creator_role              => 'owner'
            );

            SELECT ambit.set_column_policy(
                'app.checklists'::regclass, 'status', 'action_only',
                NULL, NULL, ARRAY['checklists.finish', 'checklists.reopen']
            );

            SELECT ambit.register_action(
                'checklists.finish',
                'checklists.finish',
                'UPDATE app.checklists SET status = ''finished'' WHERE resource_id = $1->>''resource_id'' RETURNING jsonb_build_object(''ok'', true, ''id'', id, ''status'', status)',
                NULL
            );

            SELECT ambit.register_action(
                'checklists.reopen',
                'checklists.reopen',
                'UPDATE app.checklists SET status = ''open'' WHERE resource_id = $1->>''resource_id'' RETURNING jsonb_build_object(''ok'', true, ''id'', id, ''status'', status)',
                NULL
            );

            SELECT ambit.register_action(
                'checklists.share',
                'checklists.share',
                'SELECT ambit.action_grant($1->>''resource_id'', $1->>''target_principal'', $1->>''role_key'')',
                ARRAY['viewer', 'editor']
            );

            SELECT ambit.create_sort_index('app.checklists'::regclass, 'idx_app_checklists_priority', 'priority', 'id');

            SELECT ambit.create_resource('org:acme', NULL, 'org', 'Acme');
            SELECT ambit.create_resource('ws:alpha', 'org:acme', 'workspace', 'Alpha');
            SELECT ambit.create_resource('ws:beta',  'org:acme', 'workspace', 'Beta');

            INSERT INTO app.workspaces (id, resource_id, name) VALUES
                ('11111111-1111-4111-8111-111111111111', 'ws:alpha', 'Alpha'),
                ('22222222-2222-4222-8222-222222222222', 'ws:beta',  'Beta');

            INSERT INTO app.checklists (id, workspace_id, code, title, status, priority, created_at) VALUES
                (1, '11111111-1111-4111-8111-111111111111', 'CHK-01', 'Deploy API',       'open', 10.0, '2026-01-01T00:00:00Z'),
                (2, '11111111-1111-4111-8111-111111111111', 'CHK-02', 'Rotate Keys',      'open', 20.0, '2026-01-02T00:00:00Z'),
                (3, '11111111-1111-4111-8111-111111111111', 'CHK-03', 'Audit RLS',        'open', 30.0, '2026-01-03T00:00:00Z'),
                (4, '11111111-1111-4111-8111-111111111111', 'CHK-04', 'Verify Backups',   'open', 40.0, '2026-01-04T00:00:00Z'),
                (5, '11111111-1111-4111-8111-111111111111', 'CHK-05', 'Review Logs',      'open', 50.0, '2026-01-05T00:00:00Z'),
                (6, '22222222-2222-4222-8222-222222222222', 'CHK-06', 'Beta Secret Plan', 'open', 15.0, '2026-01-06T00:00:00Z');
            SELECT setval(pg_get_serial_sequence('app.checklists', 'id'), 100);

            INSERT INTO ambit.principals (id, principal_type, display_name) VALUES
                ('user:alice', 'user', 'Alice Owner'),
                ('user:bob',   'user', 'Bob Editor'),
                ('user:carol', 'user', 'Carol Viewer'),
                ('user:dave',  'user', 'Dave Beta Owner');

            INSERT INTO ambit.grants (subject_id, role_id, resource_id) VALUES
                ('user:alice', 'owner',  'ws:alpha'),
                ('user:bob',   'editor', 'ws:alpha'),
                ('user:carol', 'viewer', 'ws:alpha'),
                ('user:dave',  'owner',  'ws:beta');
            """, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();

        await using var conn = new NpgsqlConnection(AdminServerConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{DatabaseName}\" WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
    }
}
