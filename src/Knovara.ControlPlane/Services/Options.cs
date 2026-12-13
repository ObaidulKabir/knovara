using System.Text;

namespace Knovara.ControlPlane.Services;

/// <summary>
/// How access tokens are signed. Asymmetric keys (<see cref="PrivateKey"/>, PEM ECDSA P-256 or RSA 2048+) are
/// preferred so verifiers only hold the public key or fetch <c>/.well-known/jwks.json</c>. <see cref="SigningKey"/>
/// remains as a legacy symmetric fallback for single-deployment setups.
/// </summary>
public sealed class TokenOptions
{
    public const int MinimumSigningKeyBytes = 32;
    public const int MinimumRsaKeyBits = 2048;
    public const int MinimumEcKeyBits = 256;

    public string? PrivateKey { get; init; }
    public string SigningKey { get; init; } = "";
    public string Issuer { get; init; } = "knovara-control-plane";
    public string Audience { get; init; } = "knovara-api";

    /// <summary>Must equal the API's Authentication:TenantClaim.</summary>
    public string TenantClaim { get; init; } = "tid";

    /// <summary>Must equal the API's Authentication:RoleClaim.</summary>
    public string RoleClaim { get; init; } = "role";

    /// <summary>
    /// Short on purpose: revoking a device or service credential takes effect when its current token expires,
    /// because the API validates tokens statelessly. 15 minutes bounds how long a revoked caller keeps working.
    /// </summary>
    public int LifetimeMinutes { get; init; } = 15;

    /// <summary>Maximum lifetime (days) allowed when minting a static service token from the dashboard.</summary>
    public int MaxStaticServiceTokenDays { get; init; } = 90;

    public void Validate()
    {
        if (!string.IsNullOrWhiteSpace(PrivateKey))
        {
            using var _ = SigningKeys.LoadAsymmetric(PrivateKey);
        }
        else if (Encoding.UTF8.GetByteCount(SigningKey) < MinimumSigningKeyBytes)
        {
            throw new InvalidOperationException(
                $"Tokens:PrivateKey (recommended PEM ECDSA/RSA private key) or Tokens:SigningKey (at least {MinimumSigningKeyBytes} bytes) "
                + "is required. Supply it from configuration or a secret store, never from source.");
        }
        if (LifetimeMinutes is < 1 or > 24 * 60) throw new InvalidOperationException("Tokens:LifetimeMinutes must be between 1 and 1440.");
        if (MaxStaticServiceTokenDays is < 1 or > 365) throw new InvalidOperationException("Tokens:MaxStaticServiceTokenDays must be between 1 and 365.");
    }
}

public sealed class DataPlaneOptions
{
    /// <summary>Where enrolled desktops should send retrieval/ingestion requests (Knovara.Api).</summary>
    public string BaseUrl { get; init; } = "http://localhost:5299";
}

public sealed class ReleaseOptions
{
    /// <summary>Folder on this server's disk that holds the uploaded installers.</summary>
    public string Directory { get; init; } = "data/releases";

    public long MaxUploadBytes { get; init; } = 600L * 1024 * 1024;
}

public sealed class BootstrapOptions
{
    /// <summary>Creates the first platform account when the database has none. Supply from the environment; remove afterwards.</summary>
    public string? AdminEmail { get; init; }
    public string? AdminPassword { get; init; }
}
