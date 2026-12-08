using Microsoft.EntityFrameworkCore;

namespace AmbitDb.EntityFrameworkCore;

/// <summary>
/// EF Core database function mappings for <c>pg_ambit</c> SQL functions.
/// Call <see cref="AmbitDbModelBuilderExtensions.UseAmbitDbFunctions"/> from <c>OnModelCreating</c>.
/// </summary>
public static class AmbitDbFunctions
{
    /// <summary>
    /// Translates to <c>ambit.accessible(resource_id, permission_id)</c> in PostgreSQL SQL.
    /// Evaluates whether the active transaction principal holds <paramref name="permissionId"/>
    /// on <paramref name="resourceId"/> (or any active ancestor).
    /// </summary>
    public static bool Accessible(string resourceId, string permissionId)
        => throw new NotSupportedException("AmbitDbFunctions.Accessible is only supported inside EF Core LINQ queries translated to PostgreSQL.");

    /// <summary>
    /// Translates to <c>ambit.can(permission_key, resource_id)</c> in PostgreSQL SQL.
    /// </summary>
    public static bool Can(string permissionKey, string resourceId)
        => throw new NotSupportedException("AmbitDbFunctions.Can is only supported inside EF Core LINQ queries translated to PostgreSQL.");
}

public static class AmbitDbModelBuilderExtensions
{
    /// <summary>
    /// Registers <see cref="AmbitDbFunctions"/> (<c>ambit.accessible</c> and <c>ambit.can</c>) on
    /// <paramref name="modelBuilder"/> so EF Core LINQ queries can invoke them directly in SQL.
    /// </summary>
    public static ModelBuilder UseAmbitDbFunctions(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.HasDbFunction(typeof(AmbitDbFunctions).GetMethod(nameof(AmbitDbFunctions.Accessible))!)
            .HasSchema("ambit")
            .HasName("accessible");

        modelBuilder.HasDbFunction(typeof(AmbitDbFunctions).GetMethod(nameof(AmbitDbFunctions.Can))!)
            .HasSchema("ambit")
            .HasName("can");

        return modelBuilder;
    }
}
