using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Tokens;

namespace Knovara.Api.Middleware;

/// <summary>
/// Validates <see cref="TenantAuthOptions"/> at startup and builds <see cref="TokenValidationParameters"/>
/// supporting asymmetric PEM public keys, JWKS endpoints, and legacy symmetric keys without algorithm confusion.
/// </summary>
internal static class TenantJwtConfiguration
{
    private static readonly string[] AsymmetricAlgorithms =
    [
        SecurityAlgorithms.EcdsaSha256,
        SecurityAlgorithms.EcdsaSha384,
        SecurityAlgorithms.EcdsaSha512,
        SecurityAlgorithms.RsaSha256,
        SecurityAlgorithms.RsaSha384,
        SecurityAlgorithms.RsaSha512
    ];

    public static void Configure(IServiceCollection services, TenantAuthOptions options)
    {
        var (staticKeys, jwksUri, hasSymmetric) = ValidateAndPrepare(options);

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(jwt =>
            {
                // Off, or inbound claims are renamed to legacy URIs ("tid" becomes
                // .../identity/claims/tenantid) and Authentication:TenantClaim would not match the token.
                jwt.MapInboundClaims = false;

                IConfigurationManager<JsonWebKeySet>? jwksManager = null;
                if (jwksUri is not null)
                {
                    var http = jwt.BackchannelHttpHandler is not null
                        ? new HttpClient(jwt.BackchannelHttpHandler, disposeHandler: false)
                        : new HttpClient();
                    var retriever = new HttpDocumentRetriever(http)
                    {
                        RequireHttps = jwksUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    };
                    var cacheMinutes = Math.Clamp(options.JwksCacheMinutes, 1, 1440);
                    jwksManager = new ConfigurationManager<JsonWebKeySet>(
                        jwksUri.ToString(),
                        new JwksRetriever(),
                        retriever)
                    {
                        AutomaticRefreshInterval = TimeSpan.FromMinutes(cacheMinutes),
                        RefreshInterval = TimeSpan.FromSeconds(30)
                    };
                }

                jwt.TokenValidationParameters = BuildParameters(options, staticKeys, jwksManager, hasSymmetric);
            });
    }

    internal static (List<SecurityKey> StaticKeys, Uri? JwksUri, bool HasSymmetric) ValidateAndPrepare(TenantAuthOptions options)
    {
        var staticKeys = new List<SecurityKey>();
        Uri? jwksUri = null;
        var hasSymmetric = false;

        if (!string.IsNullOrWhiteSpace(options.PublicKey))
        {
            staticKeys.Add(LoadPublicKey(options.PublicKey));
        }

        if (!string.IsNullOrWhiteSpace(options.JwksUrl))
        {
            if (!Uri.TryCreate(options.JwksUrl, UriKind.Absolute, out jwksUri)
                || (jwksUri.Scheme != Uri.UriSchemeHttp && jwksUri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException("Authentication:JwksUrl must be an absolute http:// or https:// URL.");
            }
        }

        if (!string.IsNullOrWhiteSpace(options.SigningKey))
        {
            if (Encoding.UTF8.GetByteCount(options.SigningKey) < TenantAuthOptions.MinimumSigningKeyBytes)
            {
                // Fail at startup rather than on the first request that tries to validate a token.
                throw new InvalidOperationException(
                    $"Authentication:SigningKey must be at least {TenantAuthOptions.MinimumSigningKeyBytes} bytes when "
                    + "Authentication:Enabled is true. Supply it from configuration or a secret store, never from source.");
            }

            staticKeys.Add(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.SigningKey)));
            hasSymmetric = true;
        }

        if (staticKeys.Count == 0 && jwksUri is null)
        {
            throw new InvalidOperationException(
                "Authentication:Enabled is true, so configure Authentication:PublicKey, Authentication:JwksUrl, or "
                + $"Authentication:SigningKey (at least {TenantAuthOptions.MinimumSigningKeyBytes} bytes).");
        }

        return (staticKeys, jwksUri, hasSymmetric);
    }

    internal static TokenValidationParameters BuildParameters(
        TenantAuthOptions options,
        IReadOnlyList<SecurityKey> staticKeys,
        IConfigurationManager<JsonWebKeySet>? jwksManager,
        bool allowSymmetric)
    {
        var algorithms = new List<string>(AsymmetricAlgorithms);
        if (allowSymmetric) algorithms.Add(SecurityAlgorithms.HmacSha256);

        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = options.Issuer is not null,
            ValidIssuer = options.Issuer,
            ValidateAudience = options.Audience is not null,
            ValidAudience = options.Audience,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            RoleClaimType = options.RoleClaim,
            ValidAlgorithms = algorithms
        };

        if (staticKeys.Count > 0)
        {
            parameters.IssuerSigningKeys = staticKeys;
        }

        if (jwksManager is not null)
        {
            parameters.IssuerSigningKeyResolver = (_, _, kid, _) =>
            {
                var jwks = jwksManager.GetConfigurationAsync(CancellationToken.None).GetAwaiter().GetResult();
                var keys = jwks.GetSigningKeys();
                var matched = string.IsNullOrEmpty(kid)
                    ? keys
                    : keys.Where(k => string.Equals(k.KeyId, kid, StringComparison.Ordinal)).ToList();

                // If kid didn't match cached JWKS (key rotation), refresh once and check again.
                if (matched.Count == 0 && !string.IsNullOrEmpty(kid))
                {
                    jwksManager.RequestRefresh();
                    jwks = jwksManager.GetConfigurationAsync(CancellationToken.None).GetAwaiter().GetResult();
                    keys = jwks.GetSigningKeys();
                    matched = keys.Where(k => string.Equals(k.KeyId, kid, StringComparison.Ordinal)).ToList();
                }

                return matched.Concat(staticKeys);
            };
        }

        return parameters;
    }

    internal static SecurityKey LoadPublicKey(string rawPem)
    {
        var pem = rawPem.Replace("\\n", "\n").Trim();

        var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportFromPem(pem);
            if (ecdsa.KeySize < TenantAuthOptions.MinimumEcKeyBits)
            {
                throw new InvalidOperationException(
                    $"Authentication:PublicKey ECDSA size {ecdsa.KeySize} bits is too small; minimum is {TenantAuthOptions.MinimumEcKeyBits} bits.");
            }
            return new ECDsaSecurityKey(ecdsa);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or NotSupportedException)
        {
            ecdsa.Dispose();
        }
        catch
        {
            ecdsa.Dispose();
            throw;
        }

        var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(pem);
            if (rsa.KeySize < TenantAuthOptions.MinimumRsaKeyBits)
            {
                throw new InvalidOperationException(
                    $"Authentication:PublicKey RSA size {rsa.KeySize} bits is too small; minimum is {TenantAuthOptions.MinimumRsaKeyBits} bits.");
            }
            return new RsaSecurityKey(rsa);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or NotSupportedException)
        {
            rsa.Dispose();
        }
        catch
        {
            rsa.Dispose();
            throw;
        }

        throw new InvalidOperationException(
            "Authentication:PublicKey must be a valid PEM-encoded ECDSA or RSA public key.");
    }

    private sealed class JwksRetriever : IConfigurationRetriever<JsonWebKeySet>
    {
        public async Task<JsonWebKeySet> GetConfigurationAsync(string address, IDocumentRetriever retriever, CancellationToken cancel)
        {
            var json = await retriever.GetDocumentAsync(address, cancel).ConfigureAwait(false);
            return new JsonWebKeySet(json);
        }
    }
}
