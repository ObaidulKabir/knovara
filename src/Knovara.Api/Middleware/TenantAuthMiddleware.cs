using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;

namespace Knovara.Api.Middleware;

/// <summary>
/// Resolves the caller's tenant for <see cref="TenantHeader"/> and enforces role boundaries.
///
/// When authentication is enabled:
/// - Client callers (desktops, CLI, MCP) get their tenant exclusively from the verified token claim,
///   overwriting any <c>X-Tenant-Id</c> header, and cannot invoke worker-only ingestion callbacks.
/// - Document-processing workers (<see cref="TenantAuthOptions.WorkerRole"/>) may only access the
///   ingestion worker routes (<c>version</c>, <c>nodes</c>, <c>failure</c>, <c>content</c>), using the
///   job's <c>X-Tenant-Id</c> header.
/// When authentication is disabled the header is passed through untouched (local-development path).
/// </summary>
public sealed class TenantAuthMiddleware(RequestDelegate next, TenantAuthOptions options)
{
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!options.Enabled)
        {
            await next(context);
            return;
        }

        if (context.User.Identity?.IsAuthenticated != true)
        {
            await WriteProblemAsync(context, StatusCodes.Status401Unauthorized, "Authentication required.",
                "Send a bearer token. See README.md \"Authentication\".");
            return;
        }

        var isWorker = HasRole(context.User, options.RoleClaim, options.WorkerRole);
        var routeKind = ClassifyWorkerRoute(context.Request);

        if (isWorker)
        {
            if (routeKind == WorkerRouteKind.None)
            {
                await WriteProblemAsync(context, StatusCodes.Status403Forbidden, "Worker scope restricted.",
                    "Worker credentials may only access ingestion worker endpoints.");
                return;
            }

            if (string.IsNullOrWhiteSpace(context.Request.Headers[TenantHeader.Name].ToString()))
            {
                await WriteProblemAsync(context, StatusCodes.Status400BadRequest, "Tenant header required.",
                    $"Worker requests must send '{TenantHeader.Name}'.");
                return;
            }

            await next(context);
            return;
        }

        if (routeKind == WorkerRouteKind.Callback)
        {
            await WriteProblemAsync(context, StatusCodes.Status403Forbidden, "Worker credential required.",
                "Ingestion callback endpoints require a worker credential.");
            return;
        }

        var tenantId = context.User.FindFirst(options.TenantClaim)?.Value;
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            await WriteProblemAsync(context, StatusCodes.Status403Forbidden, "No tenant in token.",
                $"The token carries no '{options.TenantClaim}' claim, so no tenant can be derived from it.");
            return;
        }

        context.Request.Headers[TenantHeader.Name] = tenantId;
        await next(context);
    }

    private enum WorkerRouteKind { None, Callback, Content }

    private static WorkerRouteKind ClassifyWorkerRoute(HttpRequest request)
    {
        var path = request.Path.Value;
        if (string.IsNullOrEmpty(path)) return WorkerRouteKind.None;

        var segments = path.Trim('/').Split('/');
        if (segments.Length != 4
            || !segments[0].Equals("api", StringComparison.OrdinalIgnoreCase)
            || !segments[1].Equals("resources", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(segments[2]))
        {
            return WorkerRouteKind.None;
        }

        if (HttpMethods.IsPost(request.Method)
            && (segments[3].Equals("version", StringComparison.OrdinalIgnoreCase)
                || segments[3].Equals("nodes", StringComparison.OrdinalIgnoreCase)
                || segments[3].Equals("failure", StringComparison.OrdinalIgnoreCase)))
        {
            return WorkerRouteKind.Callback;
        }

        if (HttpMethods.IsGet(request.Method) && segments[3].Equals("content", StringComparison.OrdinalIgnoreCase))
        {
            return WorkerRouteKind.Content;
        }

        return WorkerRouteKind.None;
    }

    private static bool HasRole(ClaimsPrincipal user, string roleClaim, string expectedRole)
    {
        foreach (var claim in user.FindAll(roleClaim))
        {
            if (string.Equals(claim.Value, expectedRole, StringComparison.Ordinal)) return true;
            if (claim.Value.Contains(' ') && claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(expectedRole, StringComparer.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static Task WriteProblemAsync(HttpContext context, int statusCode, string title, string detail)
    {
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsJsonAsync(new ProblemDetails { Status = statusCode, Title = title, Detail = detail });
    }
}
