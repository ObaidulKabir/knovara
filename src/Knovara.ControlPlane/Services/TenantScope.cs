using System.Security.Claims;
using System.Text.RegularExpressions;
using Knovara.ControlPlane.Data;

namespace Knovara.ControlPlane.Services;

/// <summary>The signed-in dashboard user, read from the auth cookie.</summary>
public sealed record Principal(string AccountId, string Email, string Role, string? TenantId)
{
    public const string AccountClaim = "account";
    public const string TenantClaim = "tenant";

    public bool IsPlatform => Role == Roles.Platform;
    public bool IsOperator => IsPlatform;

    public static Principal? From(ClaimsPrincipal user)
    {
        var account = user.FindFirstValue(AccountClaim);
        var role = user.FindFirstValue(ClaimTypes.Role);
        if (account is null || role is null) return null;
        return new Principal(account, user.FindFirstValue(ClaimTypes.Email) ?? "", role, user.FindFirstValue(TenantClaim));
    }
}

public static partial class TenantScope
{
    /// <summary>
    /// Resolves the single authority domain this deployment administers. Neither an administrator nor the
    /// deployment operator can switch to or administer another customer's domain via query string or form input,
    /// and an account belonging to a different domain is refused.
    /// </summary>
    public static bool TryResolve(Principal principal, string? requested, string authorityDomainId, out string tenantId)
    {
        tenantId = "";
        if (!IsValidTenantId(authorityDomainId)) return false;

        if (!principal.IsOperator)
        {
            if (principal.TenantId is null || !string.Equals(principal.TenantId, authorityDomainId, StringComparison.Ordinal))
            {
                return false;
            }
        }
        else if (principal.TenantId is not null && !string.Equals(principal.TenantId, authorityDomainId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(requested) && !string.Equals(requested, authorityDomainId, StringComparison.Ordinal))
        {
            return false;
        }

        tenantId = authorityDomainId;
        return true;
    }

    public static bool IsValidTenantId(string? tenantId) => tenantId is not null && TenantIdPattern().IsMatch(tenantId);

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{1,62}$")]
    private static partial Regex TenantIdPattern();
}
