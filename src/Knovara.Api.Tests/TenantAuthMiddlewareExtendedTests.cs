using System.Security.Cryptography;
using Knovara.Api.Middleware;

namespace Knovara.Api.Tests;

/// <summary>
/// Guards the defaults themselves: a missing or partial "Authentication" section must leave the API in
/// the header-trusting development mode rather than half-enabling authentication, and the key minimum
/// must stay at HS256's hash size, which is what Program.cs checks at startup.
/// </summary>
public class TenantAuthOptionsTests
{
    [Fact]
    public void Defaults_AreDisabledWithNoKey()
    {
        var options = new TenantAuthOptions();

        Assert.False(options.Enabled);
        Assert.Null(options.PublicKey);
        Assert.Null(options.JwksUrl);
        Assert.Null(options.SigningKey);
        Assert.Null(options.Issuer);
        Assert.Null(options.Audience);
    }

    [Fact]
    public void Defaults_UseTidAndRoleClaims()
    {
        var options = new TenantAuthOptions();
        Assert.Equal("tid", options.TenantClaim);
        Assert.Equal("role", options.RoleClaim);
        Assert.Equal("worker", options.WorkerRole);
    }

    [Fact]
    public void MinimumSigningKey_MatchesHs256HashSize()
    {
        Assert.Equal(256 / 8, TenantAuthOptions.MinimumSigningKeyBytes);
    }

    [Fact]
    public void StartupValidation_RejectsMissingKeysShortSymmetricWeakRsaAndMalformedPem()
    {
        Assert.Throws<InvalidOperationException>(() => TenantJwtConfiguration.ValidateAndPrepare(new TenantAuthOptions { Enabled = true }));
        Assert.Throws<InvalidOperationException>(() => TenantJwtConfiguration.ValidateAndPrepare(new TenantAuthOptions { Enabled = true, SigningKey = "short" }));
        Assert.Throws<InvalidOperationException>(() => TenantJwtConfiguration.ValidateAndPrepare(new TenantAuthOptions { Enabled = true, PublicKey = "not-a-pem" }));
        Assert.Throws<InvalidOperationException>(() => TenantJwtConfiguration.ValidateAndPrepare(new TenantAuthOptions { Enabled = true, JwksUrl = "ftp://bad/jwks" }));

        using var weakRsa = RSA.Create(1024);
        Assert.Throws<InvalidOperationException>(() => TenantJwtConfiguration.ValidateAndPrepare(
            new TenantAuthOptions { Enabled = true, PublicKey = weakRsa.ExportSubjectPublicKeyInfoPem() }));
    }

    [Fact]
    public void StartupValidation_AcceptsEcPublicKeyOrJwksUrlWithoutSigningKey()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (staticKeys, jwksUri, hasSymmetric) = TenantJwtConfiguration.ValidateAndPrepare(new TenantAuthOptions
        {
            Enabled = true,
            PublicKey = ecdsa.ExportSubjectPublicKeyInfoPem()
        });

        Assert.Single(staticKeys);
        Assert.Null(jwksUri);
        Assert.False(hasSymmetric);

        var (jwksStatic, uri, sym) = TenantJwtConfiguration.ValidateAndPrepare(new TenantAuthOptions
        {
            Enabled = true,
            JwksUrl = "https://control.example.com/.well-known/jwks.json"
        });
        Assert.Empty(jwksStatic);
        Assert.Equal("https://control.example.com/.well-known/jwks.json", uri!.ToString());
        Assert.False(sym);
    }
}
