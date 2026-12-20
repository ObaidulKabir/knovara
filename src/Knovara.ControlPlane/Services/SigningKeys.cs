using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;

namespace Knovara.ControlPlane.Services;

/// <summary>
/// Loads the control plane's token-signing key (asymmetric ECDSA/RSA PEM preferred; legacy HS256 supported)
/// and derives the public-only JWKS representation served at <c>/.well-known/jwks.json</c>.
/// </summary>
internal sealed class SigningKeyMaterial : IDisposable
{
    private readonly IDisposable? _ownedKey;

    internal SigningKeyMaterial(SigningCredentials credentials, string jwksJson, IDisposable? ownedKey)
    {
        Credentials = credentials;
        JwksJson = jwksJson;
        _ownedKey = ownedKey;
    }

    public SigningCredentials Credentials { get; }
    public string JwksJson { get; }

    public static SigningKeyMaterial Create(TokenOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.PrivateKey))
        {
            return SigningKeys.LoadAsymmetric(options.PrivateKey);
        }

        if (Encoding.UTF8.GetByteCount(options.SigningKey) < TokenOptions.MinimumSigningKeyBytes)
        {
            throw new InvalidOperationException(
                $"Tokens:PrivateKey or a Tokens:SigningKey of at least {TokenOptions.MinimumSigningKeyBytes} bytes is required.");
        }

        var symmetric = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.SigningKey));
        return new SigningKeyMaterial(
            new SigningCredentials(symmetric, SecurityAlgorithms.HmacSha256),
            """{"keys":[]}""",
            ownedKey: null);
    }

    public void Dispose() => _ownedKey?.Dispose();
}

internal static class SigningKeys
{
    public static string NormalizePem(string pem) => pem.Replace("\\n", "\n").Trim();

    public static SigningKeyMaterial LoadAsymmetric(string rawPem)
    {
        var pem = NormalizePem(rawPem);
        if (TryLoadEc(pem, out var ecMaterial)) return ecMaterial!;
        if (TryLoadRsa(pem, out var rsaMaterial)) return rsaMaterial!;

        throw new InvalidOperationException(
            $"Tokens:PrivateKey must be a valid PEM-encoded ECDSA (P-256 or larger) or RSA ({TokenOptions.MinimumRsaKeyBits}-bit or larger) private key.");
    }

    private static bool TryLoadEc(string pem, out SigningKeyMaterial? material)
    {
        var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportFromPem(pem);
            var alg = ecdsa.KeySize switch
            {
                256 => SecurityAlgorithms.EcdsaSha256,
                384 => SecurityAlgorithms.EcdsaSha384,
                521 => SecurityAlgorithms.EcdsaSha512,
                _ => throw new InvalidOperationException(
                    $"ECDSA private key size {ecdsa.KeySize} is unsupported; use P-256, P-384, or P-521.")
            };

            // Verify private parameters are present (not a public key accidentally passed as PrivateKey)
            _ = ecdsa.ExportParameters(includePrivateParameters: true);

            using var publicOnly = ECDsa.Create(ecdsa.ExportParameters(includePrivateParameters: false));
            var publicJwk = JsonWebKeyConverter.ConvertFromECDsaSecurityKey(new ECDsaSecurityKey(publicOnly));
            var kid = Base64UrlEncoder.Encode(publicJwk.ComputeJwkThumbprint());

            var signingKey = new ECDsaSecurityKey(ecdsa) { KeyId = kid };
            var jwksJson = JsonSerializer.Serialize(new
            {
                keys = new[]
                {
                    new
                    {
                        kty = publicJwk.Kty,
                        use = "sig",
                        kid,
                        alg,
                        crv = publicJwk.Crv,
                        x = publicJwk.X,
                        y = publicJwk.Y
                    }
                }
            });

            material = new SigningKeyMaterial(new SigningCredentials(signingKey, alg), jwksJson, ecdsa);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or NotSupportedException)
        {
            ecdsa.Dispose();
            material = null;
            return false;
        }
        catch
        {
            ecdsa.Dispose();
            throw;
        }
    }

    private static bool TryLoadRsa(string pem, out SigningKeyMaterial? material)
    {
        var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(pem);
            if (rsa.KeySize < TokenOptions.MinimumRsaKeyBits)
            {
                throw new InvalidOperationException(
                    $"RSA private key size {rsa.KeySize} bits is too small; minimum is {TokenOptions.MinimumRsaKeyBits} bits.");
            }

            var pubParams = rsa.ExportParameters(includePrivateParameters: false);
            var privParams = rsa.ExportParameters(includePrivateParameters: true);
            if (privParams.D is null || privParams.D.Length == 0)
            {
                throw new InvalidOperationException("Tokens:PrivateKey must contain private key parameters, not only a public key.");
            }

            using var publicOnly = RSA.Create(pubParams);
            var publicJwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(publicOnly));
            var kid = Base64UrlEncoder.Encode(publicJwk.ComputeJwkThumbprint());

            var signingKey = new RsaSecurityKey(rsa) { KeyId = kid };
            var jwksJson = JsonSerializer.Serialize(new
            {
                keys = new[]
                {
                    new
                    {
                        kty = publicJwk.Kty,
                        use = "sig",
                        kid,
                        alg = SecurityAlgorithms.RsaSha256,
                        n = publicJwk.N,
                        e = publicJwk.E
                    }
                }
            });

            material = new SigningKeyMaterial(
                new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256),
                jwksJson,
                rsa);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or NotSupportedException)
        {
            rsa.Dispose();
            material = null;
            return false;
        }
        catch
        {
            rsa.Dispose();
            throw;
        }
    }
}
