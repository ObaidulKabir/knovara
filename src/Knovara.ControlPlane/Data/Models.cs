namespace Knovara.ControlPlane.Data;

public static class Roles
{
    /// <summary>The deployment operator: manages this deployment's authority domain, accounts and installer releases.</summary>
    public const string Platform = "platform";

    /// <summary>A domain administrator: manages devices and enrollment codes of this authority domain.</summary>
    public const string Tenant = "tenant";
}

public static class DeviceStatus
{
    public const string Active = "active";
    public const string Revoked = "revoked";
}

public sealed record Tenant(string TenantId, string Name, int? DeviceLimit, DateTime CreatedAt, int ActiveDevices);

public sealed record Account(
    string AccountId, string Email, string PasswordHash, string Role, string? TenantId,
    int FailedAttempts, DateTime? LockedUntil);

public sealed record EnrollmentCode(
    string CodeId, string TenantId, string? Label, string CreatedBy, DateTime CreatedAt,
    DateTime ExpiresAt, int MaxUses, int Uses, bool Revoked)
{
    public string State(DateTime now) =>
        Revoked ? "revoked" : now >= ExpiresAt ? "expired" : Uses >= MaxUses ? "used up" : "valid";
}

public sealed record Device(
    string DeviceId, string TenantId, string Name, string Status, DateTime EnrolledAt,
    DateTime? LastSeenAt, string? AppVersion, string? Os, DateTime? RevokedAt);

/// <summary>What the token endpoint needs to authenticate a device; the secret itself is only ever stored as a hash.</summary>
public sealed record DeviceCredential(string DeviceId, string TenantId, string SecretHash, string Status);

public sealed record Release(
    string ReleaseId, string Version, string FileName, string Sha256, long SizeBytes,
    string? Notes, string? UploadedBy, DateTime UploadedAt, bool IsCurrent);

public enum EnrollOutcome { Enrolled, InvalidCode, DeviceLimitReached }

public sealed record EnrollResult(EnrollOutcome Outcome, string? TenantId = null);
