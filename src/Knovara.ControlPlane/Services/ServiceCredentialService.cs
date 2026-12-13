using Knovara.ControlPlane.Data;

namespace Knovara.ControlPlane.Services;

public sealed record ServiceTokenRequest(string? ServiceId, string? ServiceSecret);

public sealed record ServiceTokenSession(
    string ServiceId, string Kind, string? TenantId, string ApiBaseUrl, string AccessToken, DateTime ExpiresAt);

public sealed record CreatedServiceCredential(
    string CredentialId, string Kind, string? TenantId, string Name, string Secret, IssuedToken? StaticJwt);

public enum ServiceTokenFailure { None, BadRequest, InvalidCredentials, Revoked }

public sealed record ServiceTokenResult(ServiceTokenSession? Session, ServiceTokenFailure Failure, string? Message = null)
{
    public static ServiceTokenResult Ok(ServiceTokenSession s) => new(s, ServiceTokenFailure.None);
    public static ServiceTokenResult Fail(ServiceTokenFailure f, string message) => new(null, f, message);
}

/// <summary>Creates, manages, and exchanges service credentials for CLI, MCP server, and worker callers.</summary>
public sealed class ServiceCredentialService(
    IControlPlaneStore store, DeviceTokenIssuer issuer, DataPlaneOptions dataPlane, TokenOptions tokenOptions, TimeProvider clock)
{
    private const int MaxNameLength = 80;

    public async Task<CreatedServiceCredential?> CreateAsync(
        string kind, string? tenantId, string? name, string createdBy, int? staticJwtDays = null, CancellationToken ct = default)
    {
        var cleanName = name?.Trim();
        if (string.IsNullOrEmpty(cleanName) || cleanName.Any(char.IsControl)) return null;
        if (cleanName.Length > MaxNameLength) cleanName = cleanName[..MaxNameLength];

        if (kind == ServiceCredentialKind.Tenant && string.IsNullOrWhiteSpace(tenantId)) return null;
        if (kind == ServiceCredentialKind.Worker) tenantId = null;

        var prefix = kind == ServiceCredentialKind.Worker ? "wrk_" : "svc_";
        var credentialId = prefix + Guid.NewGuid().ToString("n")[..24];
        var secret = DeviceSecrets.Generate();
        var now = clock.GetUtcNow().UtcDateTime;

        await store.CreateServiceCredentialAsync(
            credentialId, kind, tenantId, cleanName, DeviceSecrets.Hash(secret), createdBy, now, ct);

        IssuedToken? staticJwt = null;
        if (staticJwtDays is > 0)
        {
            var days = Math.Min(staticJwtDays.Value, tokenOptions.MaxStaticServiceTokenDays);
            var role = kind == ServiceCredentialKind.Worker ? DeviceTokenIssuer.WorkerRole : DeviceTokenIssuer.ServiceRole;
            staticJwt = issuer.IssueServiceToken(credentialId, tenantId, role, TimeSpan.FromDays(days));
        }

        return new CreatedServiceCredential(credentialId, kind, tenantId, cleanName, secret, staticJwt);
    }

    public async Task<ServiceTokenResult> ExchangeTokenAsync(ServiceTokenRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.ServiceId) || string.IsNullOrEmpty(request.ServiceSecret))
        {
            return ServiceTokenResult.Fail(ServiceTokenFailure.BadRequest, "serviceId and serviceSecret are required.");
        }

        var credential = await store.GetServiceCredentialAsync(request.ServiceId, ct);
        if (credential is null || !DeviceSecrets.Verify(request.ServiceSecret, credential.SecretHash))
        {
            return ServiceTokenResult.Fail(ServiceTokenFailure.InvalidCredentials, "Unknown service credential or wrong secret.");
        }

        if (credential.Status != DeviceStatus.Active)
        {
            return ServiceTokenResult.Fail(ServiceTokenFailure.Revoked, "This service credential has been revoked by an administrator.");
        }

        var role = credential.Kind == ServiceCredentialKind.Worker
            ? DeviceTokenIssuer.WorkerRole
            : DeviceTokenIssuer.ServiceRole;

        var token = issuer.IssueServiceToken(credential.CredentialId, credential.TenantId, role);
        await store.TouchServiceCredentialAsync(credential.CredentialId, clock.GetUtcNow().UtcDateTime, ct);

        return ServiceTokenResult.Ok(new ServiceTokenSession(
            credential.CredentialId, credential.Kind, credential.TenantId, dataPlane.BaseUrl, token.AccessToken, token.ExpiresAt));
    }
}
