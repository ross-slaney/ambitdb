using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Migrations.Operations.Builders;

namespace AmbitDb.EntityFrameworkCore;

/// <summary>
/// EF Core <see cref="MigrationBuilder"/> extensions for declaring AmbitDB (<c>pg_ambit</c>) table protection,
/// column policies, sort indexes, actions, delegate privileges, and catalog metadata inside migrations.
/// </summary>
public static partial class AmbitMigrationBuilderExtensions
{
    [GeneratedRegex("^[a-zA-Z_][a-zA-Z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeIdentifierRegex();

    private static void ValidateIdentifier(string identifier, string paramName)
    {
        if (string.IsNullOrWhiteSpace(identifier) || !SafeIdentifierRegex().IsMatch(identifier))
            throw new ArgumentException($"Invalid PostgreSQL identifier '{identifier}'.", paramName);
    }
    public static OperationBuilder<SqlOperation> AmbitEnsureExtension(
        this MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        return migrationBuilder.Sql("CREATE EXTENSION IF NOT EXISTS pg_ambit;");
    }

    /// <summary>
    /// Registers <paramref name="tableName"/> as a Track 1 AmbitDB resource table via <c>ambit.index_table</c>
    /// (auto-mirroring normal B-tree sort indexes into Subtree-Aware Sort+Bloom indexes without enabling RLS).
    /// </summary>
    public static OperationBuilder<SqlOperation> AmbitIndexTable(
        this MigrationBuilder migrationBuilder,
        string tableName,
        string resourceColumn = "resource_id",
        string? resourceType = null,
        bool ownsResource = false,
        string? parentColumn = null,
        string? parentTable = null,
        string? creatorRoleKey = null)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceColumn);

        var sql = $"""
            SELECT ambit.index_table(
                p_table           => {QuoteLiteral(tableName)}::regclass,
                p_resource_column => {QuoteLiteral(resourceColumn)},
                p_resource_type   => {QuoteNullableLiteral(resourceType)},
                p_owns_resource   => {(ownsResource ? "true" : "false")},
                p_parent_column   => {QuoteNullableLiteral(parentColumn)},
                p_parent_table    => {(parentTable is null ? "NULL" : $"{QuoteLiteral(parentTable)}::regclass")},
                p_creator_role    => {QuoteNullableLiteral(creatorRoleKey)}
            );
            """;

        return migrationBuilder.Sql(sql);
    }

    public static OperationBuilder<SqlOperation> AmbitProtectTable(
        this MigrationBuilder migrationBuilder,
        string tableName,
        string resourceType,
        string selectPermission,
        string? insertPermission = null,
        string? deletePermission = null,
        string? updateDefaultPermission = null,
        string resourceColumn = "resource_id",
        bool ownsResource = true,
        string? parentColumn = null,
        string? parentTable = null,
        string? creatorRoleKey = null,
        string? columnPoliciesJson = null,
        string? ownerColumn = null,
        string? createdByColumn = null,
        bool grantDelegates = true)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceType);
        if (string.IsNullOrWhiteSpace(ownerColumn))
            ArgumentException.ThrowIfNullOrWhiteSpace(selectPermission);

        var sql = $"""
            SELECT ambit.protect_table(
                p_table                     => {QuoteLiteral(tableName)}::regclass,
                p_resource_type             => {QuoteLiteral(resourceType)},
                p_select_permission         => {QuoteLiteral(selectPermission ?? string.Empty)},
                p_insert_permission         => {QuoteNullableLiteral(insertPermission)},
                p_delete_permission         => {QuoteNullableLiteral(deletePermission)},
                p_update_default_permission => {QuoteNullableLiteral(updateDefaultPermission)},
                p_resource_column           => {QuoteLiteral(resourceColumn)},
                p_owns_resource             => {(ownsResource ? "true" : "false")},
                p_parent_column             => {QuoteNullableLiteral(parentColumn)},
                p_parent_table              => {(parentTable is null ? "NULL" : $"{QuoteLiteral(parentTable)}::regclass")},
                p_column_policies           => {(string.IsNullOrWhiteSpace(columnPoliciesJson) ? "NULL" : $"{QuoteLiteral(columnPoliciesJson)}::jsonb")},
                p_creator_role              => {QuoteNullableLiteral(creatorRoleKey)},
                p_owner_column              => {QuoteNullableLiteral(ownerColumn)},
                p_created_by_column         => {QuoteNullableLiteral(createdByColumn)},
                p_grant_delegates           => {(grantDelegates ? "true" : "false")}
            );
            """;

        return migrationBuilder.Sql(sql);
    }

    public static OperationBuilder<SqlOperation> AmbitSetColumnPolicy(
        this MigrationBuilder migrationBuilder,
        string tableName,
        string columnName,
        string mode = "permission",
        string? updatePermission = null,
        string? actionKey = null,
        IReadOnlyList<string>? actionKeys = null)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        if (mode is not ("permission" or "immutable" or "action_only"))
            throw new ArgumentException("mode must be 'permission', 'immutable', or 'action_only'.", nameof(mode));

        var sql = $"""
            SELECT ambit.set_column_policy(
                p_table             => {QuoteLiteral(tableName)}::regclass,
                p_column_name       => {QuoteLiteral(columnName)},
                p_mode              => {QuoteLiteral(mode)},
                p_update_permission => {QuoteNullableLiteral(updatePermission)},
                p_action_key        => {QuoteNullableLiteral(actionKey)},
                p_action_keys       => {QuoteNullableTextArray(actionKeys)}
            );
            """;

        return migrationBuilder.Sql(sql);
    }

    public static OperationBuilder<SqlOperation> AmbitSetImmutableColumns(
        this MigrationBuilder migrationBuilder,
        string tableName,
        IReadOnlyList<string> columns)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(columns);

        var filtered = columns.Where(c => !string.IsNullOrWhiteSpace(c)).ToArray();
        var sql = $"SELECT ambit.set_immutable_columns({QuoteLiteral(tableName)}::regclass, {QuoteNullableTextArray(filtered)});";
        return migrationBuilder.Sql(sql);
    }

    public static OperationBuilder<SqlOperation> AmbitSetImmutableColumns(
        this MigrationBuilder migrationBuilder,
        string tableName,
        params string[] columns)
        => migrationBuilder.AmbitSetImmutableColumns(tableName, (IReadOnlyList<string>)columns);

    public static OperationBuilder<SqlOperation> AmbitSetActionOnlyColumns(
        this MigrationBuilder migrationBuilder,
        string tableName,
        IReadOnlyList<string> columns,
        IReadOnlyList<string> actionKeys,
        string? updatePermission = null)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(actionKeys);

        var filteredCols = columns.Where(c => !string.IsNullOrWhiteSpace(c)).ToArray();
        var filteredActions = actionKeys.Where(a => !string.IsNullOrWhiteSpace(a)).ToArray();
        var sql = $"""
            SELECT ambit.set_action_only_columns(
                p_table             => {QuoteLiteral(tableName)}::regclass,
                p_columns           => {QuoteNullableTextArray(filteredCols)},
                p_action_keys       => {QuoteNullableTextArray(filteredActions)},
                p_update_permission => {QuoteNullableLiteral(updatePermission)}
            );
            """;
        return migrationBuilder.Sql(sql);
    }

    public static OperationBuilder<SqlOperation> AmbitEnablePostgRest(
        this MigrationBuilder migrationBuilder,
        string schema = "public")
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        ValidateIdentifier(schema, nameof(schema));
        if (string.Equals(schema, "ambit", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(schema, "ambit_sys", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(schema, "pg_catalog", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(schema, "information_schema", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Cannot enable PostgREST wrappers in internal schema '{schema}'.", nameof(schema));
        }

        return migrationBuilder.Sql($"SELECT ambit.enable_postgrest({QuoteLiteral(schema)}::name);");
    }

    public static OperationBuilder<SqlOperation> AmbitDefineResourceType(
        this MigrationBuilder migrationBuilder,
        string typeKey,
        IReadOnlyList<string>? allowedParents = null)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(typeKey);

        var parentsSql = allowedParents is null || allowedParents.Count == 0
            ? "'{}'::text[]"
            : $"ARRAY[{string.Join(", ", allowedParents.Select(QuoteLiteral))}]::text[]";

        return migrationBuilder.Sql($"SELECT ambit.define_resource_type({QuoteLiteral(typeKey)}, {parentsSql});");
    }

    public static OperationBuilder<SqlOperation> AmbitDefineRole(
        this MigrationBuilder migrationBuilder,
        string roleKey,
        IReadOnlyList<string> permissionKeys,
        string? displayName = null)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleKey);
        ArgumentNullException.ThrowIfNull(permissionKeys);

        var perms = permissionKeys.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal).ToArray();
        var sql = $"SELECT ambit.define_role({QuoteLiteral(roleKey)}, {QuoteNullableTextArray(perms)}, {QuoteNullableLiteral(displayName)});";
        return migrationBuilder.Sql(sql);
    }

    public static OperationBuilder<SqlOperation> AmbitCreateSortIndex(
        this MigrationBuilder migrationBuilder,
        string tableName,
        string indexName,
        string sortExpression,
        string tieExpression = "id")
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sortExpression);
        ArgumentException.ThrowIfNullOrWhiteSpace(tieExpression);

        var sql = $"""
            SELECT ambit.create_sort_index(
                p_table      => {QuoteLiteral(tableName)}::regclass,
                p_index_name => {QuoteLiteral(indexName)},
                p_sort_expr  => {QuoteLiteral(sortExpression)},
                p_tie_col    => {QuoteLiteral(tieExpression)}
            );
            """;

        return migrationBuilder.Sql(sql);
    }

    public static OperationBuilder<SqlOperation> AmbitRegisterAction(
        this MigrationBuilder migrationBuilder,
        string actionKey,
        string requiredPermission,
        string handlerSql,
        IReadOnlyList<string>? allowedGrantRoles = null,
        bool allowCatalogOps = false)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(handlerSql);

        var sql = $"""
            SELECT ambit.register_action(
                p_action_key          => {QuoteLiteral(actionKey)},
                p_required_permission => {QuoteLiteral(requiredPermission ?? string.Empty)},
                p_handler_sql         => {QuoteLiteral(handlerSql)},
                p_allowed_grant_roles => {QuoteNullableTextArray(allowedGrantRoles)},
                p_allow_catalog_ops   => {(allowCatalogOps ? "true" : "false")}
            );
            """;

        return migrationBuilder.Sql(sql);
    }

    /// <summary>
    /// Grants least-privilege DML (<c>USAGE</c>, <c>SELECT</c>, <c>INSERT</c>, <c>UPDATE</c>, <c>DELETE</c> on tables,
    /// <c>USAGE</c>/<c>SELECT</c> on sequences, plus matching <c>ALTER DEFAULT PRIVILEGES</c>) on one or more
    /// application schemas to a non-superuser delegate role. Rejects internal <c>ambit</c> / <c>ambit_sys</c> schemas.
    /// </summary>
    public static OperationBuilder<SqlOperation> AmbitGrantDelegatePrivileges(
        this MigrationBuilder migrationBuilder,
        string roleName,
        IReadOnlyList<string> schemas)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        ValidateIdentifier(roleName, nameof(roleName));
        ArgumentNullException.ThrowIfNull(schemas);

        var uniqueSchemas = schemas.Distinct(StringComparer.Ordinal).ToArray();
        if (uniqueSchemas.Length == 0)
            throw new ArgumentException("At least one schema must be specified.", nameof(schemas));

        var sb = new StringBuilder();
        foreach (var schema in uniqueSchemas)
        {
            ValidateIdentifier(schema, nameof(schemas));
            if (string.Equals(schema, "ambit", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(schema, "ambit_sys", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"Delegate role must not be granted DML on internal schema '{schema}'.", nameof(schemas));
            }

            sb.AppendLine($"""
                GRANT USAGE ON SCHEMA "{schema}" TO "{roleName}";
                GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA "{schema}" TO "{roleName}";
                GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA "{schema}" TO "{roleName}";
                ALTER DEFAULT PRIVILEGES IN SCHEMA "{schema}" GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO "{roleName}";
                ALTER DEFAULT PRIVILEGES IN SCHEMA "{schema}" GRANT USAGE, SELECT ON SEQUENCES TO "{roleName}";
                """);
        }

        return migrationBuilder.Sql(sb.ToString());
    }

    public static OperationBuilder<SqlOperation> AmbitGrantDelegatePrivileges(
        this MigrationBuilder migrationBuilder,
        string roleName,
        params string[] schemas)
        => migrationBuilder.AmbitGrantDelegatePrivileges(roleName, (IReadOnlyList<string>)schemas);

    public static OperationBuilder<SqlOperation> AmbitRegisterDbRole(
        this MigrationBuilder migrationBuilder,
        string roleName,
        string mode,
        string? principalId = null,
        string? scopeResourceId = null)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleName);
        if (mode is not ("admin" or "direct" or "delegate"))
            throw new ArgumentException("mode must be 'admin', 'direct', or 'delegate'.", nameof(mode));

        var sql = $"""
            SELECT ambit.register_db_role(
                p_pg_role                   => {QuoteLiteral(roleName)}::name,
                p_mode                      => {QuoteLiteral(mode)},
                p_principal_id              => {QuoteNullableLiteral(principalId)},
                p_allowed_scope_resource_id => {QuoteNullableLiteral(scopeResourceId)}
            );
            """;

        return migrationBuilder.Sql(sql);
    }

    public static OperationBuilder<SqlOperation> AmbitUpsertResourceType(
        this MigrationBuilder migrationBuilder,
        string typeKey,
        IReadOnlyList<string>? allowedParents = null)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(typeKey);

        var parentsSql = allowedParents is null || allowedParents.Count == 0
            ? "'{}'::text[]"
            : $"ARRAY[{string.Join(", ", allowedParents.Select(QuoteLiteral))}]::text[]";

        var sql = $"""
            INSERT INTO ambit.resource_types (id, allowed_parents)
            VALUES ({QuoteLiteral(typeKey)}, {parentsSql})
            ON CONFLICT (id) DO UPDATE
            SET allowed_parents = EXCLUDED.allowed_parents;
            """;

        return migrationBuilder.Sql(sql);
    }

    public static OperationBuilder<SqlOperation> AmbitUpsertPermission(
        this MigrationBuilder migrationBuilder,
        string permissionKey,
        string? resourceType = null)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(permissionKey);

        var sql = $"""
            INSERT INTO ambit.permissions (id, resource_type)
            VALUES ({QuoteLiteral(permissionKey)}, {QuoteNullableLiteral(resourceType)})
            ON CONFLICT (id) DO UPDATE
            SET resource_type = EXCLUDED.resource_type;
            """;

        return migrationBuilder.Sql(sql);
    }

    private static string QuoteLiteral(string value)
        => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";

    private static string QuoteNullableLiteral(string? value)
        => value is null ? "NULL" : QuoteLiteral(value);

    private static string QuoteNullableTextArray(IReadOnlyList<string>? values)
    {
        if (values is null)
            return "NULL";
        if (values.Count == 0)
            return "'{}'::text[]";
        return $"ARRAY[{string.Join(", ", values.Select(QuoteLiteral))}]::text[]";
    }
}
