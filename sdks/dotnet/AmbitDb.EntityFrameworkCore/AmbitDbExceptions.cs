using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Npgsql;

namespace AmbitDb.EntityFrameworkCore;

public static partial class AmbitDbExceptionExtensions
{
    [GeneratedRegex(
        @"(?:lacks(?:\s+default\s+update)?\s+permission|for\s+required\s+permission)\s+""([^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeniedPermissionMessageRegex();

    [GeneratedRegex(
        @"permission\s*=\s*""?([a-zA-Z0-9_.:-]+)""?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeniedPermissionDetailRegex();

    /// <summary>
    /// Walks <see cref="Exception.InnerException"/> (and <see cref="AggregateException.InnerExceptions"/>)
    /// to locate an underlying <see cref="PostgresException"/>.
    /// </summary>
    public static PostgresException? FindPostgresException(this Exception? exception)
    {
        if (exception is null)
            return null;

        if (exception is PostgresException direct)
            return direct;

        if (exception is AggregateException agg)
        {
            foreach (var inner in agg.InnerExceptions)
            {
                var found = inner.FindPostgresException();
                if (found is not null)
                    return found;
            }
        }

        return exception.InnerException.FindPostgresException();
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="exception"/> (or an inner exception, such as wrapped in
    /// <c>DbUpdateException</c>) represents a PostgreSQL / AmbitDB <c>42501</c> (<c>insufficient_privilege</c>) error.
    /// </summary>
    public static bool IsAmbitAccessDenied(this Exception? exception)
        => exception.FindPostgresException() is { SqlState: PostgresErrorCodes.InsufficientPrivilege };

    /// <summary>
    /// Attempts to extract the denied AmbitDB permission key (e.g. <c>products.update_details</c>) from a
    /// PostgreSQL <c>42501</c> exception without requiring callers to hand-roll message parsing.
    /// </summary>
    public static bool TryGetDeniedPermission(
        this Exception? exception,
        [NotNullWhen(true)] out string? permissionKey)
    {
        permissionKey = null;

        var pgEx = exception.FindPostgresException();
        if (pgEx is null || !string.Equals(pgEx.SqlState, PostgresErrorCodes.InsufficientPrivilege, StringComparison.Ordinal))
            return false;

        if (!string.IsNullOrWhiteSpace(pgEx.Detail))
        {
            var detailMatch = DeniedPermissionDetailRegex().Match(pgEx.Detail);
            if (detailMatch.Success && !string.IsNullOrWhiteSpace(detailMatch.Groups[1].Value))
            {
                permissionKey = detailMatch.Groups[1].Value;
                return true;
            }

            var detailMsgMatch = DeniedPermissionMessageRegex().Match(pgEx.Detail);
            if (detailMsgMatch.Success && !string.IsNullOrWhiteSpace(detailMsgMatch.Groups[1].Value))
            {
                permissionKey = detailMsgMatch.Groups[1].Value;
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(pgEx.MessageText))
        {
            var msgMatch = DeniedPermissionMessageRegex().Match(pgEx.MessageText);
            if (msgMatch.Success && !string.IsNullOrWhiteSpace(msgMatch.Groups[1].Value))
            {
                permissionKey = msgMatch.Groups[1].Value;
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Safe ASP.NET Core HTTP 403 helpers for AmbitDB access-denied errors. Never exposes raw PostgreSQL
/// <see cref="PostgresException.MessageText"/>, table/column names, or internal identifiers to clients.
/// </summary>
public static class AmbitHttpResults
{
    public const string DefaultForbiddenMessage = "Access denied.";

    /// <summary>
    /// Creates a safe HTTP 403 JSON <see cref="IResult"/> without leaking raw PostgreSQL error text.
    /// </summary>
    public static IResult Forbidden(string? message = null)
    {
        return Results.Json(
            new
            {
                error = "permission_denied",
                sqlstate = PostgresErrorCodes.InsufficientPrivilege,
                message = string.IsNullOrWhiteSpace(message) ? DefaultForbiddenMessage : message
            },
            statusCode: StatusCodes.Status403Forbidden);
    }

    /// <summary>
    /// Writes a safe HTTP 403 JSON response to <paramref name="context"/> without leaking raw PostgreSQL error text.
    /// </summary>
    public static async Task WriteForbiddenAsync(
        HttpContext context,
        string? message = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(
            new
            {
                error = "permission_denied",
                sqlstate = PostgresErrorCodes.InsufficientPrivilege,
                message = string.IsNullOrWhiteSpace(message) ? DefaultForbiddenMessage : message
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Middleware that translates any AmbitDB <c>42501</c> (<c>insufficient_privilege</c>) exception to a safe
    /// HTTP 403 JSON response without leaking raw PostgreSQL error details.
    /// </summary>
    public static IApplicationBuilder UseAmbitExceptionHandling(
        this IApplicationBuilder app,
        bool mapForeignKeyViolationToNotFound = false)
    {
        ArgumentNullException.ThrowIfNull(app);

        return app.Use(async (ctx, next) =>
        {
            try
            {
                await next().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex.IsAmbitAccessDenied())
            {
                if (!ctx.Response.HasStarted)
                    await WriteForbiddenAsync(ctx, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception ex) when (mapForeignKeyViolationToNotFound &&
                                       ex.FindPostgresException() is { SqlState: PostgresErrorCodes.ForeignKeyViolation })
            {
                if (!ctx.Response.HasStarted)
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    await ctx.Response.WriteAsJsonAsync(new { error = "not_found" }, ctx.RequestAborted)
                        .ConfigureAwait(false);
                }
            }
        });
    }
}
