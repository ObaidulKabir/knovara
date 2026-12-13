namespace Knovara.ControlPlane.Data;

/// <summary>Persistence for the control plane. Every tenant-scoped operation takes the tenant explicitly.</summary>
public interface IControlPlaneStore
{
    Task MigrateAsync(CancellationToken ct = default);

    // ---- accounts ----
    Task<int> CountAccountsAsync(CancellationToken ct = default);

    /// <returns>false if the email is already taken.</returns>
    Task<bool> CreateAccountAsync(string accountId, string email, string passwordHash, string role, string? tenantId, CancellationToken ct = default);

    Task<Account?> FindAccountByEmailAsync(string email, CancellationToken ct = default);
    Task<Account?> GetAccountAsync(string accountId, CancellationToken ct = default);
    Task<IReadOnlyList<Account>> ListAccountsAsync(string? tenantId, CancellationToken ct = default);

    /// <summary>Counts a failed sign-in and locks the account for <paramref name="lockFor"/> once <paramref name="maxAttempts"/> is reached.</summary>
    Task RecordLoginFailureAsync(string accountId, int maxAttempts, TimeSpan lockFor, CancellationToken ct = default);
    Task ResetLoginFailuresAsync(string accountId, CancellationToken ct = default);
    Task SetPasswordHashAsync(string accountId, string passwordHash, CancellationToken ct = default);

    // ---- tenants ----
    /// <returns>false if the tenant id already exists.</returns>
    Task<bool> CreateTenantAsync(string tenantId, string name, int? deviceLimit, CancellationToken ct = default);
    Task<IReadOnlyList<Tenant>> ListTenantsAsync(string? onlyTenantId, CancellationToken ct = default);
    Task<Tenant?> GetTenantAsync(string tenantId, CancellationToken ct = default);

    // ---- enrollment codes ----
    Task CreateCodeAsync(string codeId, string tenantId, string codeHash, string? label, string createdBy, DateTime expiresAt, int maxUses, CancellationToken ct = default);
    Task<IReadOnlyList<EnrollmentCode>> ListCodesAsync(string tenantId, CancellationToken ct = default);
    Task<bool> RevokeCodeAsync(string tenantId, string codeId, CancellationToken ct = default);

    // ---- devices ----
    /// <summary>
    /// Atomically validates the code (exists, not revoked, not expired, uses left), checks the tenant's device limit,
    /// registers the device and consumes one use. Either all of that happens or none of it.
    /// </summary>
    Task<EnrollResult> EnrollDeviceAsync(string codeHash, string deviceId, string deviceName, string secretHash, string? os, string? appVersion, DateTime now, CancellationToken ct = default);

    Task<IReadOnlyList<Device>> ListDevicesAsync(string tenantId, CancellationToken ct = default);
    Task<bool> SetDeviceStatusAsync(string tenantId, string deviceId, string status, CancellationToken ct = default);
    Task<DeviceCredential?> GetDeviceCredentialAsync(string deviceId, CancellationToken ct = default);
    Task TouchDeviceAsync(string deviceId, string? appVersion, string? os, DateTime now, CancellationToken ct = default);

    // ---- releases ----
    Task<bool> AddReleaseAsync(Release release, CancellationToken ct = default);
    Task<IReadOnlyList<Release>> ListReleasesAsync(CancellationToken ct = default);
    Task<Release?> GetReleaseAsync(string releaseId, CancellationToken ct = default);
    Task<Release?> GetCurrentReleaseAsync(CancellationToken ct = default);
    Task SetCurrentReleaseAsync(string releaseId, CancellationToken ct = default);
    Task<bool> DeleteReleaseAsync(string releaseId, CancellationToken ct = default);

    // ---- service credentials ----
    Task CreateServiceCredentialAsync(string credentialId, string kind, string? tenantId, string name, string secretHash, string createdBy, DateTime createdAt, CancellationToken ct = default);
    Task<IReadOnlyList<ServiceCredential>> ListServiceCredentialsAsync(string kind, string? tenantId, CancellationToken ct = default);
    Task<bool> SetServiceCredentialStatusAsync(string kind, string? tenantId, string credentialId, string status, CancellationToken ct = default);
    Task<ServiceCredentialSecret?> GetServiceCredentialAsync(string credentialId, CancellationToken ct = default);
    Task TouchServiceCredentialAsync(string credentialId, DateTime now, CancellationToken ct = default);
}
