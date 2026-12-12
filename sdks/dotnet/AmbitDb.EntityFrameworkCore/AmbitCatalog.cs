using System.Data;
using System.Data.Common;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace AmbitDb.EntityFrameworkCore;

/// <summary>
/// Marker interface for domain entities that carry an AmbitDB <c>ambit.resources.id</c> reference
/// (either owning their own resource node or borrowing a parent entity's resource ID).
/// </summary>
public interface IHasResourceId
{
    string ResourceId { get; }
}

/// <summary>
/// Domain entity whose lifecycle (<c>Added</c>, <c>Modified</c>, <c>Deleted</c>) is automatically synchronized
/// with <c>ambit.resources</c> inside the same <see cref="DbContext.SaveChanges()"/> /
/// <see cref="DbContext.SaveChangesAsync(CancellationToken)"/> database transaction.
/// </summary>
public interface IAmbitResourceEntity : IHasResourceId
{
    string ResourceType { get; }
    string? ParentResourceId { get; }
    string ResourceName => ResourceId;
    bool IsResourceActive => true;
}

/// <summary>
/// Read-only / LINQ-queryable entity mapped to <c>ambit.principals</c>.
/// Excluded from EF Core migrations when registered via <see cref="AmbitCatalogModelBuilderExtensions.AddAmbitCatalog"/>.
/// </summary>
public sealed class AmbitPrincipal
{
    public string Id { get; set; } = string.Empty;
    public string PrincipalType { get; set; } = "user";
    public string DisplayName { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public DateTimeOffset? ExpiresAt { get; set; }
}

/// <summary>
/// Read-only / LINQ-queryable entity mapped to <c>ambit.group_members</c>.
/// </summary>
public sealed class AmbitGroupMember
{
    public string GroupId { get; set; } = string.Empty;
    public string MemberId { get; set; } = string.Empty;
}

/// <summary>
/// Read-only / LINQ-queryable entity mapped to <c>ambit.resource_types</c>.
/// </summary>
public sealed class AmbitResourceType
{
    public string Id { get; set; } = string.Empty;
    public string[] AllowedParents { get; set; } = [];
}

/// <summary>
/// Read-only / LINQ-queryable entity mapped to <c>ambit.resources</c>.
/// </summary>
public sealed class AmbitResource
{
    public string Id { get; set; } = string.Empty;
    public string? ParentId { get; set; }
    public string ResourceType { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public long Tin { get; set; }
    public long Tout { get; set; }
}

/// <summary>
/// Read-only / LINQ-queryable entity mapped to <c>ambit.roles</c>.
/// </summary>
public sealed class AmbitRole
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

/// <summary>
/// Read-only / LINQ-queryable entity mapped to <c>ambit.permissions</c>.
/// </summary>
public sealed class AmbitPermission
{
    public string Id { get; set; } = string.Empty;
    public string? ResourceType { get; set; }
}

/// <summary>
/// Read-only / LINQ-queryable entity mapped to <c>ambit.role_permissions</c>.
/// </summary>
public sealed class AmbitRolePermission
{
    public string RoleId { get; set; } = string.Empty;
    public string PermissionId { get; set; } = string.Empty;
}

/// <summary>
/// Read-only / LINQ-queryable entity mapped to <c>ambit.grants</c>.
/// </summary>
public sealed class AmbitGrant
{
    public string Id { get; set; } = string.Empty;
    public string SubjectId { get; set; } = string.Empty;
    public string RoleId { get; set; } = string.Empty;
    public string ResourceId { get; set; } = string.Empty;
    public DateTimeOffset? ValidFrom { get; set; }
    public DateTimeOffset? ValidUntil { get; set; }
}

/// <summary>
/// Represents a staged role grant queued via <see cref="AmbitCatalogUnitOfWorkExtensions.GrantRole"/>
/// that will be flushed inside the same database transaction when <c>SaveChanges</c> / <c>SaveChangesAsync</c> runs.
/// <see cref="ValidFrom"/> and <see cref="ValidUntil"/> remain mutable until <c>SaveChanges</c> executes.
/// </summary>
public sealed class AmbitStagedGrant
{
    internal AmbitStagedGrant(
        string subjectId,
        string resourceId,
        string roleKey,
        DateTimeOffset? validFrom,
        DateTimeOffset? validUntil)
    {
        SubjectId = subjectId;
        ResourceId = resourceId;
        RoleKey = roleKey;
        ValidFrom = validFrom;
        ValidUntil = validUntil;
    }

    public string SubjectId { get; }
    public string ResourceId { get; }
    public string RoleKey { get; }
    public DateTimeOffset? ValidFrom { get; set; }
    public DateTimeOffset? ValidUntil { get; set; }

    /// <summary>
    /// Populated with the persisted <c>ambit.grants.id</c> once <c>SaveChanges</c> / <c>SaveChangesAsync</c> flushes.
    /// </summary>
    public string? GrantId { get; internal set; }
}

internal static class AmbitModelAnnotations
{
    public const string IsAmbitResource = "Ambit:IsResource";
    public const string ResourcePropertyName = "Ambit:ResourcePropertyName";
    public const string ResourceColumnOverride = "Ambit:ResourceColumnOverride";
    public const string ResourceType = "Ambit:ResourceType";
    public const string OwnsResource = "Ambit:OwnsResource";
    public const string ParentPropertyName = "Ambit:ParentPropertyName";
    public const string ParentColumnOverride = "Ambit:ParentColumnOverride";
    public const string ParentEntityType = "Ambit:ParentEntityType";
    public const string ParentTable = "Ambit:ParentTable";
    public const string CreatorRoleKey = "Ambit:CreatorRoleKey";
    public const string AllowedParents = "Ambit:AllowedParents";
}

public static class AmbitCatalogModelBuilderExtensions
{
    /// <summary>
    /// Maps <c>ambit.*</c> catalog tables (<see cref="AmbitGrant"/>, <see cref="AmbitPrincipal"/>,
    /// <see cref="AmbitGroupMember"/>, <see cref="AmbitResource"/>, <see cref="AmbitResourceType"/>,
    /// <see cref="AmbitRole"/>, <see cref="AmbitPermission"/>, <see cref="AmbitRolePermission"/>) onto
    /// <paramref name="modelBuilder"/> for LINQ queries while excluding all <c>ambit.*</c> tables from
    /// EF Core migrations and <c>EnsureCreated</c>, and registers <see cref="AmbitDbFunctions"/>.
    /// </summary>
    public static ModelBuilder AddAmbitCatalog(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.UseAmbitDbFunctions();

        modelBuilder.Entity<AmbitPrincipal>(b =>
        {
            b.ToTable("principals", "ambit", t => t.ExcludeFromMigrations());
            b.Metadata.SetIsTableExcludedFromMigrations(true);
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.PrincipalType).HasColumnName("principal_type");
            b.Property(x => x.DisplayName).HasColumnName("display_name");
            b.Property(x => x.IsActive).HasColumnName("is_active");
            b.Property(x => x.ExpiresAt).HasColumnName("expires_at");
        });

        modelBuilder.Entity<AmbitGroupMember>(b =>
        {
            b.ToTable("group_members", "ambit", t => t.ExcludeFromMigrations());
            b.Metadata.SetIsTableExcludedFromMigrations(true);
            b.HasKey(x => new { x.GroupId, x.MemberId });
            b.Property(x => x.GroupId).HasColumnName("group_id");
            b.Property(x => x.MemberId).HasColumnName("member_id");
        });

        modelBuilder.Entity<AmbitResourceType>(b =>
        {
            b.ToTable("resource_types", "ambit", t => t.ExcludeFromMigrations());
            b.Metadata.SetIsTableExcludedFromMigrations(true);
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.AllowedParents).HasColumnName("allowed_parents");
        });

        modelBuilder.Entity<AmbitResource>(b =>
        {
            b.ToTable("resources", "ambit", t => t.ExcludeFromMigrations());
            b.Metadata.SetIsTableExcludedFromMigrations(true);
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.ParentId).HasColumnName("parent_id");
            b.Property(x => x.ResourceType).HasColumnName("resource_type");
            b.Property(x => x.Name).HasColumnName("name");
            b.Property(x => x.IsActive).HasColumnName("is_active");
            b.Property(x => x.Tin).HasColumnName("tin");
            b.Property(x => x.Tout).HasColumnName("tout");
        });

        modelBuilder.Entity<AmbitRole>(b =>
        {
            b.ToTable("roles", "ambit", t => t.ExcludeFromMigrations());
            b.Metadata.SetIsTableExcludedFromMigrations(true);
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.Name).HasColumnName("name");
        });

        modelBuilder.Entity<AmbitPermission>(b =>
        {
            b.ToTable("permissions", "ambit", t => t.ExcludeFromMigrations());
            b.Metadata.SetIsTableExcludedFromMigrations(true);
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.ResourceType).HasColumnName("resource_type");
        });

        modelBuilder.Entity<AmbitRolePermission>(b =>
        {
            b.ToTable("role_permissions", "ambit", t => t.ExcludeFromMigrations());
            b.Metadata.SetIsTableExcludedFromMigrations(true);
            b.HasKey(x => new { x.RoleId, x.PermissionId });
            b.Property(x => x.RoleId).HasColumnName("role_id");
            b.Property(x => x.PermissionId).HasColumnName("permission_id");
        });

        modelBuilder.Entity<AmbitGrant>(b =>
        {
            b.ToTable("grants", "ambit", t => t.ExcludeFromMigrations());
            b.Metadata.SetIsTableExcludedFromMigrations(true);
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.SubjectId).HasColumnName("subject_id");
            b.Property(x => x.RoleId).HasColumnName("role_id");
            b.Property(x => x.ResourceId).HasColumnName("resource_id");
            b.Property(x => x.ValidFrom).HasColumnName("valid_from");
            b.Property(x => x.ValidUntil).HasColumnName("valid_until");
        });

        return modelBuilder;
    }

    /// <summary>
    /// Marks <typeparamref name="TEntity"/> as an AmbitDB-indexed resource table so
    /// <see cref="AmbitPaginationExtensions.ToAmbitPageAsync{T}(IQueryable{T}, string, string, int, string?, CancellationToken)"/>
    /// knows its resource property and <see cref="AmbitSchemaExtensions.EnsureAmbitSchemaAsync"/> automatically
    /// calls <c>ambit.index_table(...)</c> for this entity's table.
    /// </summary>
    public static EntityTypeBuilder<TEntity> HasAmbitResource<TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        Expression<Func<TEntity, string?>> resourceColumn,
        string? resourceType = null,
        bool? ownsResource = null,
        Expression<Func<TEntity, object?>>? parentColumn = null,
        Type? parentEntityType = null,
        string? parentTable = null,
        string? creatorRoleKey = null,
        IReadOnlyList<string>? allowedParents = null)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(resourceColumn);

        var resPropName = ExtractMemberName(resourceColumn.Body, nameof(resourceColumn));
        var parentPropName = parentColumn is null ? null : ExtractMemberName(parentColumn.Body, nameof(parentColumn));

        ApplyAmbitResourceAnnotations(
            builder,
            resourcePropertyName: resPropName,
            resourceColumnOverride: null,
            resourceType: resourceType,
            ownsResource: ownsResource,
            parentPropertyName: parentPropName,
            parentColumnOverride: null,
            parentEntityType: parentEntityType,
            parentTable: parentTable,
            creatorRoleKey: creatorRoleKey,
            allowedParents: allowedParents);

        return builder;
    }

    /// <summary>
    /// Marks <typeparamref name="TEntity"/> as an AmbitDB-indexed resource table using its <c>ResourceId</c> property
    /// (or explicit property/column name) and optional <paramref name="parentColumn"/> expression.
    /// </summary>
    public static EntityTypeBuilder<TEntity> HasAmbitResource<TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        string? resourceType,
        Expression<Func<TEntity, object?>> parentColumn,
        bool? ownsResource = null,
        Type? parentEntityType = null,
        string? parentTable = null,
        string? creatorRoleKey = null,
        IReadOnlyList<string>? allowedParents = null)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(parentColumn);

        var resPropName = ResolveDefaultResourcePropertyName(typeof(TEntity), builder.Metadata);
        var parentPropName = ExtractMemberName(parentColumn.Body, nameof(parentColumn));

        ApplyAmbitResourceAnnotations(
            builder,
            resourcePropertyName: resPropName,
            resourceColumnOverride: null,
            resourceType: resourceType,
            ownsResource: ownsResource,
            parentPropertyName: parentPropName,
            parentColumnOverride: null,
            parentEntityType: parentEntityType,
            parentTable: parentTable,
            creatorRoleKey: creatorRoleKey,
            allowedParents: allowedParents);

        return builder;
    }

    /// <summary>
    /// Marks <typeparamref name="TEntity"/> as an AmbitDB-indexed resource table using property or column names
    /// (defaulting to the <c>ResourceId</c> property on <typeparamref name="TEntity"/> when omitted).
    /// </summary>
    public static EntityTypeBuilder<TEntity> HasAmbitResource<TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        string? resourceType = null,
        string? resourceColumnName = null,
        bool? ownsResource = null,
        string? parentColumnName = null,
        Type? parentEntityType = null,
        string? parentTable = null,
        string? creatorRoleKey = null,
        IReadOnlyList<string>? allowedParents = null)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(builder);

        string? resPropName;
        string? resColOverride = null;
        if (string.IsNullOrWhiteSpace(resourceColumnName))
        {
            resPropName = ResolveDefaultResourcePropertyName(typeof(TEntity), builder.Metadata);
        }
        else if (builder.Metadata.FindProperty(resourceColumnName) is { } matchedProp)
        {
            resPropName = matchedProp.Name;
        }
        else if (typeof(TEntity).GetProperty(resourceColumnName) is { } clrProp)
        {
            resPropName = clrProp.Name;
        }
        else
        {
            resPropName = builder.Metadata.GetProperties()
                .FirstOrDefault(p => string.Equals(p.GetColumnName(), resourceColumnName, StringComparison.OrdinalIgnoreCase))
                ?.Name;
            resColOverride = resourceColumnName;
        }

        string? parentPropName = null;
        string? parentColOverride = null;
        if (!string.IsNullOrWhiteSpace(parentColumnName))
        {
            if (builder.Metadata.FindProperty(parentColumnName) is { } pProp)
                parentPropName = pProp.Name;
            else if (typeof(TEntity).GetProperty(parentColumnName) is { } pClr)
                parentPropName = pClr.Name;
            else
                parentColOverride = parentColumnName;
        }

        ApplyAmbitResourceAnnotations(
            builder,
            resourcePropertyName: resPropName,
            resourceColumnOverride: resColOverride,
            resourceType: resourceType,
            ownsResource: ownsResource,
            parentPropertyName: parentPropName,
            parentColumnOverride: parentColOverride,
            parentEntityType: parentEntityType,
            parentTable: parentTable,
            creatorRoleKey: creatorRoleKey,
            allowedParents: allowedParents);

        return builder;
    }

    private static void ApplyAmbitResourceAnnotations<TEntity>(
        EntityTypeBuilder<TEntity> builder,
        string? resourcePropertyName,
        string? resourceColumnOverride,
        string? resourceType,
        bool? ownsResource,
        string? parentPropertyName,
        string? parentColumnOverride,
        Type? parentEntityType,
        string? parentTable,
        string? creatorRoleKey,
        IReadOnlyList<string>? allowedParents)
        where TEntity : class
    {
        AmbitDbModelBuilderExtensions.EnsureAmbitDbFunctionsRegistered(builder.Metadata.Model);

        builder.HasAnnotation(AmbitModelAnnotations.IsAmbitResource, true);
        if (!string.IsNullOrWhiteSpace(resourcePropertyName))
            builder.HasAnnotation(AmbitModelAnnotations.ResourcePropertyName, resourcePropertyName);
        if (!string.IsNullOrWhiteSpace(resourceColumnOverride))
            builder.HasAnnotation(AmbitModelAnnotations.ResourceColumnOverride, resourceColumnOverride);
        if (!string.IsNullOrWhiteSpace(resourceType))
            builder.HasAnnotation(AmbitModelAnnotations.ResourceType, resourceType);

        if (ownsResource.HasValue)
            builder.HasAnnotation(AmbitModelAnnotations.OwnsResource, ownsResource.Value);

        if (!string.IsNullOrWhiteSpace(parentPropertyName))
            builder.HasAnnotation(AmbitModelAnnotations.ParentPropertyName, parentPropertyName);
        if (!string.IsNullOrWhiteSpace(parentColumnOverride))
            builder.HasAnnotation(AmbitModelAnnotations.ParentColumnOverride, parentColumnOverride);
        if (parentEntityType is not null)
            builder.HasAnnotation(AmbitModelAnnotations.ParentEntityType, parentEntityType);
        if (!string.IsNullOrWhiteSpace(parentTable))
            builder.HasAnnotation(AmbitModelAnnotations.ParentTable, parentTable);
        if (!string.IsNullOrWhiteSpace(creatorRoleKey))
            builder.HasAnnotation(AmbitModelAnnotations.CreatorRoleKey, creatorRoleKey);
        if (allowedParents is not null)
            builder.HasAnnotation(AmbitModelAnnotations.AllowedParents, allowedParents.ToArray());
    }

    private static string ResolveDefaultResourcePropertyName(Type clrType, IMutableEntityType entityType)
    {
        if (entityType.FindProperty("ResourceId") is { } p1)
            return p1.Name;
        if (clrType.GetProperty("ResourceId") is { } clr1)
            return clr1.Name;
        if (entityType.GetProperties().FirstOrDefault(
                p => string.Equals(p.Name, "ResourceId", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(p.Name, "resource_id", StringComparison.OrdinalIgnoreCase)) is { } p2)
        {
            return p2.Name;
        }

        throw new InvalidOperationException(
            $"Entity '{clrType.Name}' does not have a 'ResourceId' property. Pass an explicit resourceColumn selector to HasAmbitResource(...).");
    }

    private static string ExtractMemberName(Expression body, string paramName)
    {
        while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary)
            body = unary.Operand;

        if (body is MemberExpression member)
            return member.Member.Name;

        throw new ArgumentException($"Expression '{body}' must select a direct property on the entity.", paramName);
    }
}

public static class AmbitSchemaExtensions
{
    private sealed record ResolvedAmbitEntity(
        IEntityType EntityType,
        string QualifiedTable,
        string ResourceColumn,
        string? ResourceType,
        bool OwnsResource,
        string? ParentColumn,
        string? ParentQualifiedTable,
        IEntityType? ParentEntityType,
        string? CreatorRoleKey,
        string[]? ExplicitAllowedParents);

    /// <summary>
    /// Ensures <c>pg_ambit</c> is installed and applies <c>ambit.index_table(...)</c> in parent-first dependency
    /// order for every entity configured with <see cref="AmbitCatalogModelBuilderExtensions.HasAmbitResource{TEntity}(EntityTypeBuilder{TEntity}, Expression{Func{TEntity, string?}}, string?, bool, Expression{Func{TEntity, object?}}?, Type?, string?, string?, IReadOnlyList{string}?)"/>
    /// on <paramref name="dbContext"/>. Ideal for <c>EnsureCreated</c> or startup <c>SchemaSync</c> flows.
    /// </summary>
    public static async Task EnsureAmbitSchemaAsync(
        this DbContext dbContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);

        await dbContext.Database
            .ExecuteSqlRawAsync("CREATE EXTENSION IF NOT EXISTS pg_ambit;", cancellationToken)
            .ConfigureAwait(false);

        var resolved = ResolveIndexedEntities(dbContext.Model);
        if (resolved.Count == 0)
            return;

        // Ensure referenced resource_types exist before indexing tables that own resources.
        foreach (var item in resolved)
        {
            if (string.IsNullOrWhiteSpace(item.ResourceType))
                continue;

            if (item.ExplicitAllowedParents is not null)
            {
                await dbContext.DefineResourceTypeAsync(item.ResourceType, item.ExplicitAllowedParents, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                var inferredParentType = item.ParentEntityType?
                    .FindAnnotation(AmbitModelAnnotations.ResourceType)?.Value as string;

                if (!string.IsNullOrWhiteSpace(inferredParentType))
                {
                    var pId = new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = item.ResourceType };
                    var pParent = new NpgsqlParameter("p_parent", NpgsqlDbType.Text) { Value = inferredParentType };
                    await dbContext.Database.ExecuteSqlRawAsync(
                        """
                        INSERT INTO ambit.resource_types (id, allowed_parents)
                        VALUES (@p_id, ARRAY[@p_parent]::text[])
                        ON CONFLICT (id) DO UPDATE
                        SET allowed_parents = (
                            SELECT ARRAY(
                                SELECT DISTINCT u
                                FROM unnest(ambit.resource_types.allowed_parents || EXCLUDED.allowed_parents) AS u
                            )
                        )
                        """,
                        [pId, pParent],
                        cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var pId = new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = item.ResourceType };
                    await dbContext.Database.ExecuteSqlRawAsync(
                        """
                        INSERT INTO ambit.resource_types (id, allowed_parents)
                        VALUES (@p_id, ARRAY[]::text[])
                        ON CONFLICT (id) DO NOTHING
                        """,
                        [pId],
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }

        foreach (var item in resolved)
        {
            var pTblCheck = new NpgsqlParameter("p_tbl_check", NpgsqlDbType.Text) { Value = item.QualifiedTable };
            var existsRows = await dbContext.Database
                .SqlQueryRaw<bool>("SELECT pg_catalog.to_regclass(@p_tbl_check) IS NOT NULL AS \"Value\"", pTblCheck)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            if (existsRows.Count == 0 || !existsRows[0])
                continue;

            await dbContext.IndexTableAsync(
                tableName: item.QualifiedTable,
                resourceColumn: item.ResourceColumn,
                resourceType: item.ResourceType,
                ownsResource: item.OwnsResource,
                parentColumn: item.ParentColumn,
                parentTable: item.ParentQualifiedTable,
                creatorRoleKey: item.CreatorRoleKey,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ensures <c>pg_ambit</c> is installed and applies <c>ambit.index_table(...)</c> for every entity configured
    /// with <c>HasAmbitResource(...)</c> on the owning <see cref="DbContext"/>.
    /// </summary>
    public static Task EnsureAmbitIndexedTablesAsync(
        this DatabaseFacade database,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        var currentContext = database.GetService<ICurrentDbContext>().Context;
        return currentContext.EnsureAmbitSchemaAsync(cancellationToken);
    }

    private static List<ResolvedAmbitEntity> ResolveIndexedEntities(IModel model)
    {
        var items = new List<ResolvedAmbitEntity>();
        var byEntityType = new Dictionary<IEntityType, ResolvedAmbitEntity>();

        foreach (var entityType in model.GetEntityTypes())
        {
            if (entityType.FindAnnotation(AmbitModelAnnotations.IsAmbitResource)?.Value is not true)
                continue;

            var tableName = entityType.GetTableName();
            if (string.IsNullOrWhiteSpace(tableName))
                continue;

            var schema = entityType.GetSchema();
            var storeObject = StoreObjectIdentifier.Table(tableName, schema);
            var qualifiedTable = FormatQualifiedRegclass(schema, tableName);

            var resColOverride = entityType.FindAnnotation(AmbitModelAnnotations.ResourceColumnOverride)?.Value as string;
            var resPropName = entityType.FindAnnotation(AmbitModelAnnotations.ResourcePropertyName)?.Value as string ?? "ResourceId";
            var resColumn = resColOverride
                ?? entityType.FindProperty(resPropName)?.GetColumnName(storeObject)
                ?? throw new InvalidOperationException(
                    $"Could not resolve database column name for resource property '{resPropName}' on '{entityType.DisplayName()}'.");

            var resourceType = entityType.FindAnnotation(AmbitModelAnnotations.ResourceType)?.Value as string;
            var ownsResource = entityType.FindAnnotation(AmbitModelAnnotations.OwnsResource)?.Value is true;
            var creatorRoleKey = entityType.FindAnnotation(AmbitModelAnnotations.CreatorRoleKey)?.Value as string;
            var allowedParents = entityType.FindAnnotation(AmbitModelAnnotations.AllowedParents)?.Value as string[];

            var parentColOverride = entityType.FindAnnotation(AmbitModelAnnotations.ParentColumnOverride)?.Value as string;
            var parentPropName = entityType.FindAnnotation(AmbitModelAnnotations.ParentPropertyName)?.Value as string;
            var parentColumn = parentColOverride
                ?? (parentPropName is not null ? entityType.FindProperty(parentPropName)?.GetColumnName(storeObject) : null);

            var explicitParentTable = entityType.FindAnnotation(AmbitModelAnnotations.ParentTable)?.Value as string;
            var explicitParentClr = entityType.FindAnnotation(AmbitModelAnnotations.ParentEntityType)?.Value as Type;
            IEntityType? parentEntity = explicitParentClr is not null ? model.FindEntityType(explicitParentClr) : null;

            if (parentEntity is null && parentPropName is not null)
            {
                var fk = entityType.GetForeignKeys()
                    .FirstOrDefault(f => f.Properties.Count == 1
                                         && string.Equals(f.Properties[0].Name, parentPropName, StringComparison.Ordinal)
                                         && f.PrincipalEntityType.ClrType != typeof(AmbitResource));
                if (fk is not null)
                    parentEntity = fk.PrincipalEntityType;
            }

            string? parentQualifiedTable = explicitParentTable;
            if (string.IsNullOrWhiteSpace(parentQualifiedTable)
                && parentEntity is not null
                && parentEntity.FindAnnotation(AmbitModelAnnotations.IsAmbitResource)?.Value is true)
            {
                var pTable = parentEntity.GetTableName();
                if (!string.IsNullOrWhiteSpace(pTable))
                    parentQualifiedTable = FormatQualifiedRegclass(parentEntity.GetSchema(), pTable);
            }

            var resolved = new ResolvedAmbitEntity(
                entityType,
                qualifiedTable,
                resColumn,
                resourceType,
                ownsResource,
                parentColumn,
                parentQualifiedTable,
                parentEntity,
                creatorRoleKey,
                allowedParents);

            items.Add(resolved);
            byEntityType[entityType] = resolved;
        }

        // Topological sort: parent tables first so owns_resource triggers / parent lookups resolve cleanly.
        var ordered = new List<ResolvedAmbitEntity>(items.Count);
        var visited = new HashSet<IEntityType>();

        void Visit(ResolvedAmbitEntity node)
        {
            if (!visited.Add(node.EntityType))
                return;

            if (node.ParentEntityType is not null && byEntityType.TryGetValue(node.ParentEntityType, out var parentNode))
                Visit(parentNode);

            ordered.Add(node);
        }

        foreach (var item in items)
            Visit(item);

        return ordered;
    }

    internal static string FormatQualifiedRegclass(string? schema, string tableName)
    {
        var escapedTable = tableName.Replace("\"", "\"\"", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(schema))
            return $"\"{escapedTable}\"";

        var escapedSchema = schema.Replace("\"", "\"\"", StringComparison.Ordinal);
        return $"\"{escapedSchema}\".\"{escapedTable}\"";
    }
}

public static class AmbitCatalogUnitOfWorkExtensions
{
    internal interface IAmbitCatalogOperation
    {
        void Execute(DbConnection connection, DbTransaction transaction);
        Task ExecuteAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken);
    }

    internal sealed class AmbitPendingCatalogChanges
    {
        public List<IAmbitCatalogOperation> PreSaveOperations { get; } = [];
        public List<IAmbitCatalogOperation> PostSaveOperations { get; } = [];
        public IDbContextTransaction? OwnedTransaction { get; set; }
        public bool InRetryWrapper { get; set; }

        public bool HasPending => PreSaveOperations.Count > 0 || PostSaveOperations.Count > 0;

        public void Clear()
        {
            PreSaveOperations.Clear();
            PostSaveOperations.Clear();
        }
    }

    private static readonly ConditionalWeakTable<DbContext, AmbitPendingCatalogChanges> PendingByContext = new();

    internal static AmbitPendingCatalogChanges GetOrCreatePending(DbContext dbContext)
        => PendingByContext.GetOrCreateValue(dbContext);

    internal static bool TryGetPending(DbContext dbContext, out AmbitPendingCatalogChanges pending)
        => PendingByContext.TryGetValue(dbContext, out pending!);

    // -------------------------------------------------------------------------
    // Queryable Catalog Sets on ANY DbContext (requires modelBuilder.AddAmbitCatalog())
    // -------------------------------------------------------------------------

    public static IQueryable<AmbitGrant> AmbitGrants(this DbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        return dbContext.Set<AmbitGrant>().AsNoTracking();
    }

    public static IQueryable<AmbitPrincipal> AmbitPrincipals(this DbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        return dbContext.Set<AmbitPrincipal>().AsNoTracking();
    }

    public static IQueryable<AmbitGroupMember> AmbitGroupMembers(this DbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        return dbContext.Set<AmbitGroupMember>().AsNoTracking();
    }

    public static IQueryable<AmbitResource> AmbitResources(this DbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        return dbContext.Set<AmbitResource>().AsNoTracking();
    }

    public static IQueryable<AmbitResourceType> AmbitResourceTypes(this DbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        return dbContext.Set<AmbitResourceType>().AsNoTracking();
    }

    public static IQueryable<AmbitRole> AmbitRoles(this DbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        return dbContext.Set<AmbitRole>().AsNoTracking();
    }

    public static IQueryable<AmbitPermission> AmbitPermissions(this DbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        return dbContext.Set<AmbitPermission>().AsNoTracking();
    }

    public static IQueryable<AmbitRolePermission> AmbitRolePermissions(this DbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        return dbContext.Set<AmbitRolePermission>().AsNoTracking();
    }

    // -------------------------------------------------------------------------
    // Same-Transaction Staged Catalog Operations (flushed on SaveChanges / SaveChangesAsync)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Stages an idempotent <c>ambit.grant_role</c> operation to execute inside the same database transaction as
    /// <c>SaveChanges</c> / <c>SaveChangesAsync</c> (after entity inserts so newly inserted owned resources exist).
    /// Auto-creates the <paramref name="subjectId"/> principal row if not already present.
    /// </summary>
    public static AmbitStagedGrant GrantRole(
        this DbContext dbContext,
        string subjectId,
        string resourceId,
        string roleKey,
        DateTimeOffset? validFrom = null,
        DateTimeOffset? validUntil = null)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleKey);

        var staged = new AmbitStagedGrant(subjectId, resourceId, roleKey, validFrom, validUntil);
        GetOrCreatePending(dbContext).PostSaveOperations.Add(new GrantRoleOperation(staged));
        return staged;
    }

    /// <summary>
    /// Stages an <c>ambit.revoke_role</c> operation to execute inside the same database transaction as
    /// <c>SaveChanges</c> / <c>SaveChangesAsync</c>.
    /// </summary>
    public static void RevokeRole(
        this DbContext dbContext,
        string subjectId,
        string resourceId,
        string roleKey)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleKey);

        GetOrCreatePending(dbContext).PostSaveOperations.Add(new RevokeRoleOperation(subjectId, resourceId, roleKey));
    }

    /// <summary>
    /// Stages an <c>ambit.revoke_grants</c> bulk revocation to execute inside the same database transaction as
    /// <c>SaveChanges</c> / <c>SaveChangesAsync</c>.
    /// </summary>
    public static void RevokeGrants(
        this DbContext dbContext,
        IReadOnlyList<string>? subjectIds = null,
        IReadOnlyList<string>? roleKeys = null,
        IReadOnlyList<string>? resourceIds = null)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        if (subjectIds is null && roleKeys is null && resourceIds is null)
        {
            throw new ArgumentException("At least one filter (subjectIds, roleKeys, or resourceIds) must be provided.");
        }

        if (subjectIds is { Count: 0 } || roleKeys is { Count: 0 } || resourceIds is { Count: 0 })
            return;

        GetOrCreatePending(dbContext).PostSaveOperations.Add(
            new RevokeGrantsOperation(
                subjectIds?.ToArray(),
                roleKeys?.ToArray(),
                resourceIds?.ToArray()));
    }

    /// <summary>
    /// Stages an <c>ambit.upsert_principal</c> operation to execute before entity changes inside the same
    /// database transaction as <c>SaveChanges</c> / <c>SaveChangesAsync</c>.
    /// </summary>
    public static void UpsertPrincipal(
        this DbContext dbContext,
        string principalId,
        string principalType = "user",
        string displayName = "",
        bool isActive = true,
        DateTimeOffset? expiresAt = null)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(principalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(principalType);

        GetOrCreatePending(dbContext).PreSaveOperations.Add(
            new UpsertPrincipalOperation(principalId, principalType, displayName ?? string.Empty, isActive, expiresAt));
    }

    /// <summary>
    /// Stages an <c>ambit.add_group_member</c> operation (auto-creating missing group/member principal rows)
    /// to execute inside the same database transaction as <c>SaveChanges</c> / <c>SaveChangesAsync</c>.
    /// </summary>
    public static void AddGroupMember(
        this DbContext dbContext,
        string groupId,
        string memberId)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberId);

        GetOrCreatePending(dbContext).PreSaveOperations.Add(new AddGroupMemberOperation(groupId, memberId));
    }

    /// <summary>
    /// Stages an <c>ambit.remove_group_member</c> operation to execute inside the same database transaction as
    /// <c>SaveChanges</c> / <c>SaveChangesAsync</c>.
    /// </summary>
    public static void RemoveGroupMember(
        this DbContext dbContext,
        string groupId,
        string memberId)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberId);

        GetOrCreatePending(dbContext).PreSaveOperations.Add(new RemoveGroupMemberOperation(groupId, memberId));
    }

    /// <summary>
    /// Stages an <c>ambit.ensure_resource</c> operation to execute before entity changes inside the same
    /// database transaction as <c>SaveChanges</c> / <c>SaveChangesAsync</c> (satisfying any FK from domain tables
    /// to <c>ambit.resources(id)</c>).
    /// </summary>
    public static void EnsureResource(
        this DbContext dbContext,
        string resourceId,
        string resourceType,
        string? parentId = null,
        string name = "",
        bool isActive = true)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceType);

        GetOrCreatePending(dbContext).PreSaveOperations.Add(
            new EnsureResourceOperation(resourceId, resourceType, parentId, name ?? string.Empty, isActive));
    }

    /// <summary>
    /// Stages an <c>ambit.set_resource_active</c> operation to execute inside the same database transaction as
    /// <c>SaveChanges</c> / <c>SaveChangesAsync</c>.
    /// </summary>
    public static void SetResourceActive(
        this DbContext dbContext,
        string resourceId,
        bool isActive)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

        GetOrCreatePending(dbContext).PreSaveOperations.Add(new SetResourceActiveOperation(resourceId, isActive));
    }

    /// <summary>
    /// Stages an <c>ambit.move_resource</c> operation to execute inside the same database transaction as
    /// <c>SaveChanges</c> / <c>SaveChangesAsync</c>.
    /// </summary>
    public static void MoveResource(
        this DbContext dbContext,
        string resourceId,
        string? newParentId)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

        GetOrCreatePending(dbContext).PreSaveOperations.Add(new MoveResourceOperation(resourceId, newParentId));
    }

    /// <summary>
    /// Stages an <c>ambit.delete_resource</c> operation to execute after entity deletions inside the same
    /// database transaction as <c>SaveChanges</c> / <c>SaveChangesAsync</c>.
    /// </summary>
    public static void DeleteResource(
        this DbContext dbContext,
        string resourceId)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

        GetOrCreatePending(dbContext).PostSaveOperations.Add(new DeleteResourceOperation(resourceId));
    }

    /// <summary>
    /// Clears any staged catalog operations on <paramref name="dbContext"/> that have not yet been saved.
    /// </summary>
    public static void ClearAmbitCatalogChanges(this DbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        if (TryGetPending(dbContext, out var pending))
            pending.Clear();
    }

    // -------------------------------------------------------------------------
    // Operation Implementations
    // -------------------------------------------------------------------------

    private sealed class GrantRoleOperation(AmbitStagedGrant staged) : IAmbitCatalogOperation
    {
        private DbCommand BuildCommand(DbConnection connection, DbTransaction transaction)
        {
            var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                SELECT ambit.grant_role(
                    p_subject_id  => @p_subject,
                    p_role_key    => @p_role,
                    p_resource_id => @p_resource,
                    p_valid_from  => @p_from,
                    p_valid_until => @p_until)
                """;
            cmd.Parameters.Add(new NpgsqlParameter("p_subject", NpgsqlDbType.Text) { Value = staged.SubjectId });
            cmd.Parameters.Add(new NpgsqlParameter("p_role", NpgsqlDbType.Text) { Value = staged.RoleKey });
            cmd.Parameters.Add(new NpgsqlParameter("p_resource", NpgsqlDbType.Text) { Value = staged.ResourceId });
            cmd.Parameters.Add(new NpgsqlParameter("p_from", NpgsqlDbType.TimestampTz)
            {
                Value = (object?)staged.ValidFrom ?? DBNull.Value
            });
            cmd.Parameters.Add(new NpgsqlParameter("p_until", NpgsqlDbType.TimestampTz)
            {
                Value = (object?)staged.ValidUntil ?? DBNull.Value
            });
            return cmd;
        }

        public void Execute(DbConnection connection, DbTransaction transaction)
        {
            using var cmd = BuildCommand(connection, transaction);
            staged.GrantId = cmd.ExecuteScalar() as string;
        }

        public async Task ExecuteAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
        {
            await using var cmd = BuildCommand(connection, transaction);
            staged.GrantId = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }
    }

    private sealed class RevokeRoleOperation(string subjectId, string resourceId, string roleKey) : IAmbitCatalogOperation
    {
        private DbCommand BuildCommand(DbConnection connection, DbTransaction transaction)
        {
            var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                SELECT ambit.revoke_role(
                    p_subject_id  => @p_subject,
                    p_role_key    => @p_role,
                    p_resource_id => @p_resource)
                """;
            cmd.Parameters.Add(new NpgsqlParameter("p_subject", NpgsqlDbType.Text) { Value = subjectId });
            cmd.Parameters.Add(new NpgsqlParameter("p_role", NpgsqlDbType.Text) { Value = roleKey });
            cmd.Parameters.Add(new NpgsqlParameter("p_resource", NpgsqlDbType.Text) { Value = resourceId });
            return cmd;
        }

        public void Execute(DbConnection connection, DbTransaction transaction)
        {
            using var cmd = BuildCommand(connection, transaction);
            cmd.ExecuteNonQuery();
        }

        public async Task ExecuteAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
        {
            await using var cmd = BuildCommand(connection, transaction);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class RevokeGrantsOperation(string[]? subjectIds, string[]? roleKeys, string[]? resourceIds) : IAmbitCatalogOperation
    {
        private DbCommand BuildCommand(DbConnection connection, DbTransaction transaction)
        {
            var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                SELECT ambit.revoke_grants(
                    p_subject_ids  => @p_subjects,
                    p_role_keys    => @p_roles,
                    p_resource_ids => @p_resources)
                """;
            cmd.Parameters.Add(new NpgsqlParameter("p_subjects", NpgsqlDbType.Array | NpgsqlDbType.Text)
            {
                Value = (object?)subjectIds ?? DBNull.Value
            });
            cmd.Parameters.Add(new NpgsqlParameter("p_roles", NpgsqlDbType.Array | NpgsqlDbType.Text)
            {
                Value = (object?)roleKeys ?? DBNull.Value
            });
            cmd.Parameters.Add(new NpgsqlParameter("p_resources", NpgsqlDbType.Array | NpgsqlDbType.Text)
            {
                Value = (object?)resourceIds ?? DBNull.Value
            });
            return cmd;
        }

        public void Execute(DbConnection connection, DbTransaction transaction)
        {
            using var cmd = BuildCommand(connection, transaction);
            cmd.ExecuteNonQuery();
        }

        public async Task ExecuteAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
        {
            await using var cmd = BuildCommand(connection, transaction);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class UpsertPrincipalOperation(
        string principalId,
        string principalType,
        string displayName,
        bool isActive,
        DateTimeOffset? expiresAt) : IAmbitCatalogOperation
    {
        private DbCommand BuildCommand(DbConnection connection, DbTransaction transaction)
        {
            var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                SELECT ambit.upsert_principal(
                    p_id             => @p_id,
                    p_principal_type => @p_type,
                    p_display_name   => @p_name,
                    p_is_active      => @p_active,
                    p_expires_at     => @p_expires)
                """;
            cmd.Parameters.Add(new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = principalId });
            cmd.Parameters.Add(new NpgsqlParameter("p_type", NpgsqlDbType.Text) { Value = principalType });
            cmd.Parameters.Add(new NpgsqlParameter("p_name", NpgsqlDbType.Text) { Value = displayName });
            cmd.Parameters.Add(new NpgsqlParameter("p_active", NpgsqlDbType.Boolean) { Value = isActive });
            cmd.Parameters.Add(new NpgsqlParameter("p_expires", NpgsqlDbType.TimestampTz)
            {
                Value = (object?)expiresAt ?? DBNull.Value
            });
            return cmd;
        }

        public void Execute(DbConnection connection, DbTransaction transaction)
        {
            using var cmd = BuildCommand(connection, transaction);
            cmd.ExecuteNonQuery();
        }

        public async Task ExecuteAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
        {
            await using var cmd = BuildCommand(connection, transaction);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class AddGroupMemberOperation(string groupId, string memberId) : IAmbitCatalogOperation
    {
        private DbCommand BuildCommand(DbConnection connection, DbTransaction transaction)
        {
            var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT ambit.add_group_member(p_group_id => @p_group, p_member_id => @p_member)";
            cmd.Parameters.Add(new NpgsqlParameter("p_group", NpgsqlDbType.Text) { Value = groupId });
            cmd.Parameters.Add(new NpgsqlParameter("p_member", NpgsqlDbType.Text) { Value = memberId });
            return cmd;
        }

        public void Execute(DbConnection connection, DbTransaction transaction)
        {
            using var cmd = BuildCommand(connection, transaction);
            cmd.ExecuteNonQuery();
        }

        public async Task ExecuteAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
        {
            await using var cmd = BuildCommand(connection, transaction);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class RemoveGroupMemberOperation(string groupId, string memberId) : IAmbitCatalogOperation
    {
        private DbCommand BuildCommand(DbConnection connection, DbTransaction transaction)
        {
            var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT ambit.remove_group_member(p_group_id => @p_group, p_member_id => @p_member)";
            cmd.Parameters.Add(new NpgsqlParameter("p_group", NpgsqlDbType.Text) { Value = groupId });
            cmd.Parameters.Add(new NpgsqlParameter("p_member", NpgsqlDbType.Text) { Value = memberId });
            return cmd;
        }

        public void Execute(DbConnection connection, DbTransaction transaction)
        {
            using var cmd = BuildCommand(connection, transaction);
            cmd.ExecuteNonQuery();
        }

        public async Task ExecuteAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
        {
            await using var cmd = BuildCommand(connection, transaction);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal sealed class EnsureResourceOperation(
        string resourceId,
        string resourceType,
        string? parentId,
        string name,
        bool isActive) : IAmbitCatalogOperation
    {
        public string ResourceId => resourceId;
        public string? ParentId => parentId;

        private DbCommand BuildCommand(DbConnection connection, DbTransaction transaction)
        {
            var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                SELECT ambit.ensure_resource(
                    p_id            => @p_id,
                    p_resource_type => @p_type,
                    p_parent_id     => @p_parent,
                    p_name          => @p_name,
                    p_is_active     => @p_active)
                """;
            cmd.Parameters.Add(new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = resourceId });
            cmd.Parameters.Add(new NpgsqlParameter("p_type", NpgsqlDbType.Text) { Value = resourceType });
            cmd.Parameters.Add(new NpgsqlParameter("p_parent", NpgsqlDbType.Text)
            {
                Value = (object?)parentId ?? DBNull.Value
            });
            cmd.Parameters.Add(new NpgsqlParameter("p_name", NpgsqlDbType.Text) { Value = name });
            cmd.Parameters.Add(new NpgsqlParameter("p_active", NpgsqlDbType.Boolean) { Value = isActive });
            return cmd;
        }

        public void Execute(DbConnection connection, DbTransaction transaction)
        {
            using var cmd = BuildCommand(connection, transaction);
            cmd.ExecuteNonQuery();
        }

        public async Task ExecuteAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
        {
            await using var cmd = BuildCommand(connection, transaction);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class SetResourceActiveOperation(string resourceId, bool isActive) : IAmbitCatalogOperation
    {
        private DbCommand BuildCommand(DbConnection connection, DbTransaction transaction)
        {
            var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT ambit.set_resource_active(p_id => @p_id, p_is_active => @p_active)";
            cmd.Parameters.Add(new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = resourceId });
            cmd.Parameters.Add(new NpgsqlParameter("p_active", NpgsqlDbType.Boolean) { Value = isActive });
            return cmd;
        }

        public void Execute(DbConnection connection, DbTransaction transaction)
        {
            using var cmd = BuildCommand(connection, transaction);
            cmd.ExecuteNonQuery();
        }

        public async Task ExecuteAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
        {
            await using var cmd = BuildCommand(connection, transaction);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class MoveResourceOperation(string resourceId, string? newParentId) : IAmbitCatalogOperation
    {
        private DbCommand BuildCommand(DbConnection connection, DbTransaction transaction)
        {
            var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT ambit.move_resource(p_id => @p_id, p_new_parent_id => @p_parent)";
            cmd.Parameters.Add(new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = resourceId });
            cmd.Parameters.Add(new NpgsqlParameter("p_parent", NpgsqlDbType.Text)
            {
                Value = (object?)newParentId ?? DBNull.Value
            });
            return cmd;
        }

        public void Execute(DbConnection connection, DbTransaction transaction)
        {
            using var cmd = BuildCommand(connection, transaction);
            cmd.ExecuteNonQuery();
        }

        public async Task ExecuteAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
        {
            await using var cmd = BuildCommand(connection, transaction);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal sealed class DeleteResourceOperation(string resourceId, string? parentId = null) : IAmbitCatalogOperation
    {
        public string ResourceId => resourceId;
        public string? ParentId => parentId;

        private DbCommand BuildCommand(DbConnection connection, DbTransaction transaction)
        {
            var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT ambit.delete_resource(p_id => @p_id)";
            cmd.Parameters.Add(new NpgsqlParameter("p_id", NpgsqlDbType.Text) { Value = resourceId });
            return cmd;
        }

        public void Execute(DbConnection connection, DbTransaction transaction)
        {
            using var cmd = BuildCommand(connection, transaction);
            cmd.ExecuteNonQuery();
        }

        public async Task ExecuteAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
        {
            await using var cmd = BuildCommand(connection, transaction);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private enum TopoVisitState
    {
        Unvisited = 0,
        Visiting = 1,
        Visited = 2
    }

    internal static AmbitPendingCatalogChanges? StageTrackedResourceEntities(DbContext dbContext)
    {
        var trackedEntries = dbContext.ChangeTracker.Entries<IAmbitResourceEntity>().ToList();
        var hasPreExistingPending = TryGetPending(dbContext, out var existingPending) && existingPending.HasPending;

        if (trackedEntries.Count == 0 && !hasPreExistingPending)
            return existingPending;

        List<EnsureResourceOperation>? autoEnsures = null;
        List<DeleteResourceOperation>? autoDeletes = null;

        foreach (var entry in trackedEntries)
        {
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                var entity = entry.Entity;
                if (string.IsNullOrWhiteSpace(entity.ResourceId))
                {
                    throw new InvalidOperationException(
                        $"Entity '{entry.Metadata.ClrType.Name}' implements IAmbitResourceEntity with an empty ResourceId.");
                }

                if (string.IsNullOrWhiteSpace(entity.ResourceType))
                {
                    throw new InvalidOperationException(
                        $"Entity '{entry.Metadata.ClrType.Name}' ('{entity.ResourceId}') implements IAmbitResourceEntity with an empty ResourceType.");
                }

                autoEnsures ??= [];
                autoEnsures.Add(new EnsureResourceOperation(
                    entity.ResourceId,
                    entity.ResourceType,
                    string.IsNullOrWhiteSpace(entity.ParentResourceId) ? null : entity.ParentResourceId,
                    entity.ResourceName ?? entity.ResourceId,
                    entity.IsResourceActive));
            }
            else if (entry.State == EntityState.Deleted)
            {
                var ownsAnnotation = entry.Metadata.FindAnnotation(AmbitModelAnnotations.OwnsResource)?.Value;
                if (ownsAnnotation is false)
                    continue;

                var entity = entry.Entity;
                if (string.IsNullOrWhiteSpace(entity.ResourceId))
                    continue;

                autoDeletes ??= [];
                autoDeletes.Add(new DeleteResourceOperation(
                    entity.ResourceId,
                    string.IsNullOrWhiteSpace(entity.ParentResourceId) ? null : entity.ParentResourceId));
            }
        }

        if (autoEnsures is null && autoDeletes is null && !hasPreExistingPending)
            return existingPending;

        var pending = existingPending ?? GetOrCreatePending(dbContext);

        // 1. Merge, deduplicate (explicit EnsureResource wins over auto-staged), and topologically sort PreSave ensures
        //    in parent-before-child order so multi-level entity hierarchies added in one SaveChanges succeed atomically.
        if (autoEnsures is not null || pending.PreSaveOperations.OfType<EnsureResourceOperation>().Skip(1).Any())
        {
            var leadingNonEnsureOps = new List<IAmbitCatalogOperation>();
            var trailingResourceMutators = new List<IAmbitCatalogOperation>();
            var explicitEnsures = new Dictionary<string, EnsureResourceOperation>(StringComparer.Ordinal);
            var insertionOrder = new List<string>();

            foreach (var op in pending.PreSaveOperations)
            {
                if (op is EnsureResourceOperation ensureOp)
                {
                    if (!explicitEnsures.ContainsKey(ensureOp.ResourceId))
                        insertionOrder.Add(ensureOp.ResourceId);
                    explicitEnsures[ensureOp.ResourceId] = ensureOp;
                }
                else if (op is MoveResourceOperation or SetResourceActiveOperation)
                {
                    trailingResourceMutators.Add(op);
                }
                else
                {
                    leadingNonEnsureOps.Add(op);
                }
            }

            var mergedEnsures = new Dictionary<string, EnsureResourceOperation>(explicitEnsures, StringComparer.Ordinal);
            if (autoEnsures is not null)
            {
                foreach (var autoOp in autoEnsures)
                {
                    if (explicitEnsures.ContainsKey(autoOp.ResourceId))
                        continue;

                    if (!mergedEnsures.ContainsKey(autoOp.ResourceId))
                        insertionOrder.Add(autoOp.ResourceId);
                    mergedEnsures[autoOp.ResourceId] = autoOp;
                }
            }

            var sortedEnsures = TopologicalSortParentFirst(
                insertionOrder,
                mergedEnsures,
                static op => op.ParentId);

            pending.PreSaveOperations.Clear();
            pending.PreSaveOperations.AddRange(leadingNonEnsureOps);
            pending.PreSaveOperations.AddRange(sortedEnsures);
            pending.PreSaveOperations.AddRange(trailingResourceMutators);
        }

        // 2. Merge, deduplicate, and topologically sort PostSave DeleteResource operations in child-before-parent order
        //    so children are deleted after domain rows are removed and before parent resources are removed.
        if (autoDeletes is not null)
        {
            var ensuredIds = new HashSet<string>(
                pending.PreSaveOperations.OfType<EnsureResourceOperation>().Select(o => o.ResourceId),
                StringComparer.Ordinal);

            var nonDeletePostOps = new List<IAmbitCatalogOperation>();
            var mergedDeletes = new Dictionary<string, DeleteResourceOperation>(StringComparer.Ordinal);
            var deleteOrder = new List<string>();

            foreach (var op in pending.PostSaveOperations)
            {
                if (op is DeleteResourceOperation delOp)
                {
                    if (!mergedDeletes.ContainsKey(delOp.ResourceId))
                        deleteOrder.Add(delOp.ResourceId);
                    mergedDeletes[delOp.ResourceId] = delOp;
                }
                else
                {
                    nonDeletePostOps.Add(op);
                }
            }

            foreach (var autoDel in autoDeletes)
            {
                if (ensuredIds.Contains(autoDel.ResourceId))
                    continue;

                if (!mergedDeletes.ContainsKey(autoDel.ResourceId))
                {
                    deleteOrder.Add(autoDel.ResourceId);
                    mergedDeletes[autoDel.ResourceId] = autoDel;
                }
                else if (mergedDeletes[autoDel.ResourceId].ParentId is null && autoDel.ParentId is not null)
                {
                    mergedDeletes[autoDel.ResourceId] = autoDel;
                }
            }

            var parentFirstDeletes = TopologicalSortParentFirst(
                deleteOrder,
                mergedDeletes,
                static op => op.ParentId);
            parentFirstDeletes.Reverse();

            pending.PostSaveOperations.Clear();
            pending.PostSaveOperations.AddRange(nonDeletePostOps);
            pending.PostSaveOperations.AddRange(parentFirstDeletes);
        }

        return pending;
    }

    private static List<TOp> TopologicalSortParentFirst<TOp>(
        IReadOnlyList<string> idsInOrder,
        IReadOnlyDictionary<string, TOp> opsById,
        Func<TOp, string?> getParentId)
    {
        var result = new List<TOp>(opsById.Count);
        var state = new Dictionary<string, TopoVisitState>(opsById.Count, StringComparer.Ordinal);

        void Visit(string id)
        {
            if (state.TryGetValue(id, out var s))
            {
                if (s is TopoVisitState.Visited or TopoVisitState.Visiting)
                    return;
            }

            if (!opsById.TryGetValue(id, out var op))
                return;

            state[id] = TopoVisitState.Visiting;
            var parentId = getParentId(op);
            if (!string.IsNullOrWhiteSpace(parentId)
                && !string.Equals(parentId, id, StringComparison.Ordinal)
                && opsById.ContainsKey(parentId))
            {
                Visit(parentId);
            }

            state[id] = TopoVisitState.Visited;
            result.Add(op);
        }

        foreach (var id in idsInOrder)
            Visit(id);

        return result;
    }
}

/// <summary>
/// EF Core <see cref="SaveChangesInterceptor"/> that atomically flushes staged AmbitDB catalog operations
/// (<c>EnsureResource</c>, <c>UpsertPrincipal</c>, <c>AddGroupMember</c>, <c>GrantRole</c>, <c>RevokeRole</c>, etc.)
/// inside the exact same database transaction as <see cref="DbContext.SaveChanges()"/> and
/// <see cref="DbContext.SaveChangesAsync(CancellationToken)"/>.
/// </summary>
public sealed class AmbitSaveChangesInterceptor : SaveChangesInterceptor
{
    internal static readonly AmbitSaveChangesInterceptor Instance = new();

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        var db = eventData.Context;
        if (db is null)
            return base.SavingChanges(eventData, result);

        AmbitCatalogUnitOfWorkExtensions.TryGetPending(db, out var pending);
        if (pending is null || !pending.InRetryWrapper)
            pending = AmbitCatalogUnitOfWorkExtensions.StageTrackedResourceEntities(db);

        if (pending is null || !pending.HasPending)
            return base.SavingChanges(eventData, result);

        if (!pending.InRetryWrapper && db.Database.CurrentTransaction is null)
        {
            var strategy = db.Database.CreateExecutionStrategy();
            if (strategy.RetriesOnFailure)
            {
                pending.InRetryWrapper = true;
                try
                {
                    var saved = strategy.Execute(() =>
                    {
                        using var tx = db.Database.BeginTransaction();
                        var count = db.SaveChanges(acceptAllChangesOnSuccess: false);
                        tx.Commit();
                        return count;
                    });
                    pending.Clear();
                    return InterceptionResult<int>.SuppressWithResult(saved);
                }
                catch
                {
                    pending.Clear();
                    throw;
                }
                finally
                {
                    pending.InRetryWrapper = false;
                }
            }

            pending.OwnedTransaction = db.Database.BeginTransaction();
        }

        try
        {
            if (pending.PreSaveOperations.Count > 0)
            {
                var conn = db.Database.GetDbConnection();
                var tx = db.Database.CurrentTransaction!.GetDbTransaction();
                foreach (var op in pending.PreSaveOperations)
                    op.Execute(conn, tx);

                if (!pending.InRetryWrapper)
                    pending.PreSaveOperations.Clear();
            }
        }
        catch
        {
            RollbackAndDisposeOwned(pending);
            if (!pending.InRetryWrapper)
                pending.Clear();
            throw;
        }

        return base.SavingChanges(eventData, result);
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        var db = eventData.Context;
        if (db is null)
            return await base.SavingChangesAsync(eventData, result, cancellationToken).ConfigureAwait(false);

        AmbitCatalogUnitOfWorkExtensions.TryGetPending(db, out var pending);
        if (pending is null || !pending.InRetryWrapper)
            pending = AmbitCatalogUnitOfWorkExtensions.StageTrackedResourceEntities(db);

        if (pending is null || !pending.HasPending)
            return await base.SavingChangesAsync(eventData, result, cancellationToken).ConfigureAwait(false);

        if (!pending.InRetryWrapper && db.Database.CurrentTransaction is null)
        {
            var strategy = db.Database.CreateExecutionStrategy();
            if (strategy.RetriesOnFailure)
            {
                pending.InRetryWrapper = true;
                try
                {
                    var saved = await strategy.ExecuteAsync(async ct =>
                    {
                        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                        var count = await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct).ConfigureAwait(false);
                        await tx.CommitAsync(ct).ConfigureAwait(false);
                        return count;
                    }, cancellationToken).ConfigureAwait(false);
                    pending.Clear();
                    return InterceptionResult<int>.SuppressWithResult(saved);
                }
                catch
                {
                    pending.Clear();
                    throw;
                }
                finally
                {
                    pending.InRetryWrapper = false;
                }
            }

            pending.OwnedTransaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            if (pending.PreSaveOperations.Count > 0)
            {
                var conn = db.Database.GetDbConnection();
                var tx = db.Database.CurrentTransaction!.GetDbTransaction();
                foreach (var op in pending.PreSaveOperations)
                    await op.ExecuteAsync(conn, tx, cancellationToken).ConfigureAwait(false);

                if (!pending.InRetryWrapper)
                    pending.PreSaveOperations.Clear();
            }
        }
        catch
        {
            await RollbackAndDisposeOwnedAsync(pending).ConfigureAwait(false);
            if (!pending.InRetryWrapper)
                pending.Clear();
            throw;
        }

        return await base.SavingChangesAsync(eventData, result, cancellationToken).ConfigureAwait(false);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        var db = eventData.Context;
        if (db is null || !AmbitCatalogUnitOfWorkExtensions.TryGetPending(db, out var pending))
            return base.SavedChanges(eventData, result);

        if (!pending.HasPending && pending.OwnedTransaction is null)
            return base.SavedChanges(eventData, result);

        try
        {
            if (pending.PostSaveOperations.Count > 0)
            {
                var conn = db.Database.GetDbConnection();
                var tx = db.Database.CurrentTransaction!.GetDbTransaction();
                foreach (var op in pending.PostSaveOperations)
                    op.Execute(conn, tx);

                if (!pending.InRetryWrapper)
                    pending.PostSaveOperations.Clear();
            }

            if (pending.OwnedTransaction is { } owned)
            {
                pending.OwnedTransaction = null;
                try
                {
                    owned.Commit();
                }
                finally
                {
                    owned.Dispose();
                }
            }

            if (!pending.InRetryWrapper)
                pending.Clear();
        }
        catch
        {
            RollbackAndDisposeOwned(pending);
            if (!pending.InRetryWrapper)
                pending.Clear();
            throw;
        }

        return base.SavedChanges(eventData, result);
    }

    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        var db = eventData.Context;
        if (db is null || !AmbitCatalogUnitOfWorkExtensions.TryGetPending(db, out var pending))
            return await base.SavedChangesAsync(eventData, result, cancellationToken).ConfigureAwait(false);

        if (!pending.HasPending && pending.OwnedTransaction is null)
            return await base.SavedChangesAsync(eventData, result, cancellationToken).ConfigureAwait(false);

        try
        {
            if (pending.PostSaveOperations.Count > 0)
            {
                var conn = db.Database.GetDbConnection();
                var tx = db.Database.CurrentTransaction!.GetDbTransaction();
                foreach (var op in pending.PostSaveOperations)
                    await op.ExecuteAsync(conn, tx, cancellationToken).ConfigureAwait(false);

                if (!pending.InRetryWrapper)
                    pending.PostSaveOperations.Clear();
            }

            if (pending.OwnedTransaction is { } owned)
            {
                pending.OwnedTransaction = null;
                try
                {
                    await owned.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    await owned.DisposeAsync().ConfigureAwait(false);
                }
            }

            if (!pending.InRetryWrapper)
                pending.Clear();
        }
        catch
        {
            await RollbackAndDisposeOwnedAsync(pending).ConfigureAwait(false);
            if (!pending.InRetryWrapper)
                pending.Clear();
            throw;
        }

        return await base.SavedChangesAsync(eventData, result, cancellationToken).ConfigureAwait(false);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        var db = eventData.Context;
        if (db is not null && AmbitCatalogUnitOfWorkExtensions.TryGetPending(db, out var pending))
        {
            RollbackAndDisposeOwned(pending);
            if (!pending.InRetryWrapper)
                pending.Clear();
        }

        base.SaveChangesFailed(eventData);
    }

    public override async Task SaveChangesFailedAsync(
        DbContextErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        var db = eventData.Context;
        if (db is not null && AmbitCatalogUnitOfWorkExtensions.TryGetPending(db, out var pending))
        {
            await RollbackAndDisposeOwnedAsync(pending).ConfigureAwait(false);
            if (!pending.InRetryWrapper)
                pending.Clear();
        }

        await base.SaveChangesFailedAsync(eventData, cancellationToken).ConfigureAwait(false);
    }

    private static void RollbackAndDisposeOwned(AmbitCatalogUnitOfWorkExtensions.AmbitPendingCatalogChanges pending)
    {
        if (pending.OwnedTransaction is not { } owned)
            return;

        pending.OwnedTransaction = null;
        try
        {
            owned.Rollback();
        }
        catch
        {
            // Ignore rollback errors if PostgreSQL already aborted the transaction.
        }
        finally
        {
            owned.Dispose();
        }
    }

    private static async ValueTask RollbackAndDisposeOwnedAsync(
        AmbitCatalogUnitOfWorkExtensions.AmbitPendingCatalogChanges pending)
    {
        if (pending.OwnedTransaction is not { } owned)
            return;

        pending.OwnedTransaction = null;
        try
        {
            await owned.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Ignore rollback errors if PostgreSQL already aborted the transaction.
        }
        finally
        {
            await owned.DisposeAsync().ConfigureAwait(false);
        }
    }
}
