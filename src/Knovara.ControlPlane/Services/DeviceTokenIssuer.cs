using System.Security.Claims;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Knovara.ControlPlane.Services;

public sealed record IssuedToken(string AccessToken, DateTime ExpiresAt);

/// <summary>
/// Mints JWTs accepted by the data-plane API (device tokens, tenant service tokens, and worker tokens).
/// Claims are derived exclusively from server-side records, never from caller input.
/// </summary>
public sealed class DeviceTokenIssuer(TokenOptions options, TimeProvider clock) : IDisposable
{
    public const string DeviceRole = "device";
    public const string ServiceRole = "service";
    public const string WorkerRole = "worker";

    private readonly SigningKeyMaterial _keys = SigningKeyMaterial.Create(options);
    private readonly JsonWebTokenHandler _handler = new();

    public string GetJwksJson() => _keys.JwksJson;

    public IssuedToken Issue(string deviceId, string tenantId)
        => IssueInternal(
            [
                new Claim(JwtRegisteredClaimNames.Sub, deviceId),
                new Claim("did", deviceId),
                new Claim(options.RoleClaim, DeviceRole),
                new Claim(options.TenantClaim, tenantId)
            ],
            TimeSpan.FromMinutes(options.LifetimeMinutes));

    public IssuedToken IssueServiceToken(string serviceId, string? tenantId, string role, TimeSpan? lifetime = null)
    {
        if (string.IsNullOrWhiteSpace(serviceId)) throw new ArgumentException("serviceId is required.", nameof(serviceId));
        if (string.IsNullOrWhiteSpace(role)) throw new ArgumentException("role is required.", nameof(role));

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, serviceId),
            new("sid", serviceId),
            new(options.RoleClaim, role)
        };

        if (string.Equals(role, WorkerRole, StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(tenantId))
            {
                throw new InvalidOperationException("A worker token must not carry a fixed tenant claim.");
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(tenantId))
            {
                throw new InvalidOperationException("A tenant service token requires a tenant id.");
            }
            claims.Add(new(options.TenantClaim, tenantId));
        }

        return IssueInternal(claims, lifetime ?? TimeSpan.FromMinutes(options.LifetimeMinutes));
    }

    private IssuedToken IssueInternal(IEnumerable<Claim> claims, TimeSpan lifetime)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var expires = now.Add(lifetime);

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = options.Issuer,
            Audience = options.Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = expires,
            Subject = new ClaimsIdentity(claims),
            SigningCredentials = _keys.Credentials
        };

        return new IssuedToken(_handler.CreateToken(descriptor), expires);
    }

    public void Dispose() => _keys.Dispose();
}
