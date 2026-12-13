using Npgsql;

namespace Knovara.ControlPlane.Data;

public sealed class PostgresControlPlaneStore(NpgsqlDataSource dataSource) : IControlPlaneStore
{
    private const string UniqueViolation = "23505";

    public async Task MigrateAsync(CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand(Schema.Sql);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---------------------------------------------------------------- accounts

    public async Task<int> CountAccountsAsync(CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("SELECT count(*) FROM cp_accounts");
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    public async Task<bool> CreateAccountAsync(string accountId, string email, string passwordHash, string role, string? tenantId, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("""
            INSERT INTO cp_accounts (account_id, email, password_hash, role, tenant_id)
            VALUES (@id, @email, @hash, @role, @tenant)
            """);
        cmd.Parameters.AddWithValue("id", accountId);
        cmd.Parameters.AddWithValue("email", email);
        cmd.Parameters.AddWithValue("hash", passwordHash);
        cmd.Parameters.AddWithValue("role", role);
        cmd.Parameters.AddWithValue("tenant", (object?)tenantId ?? DBNull.Value);
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
            return true;
        }
        catch (PostgresException ex) when (ex.SqlState == UniqueViolation)
        {
            return false;
        }
    }

    private const string AccountColumns = "account_id, email, password_hash, role, tenant_id, failed_attempts, locked_until";

    public async Task<Account?> FindAccountByEmailAsync(string email, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand($"SELECT {AccountColumns} FROM cp_accounts WHERE lower(email) = lower(@email)");
        cmd.Parameters.AddWithValue("email", email);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadAccount(reader) : null;
    }

    public async Task<Account?> GetAccountAsync(string accountId, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand($"SELECT {AccountColumns} FROM cp_accounts WHERE account_id = @id");
        cmd.Parameters.AddWithValue("id", accountId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadAccount(reader) : null;
    }

    public async Task<IReadOnlyList<Account>> ListAccountsAsync(string? tenantId, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand(
            $"SELECT {AccountColumns} FROM cp_accounts WHERE (@tenant::text IS NULL OR tenant_id = @tenant) ORDER BY created_at");
        cmd.Parameters.AddWithValue("tenant", (object?)tenantId ?? DBNull.Value);
        var list = new List<Account>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) list.Add(ReadAccount(reader));
        return list;
    }

    public async Task RecordLoginFailureAsync(string accountId, int maxAttempts, TimeSpan lockFor, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("""
            UPDATE cp_accounts
            SET failed_attempts = failed_attempts + 1,
                locked_until = CASE WHEN failed_attempts + 1 >= @max THEN now() + @lock ELSE locked_until END
            WHERE account_id = @id
            """);
        cmd.Parameters.AddWithValue("id", accountId);
        cmd.Parameters.AddWithValue("max", maxAttempts);
        cmd.Parameters.AddWithValue("lock", lockFor);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task ResetLoginFailuresAsync(string accountId, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("UPDATE cp_accounts SET failed_attempts = 0, locked_until = NULL WHERE account_id = @id");
        cmd.Parameters.AddWithValue("id", accountId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SetPasswordHashAsync(string accountId, string passwordHash, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("UPDATE cp_accounts SET password_hash = @hash, failed_attempts = 0, locked_until = NULL WHERE account_id = @id");
        cmd.Parameters.AddWithValue("id", accountId);
        cmd.Parameters.AddWithValue("hash", passwordHash);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static Account ReadAccount(NpgsqlDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
        r.IsDBNull(4) ? null : r.GetString(4), r.GetInt32(5), r.IsDBNull(6) ? null : r.GetDateTime(6));

    // ---------------------------------------------------------------- tenants

    public async Task<bool> CreateTenantAsync(string tenantId, string name, int? deviceLimit, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand(
            "INSERT INTO cp_tenants (tenant_id, name, device_limit) VALUES (@id, @name, @limit) ON CONFLICT (tenant_id) DO NOTHING");
        cmd.Parameters.AddWithValue("id", tenantId);
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddWithValue("limit", (object?)deviceLimit ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    private const string TenantSelect = """
        SELECT t.tenant_id, t.name, t.device_limit, t.created_at,
               (SELECT count(*) FROM cp_devices d WHERE d.tenant_id = t.tenant_id AND d.status = 'active')
        FROM cp_tenants t
        """;

    public async Task<IReadOnlyList<Tenant>> ListTenantsAsync(string? onlyTenantId, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand($"{TenantSelect} WHERE (@only::text IS NULL OR t.tenant_id = @only) ORDER BY t.tenant_id");
        cmd.Parameters.AddWithValue("only", (object?)onlyTenantId ?? DBNull.Value);
        var list = new List<Tenant>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) list.Add(ReadTenant(reader));
        return list;
    }

    public async Task<Tenant?> GetTenantAsync(string tenantId, CancellationToken ct = default)
        => (await ListTenantsAsync(tenantId, ct)).FirstOrDefault();

    private static Tenant ReadTenant(NpgsqlDataReader r) => new(
        r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetInt32(2), r.GetDateTime(3), (int)r.GetInt64(4));

    // ---------------------------------------------------------------- enrollment codes

    public async Task CreateCodeAsync(string codeId, string tenantId, string codeHash, string? label, string createdBy, DateTime expiresAt, int maxUses, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("""
            INSERT INTO cp_enrollment_codes (code_id, tenant_id, code_hash, label, created_by, expires_at, max_uses)
            VALUES (@id, @tenant, @hash, @label, @by, @expires, @max)
            """);
        cmd.Parameters.AddWithValue("id", codeId);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("hash", codeHash);
        cmd.Parameters.AddWithValue("label", (object?)label ?? DBNull.Value);
        cmd.Parameters.AddWithValue("by", createdBy);
        cmd.Parameters.AddWithValue("expires", expiresAt);
        cmd.Parameters.AddWithValue("max", maxUses);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<EnrollmentCode>> ListCodesAsync(string tenantId, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("""
            SELECT code_id, tenant_id, label, created_by, created_at, expires_at, max_uses, uses, revoked
            FROM cp_enrollment_codes WHERE tenant_id = @tenant ORDER BY created_at DESC
            """);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        var list = new List<EnrollmentCode>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new EnrollmentCode(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3),
                r.GetDateTime(4), r.GetDateTime(5), r.GetInt32(6), r.GetInt32(7), r.GetBoolean(8)));
        }
        return list;
    }

    public async Task<bool> RevokeCodeAsync(string tenantId, string codeId, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("UPDATE cp_enrollment_codes SET revoked = true WHERE code_id = @id AND tenant_id = @tenant");
        cmd.Parameters.AddWithValue("id", codeId);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    // ---------------------------------------------------------------- devices

    public async Task<EnrollResult> EnrollDeviceAsync(
        string codeHash, string deviceId, string deviceName, string secretHash, string? os, string? appVersion, DateTime now, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        string codeId, tenantId;
        await using (var find = new NpgsqlCommand("""
            SELECT code_id, tenant_id FROM cp_enrollment_codes
            WHERE code_hash = @hash AND NOT revoked AND expires_at > @now AND uses < max_uses
            FOR UPDATE
            """, conn, tx))
        {
            find.Parameters.AddWithValue("hash", codeHash);
            find.Parameters.AddWithValue("now", now);
            await using var reader = await find.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return new EnrollResult(EnrollOutcome.InvalidCode);
            codeId = reader.GetString(0);
            tenantId = reader.GetString(1);
        }

        // Locking the tenant row serialises concurrent enrollments, so the limit cannot be overshot by a race.
        int? limit;
        await using (var lockTenant = new NpgsqlCommand("SELECT device_limit FROM cp_tenants WHERE tenant_id = @t FOR UPDATE", conn, tx))
        {
            lockTenant.Parameters.AddWithValue("t", tenantId);
            var value = await lockTenant.ExecuteScalarAsync(ct);
            limit = value is null or DBNull ? null : Convert.ToInt32(value);
        }

        if (limit is { } max)
        {
            await using var count = new NpgsqlCommand("SELECT count(*) FROM cp_devices WHERE tenant_id = @t AND status = 'active'", conn, tx);
            count.Parameters.AddWithValue("t", tenantId);
            if (Convert.ToInt32(await count.ExecuteScalarAsync(ct)) >= max)
            {
                return new EnrollResult(EnrollOutcome.DeviceLimitReached, tenantId);
            }
        }

        await using (var insert = new NpgsqlCommand("""
            INSERT INTO cp_devices (device_id, tenant_id, name, secret_hash, enrolled_via, enrolled_at, last_seen_at, app_version, os)
            VALUES (@id, @tenant, @name, @secret, @code, @now, @now, @ver, @os)
            """, conn, tx))
        {
            insert.Parameters.AddWithValue("id", deviceId);
            insert.Parameters.AddWithValue("tenant", tenantId);
            insert.Parameters.AddWithValue("name", deviceName);
            insert.Parameters.AddWithValue("secret", secretHash);
            insert.Parameters.AddWithValue("code", codeId);
            insert.Parameters.AddWithValue("now", now);
            insert.Parameters.AddWithValue("ver", (object?)appVersion ?? DBNull.Value);
            insert.Parameters.AddWithValue("os", (object?)os ?? DBNull.Value);
            await insert.ExecuteNonQueryAsync(ct);
        }

        await using (var use = new NpgsqlCommand("UPDATE cp_enrollment_codes SET uses = uses + 1 WHERE code_id = @id", conn, tx))
        {
            use.Parameters.AddWithValue("id", codeId);
            await use.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return new EnrollResult(EnrollOutcome.Enrolled, tenantId);
    }

    public async Task<IReadOnlyList<Device>> ListDevicesAsync(string tenantId, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("""
            SELECT device_id, tenant_id, name, status, enrolled_at, last_seen_at, app_version, os, revoked_at
            FROM cp_devices WHERE tenant_id = @tenant ORDER BY enrolled_at DESC
            """);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        var list = new List<Device>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new Device(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetDateTime(4),
                r.IsDBNull(5) ? null : r.GetDateTime(5), r.IsDBNull(6) ? null : r.GetString(6),
                r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetDateTime(8)));
        }
        return list;
    }

    public async Task<bool> SetDeviceStatusAsync(string tenantId, string deviceId, string status, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("""
            UPDATE cp_devices
            SET status = @status, revoked_at = CASE WHEN @status = 'revoked' THEN now() ELSE NULL END
            WHERE device_id = @id AND tenant_id = @tenant
            """);
        cmd.Parameters.AddWithValue("id", deviceId);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("status", status);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<DeviceCredential?> GetDeviceCredentialAsync(string deviceId, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("SELECT device_id, tenant_id, secret_hash, status FROM cp_devices WHERE device_id = @id");
        cmd.Parameters.AddWithValue("id", deviceId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new DeviceCredential(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)) : null;
    }

    public async Task TouchDeviceAsync(string deviceId, string? appVersion, string? os, DateTime now, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("""
            UPDATE cp_devices
            SET last_seen_at = @now, app_version = coalesce(@ver, app_version), os = coalesce(@os, os)
            WHERE device_id = @id
            """);
        cmd.Parameters.AddWithValue("id", deviceId);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("ver", (object?)appVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("os", (object?)os ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---------------------------------------------------------------- releases

    private const string ReleaseColumns = "release_id, version, file_name, sha256, size_bytes, notes, uploaded_by, uploaded_at, is_current";

    public async Task<bool> AddReleaseAsync(Release release, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand($"""
            INSERT INTO cp_releases ({ReleaseColumns}) VALUES (@id, @ver, @file, @sha, @size, @notes, @by, @at, false)
            """);
        cmd.Parameters.AddWithValue("id", release.ReleaseId);
        cmd.Parameters.AddWithValue("ver", release.Version);
        cmd.Parameters.AddWithValue("file", release.FileName);
        cmd.Parameters.AddWithValue("sha", release.Sha256);
        cmd.Parameters.AddWithValue("size", release.SizeBytes);
        cmd.Parameters.AddWithValue("notes", (object?)release.Notes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("by", (object?)release.UploadedBy ?? DBNull.Value);
        cmd.Parameters.AddWithValue("at", release.UploadedAt);
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
            return true;
        }
        catch (PostgresException ex) when (ex.SqlState == UniqueViolation)
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<Release>> ListReleasesAsync(CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand($"SELECT {ReleaseColumns} FROM cp_releases ORDER BY uploaded_at DESC");
        var list = new List<Release>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(ReadRelease(r));
        return list;
    }

    public async Task<Release?> GetReleaseAsync(string releaseId, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand($"SELECT {ReleaseColumns} FROM cp_releases WHERE release_id = @id");
        cmd.Parameters.AddWithValue("id", releaseId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadRelease(r) : null;
    }

    public async Task<Release?> GetCurrentReleaseAsync(CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand($"SELECT {ReleaseColumns} FROM cp_releases WHERE is_current");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadRelease(r) : null;
    }

    public async Task SetCurrentReleaseAsync(string releaseId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var clear = new NpgsqlCommand("UPDATE cp_releases SET is_current = false WHERE is_current", conn, tx))
        {
            await clear.ExecuteNonQueryAsync(ct);
        }
        await using (var set = new NpgsqlCommand("UPDATE cp_releases SET is_current = true WHERE release_id = @id", conn, tx))
        {
            set.Parameters.AddWithValue("id", releaseId);
            await set.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task<bool> DeleteReleaseAsync(string releaseId, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("DELETE FROM cp_releases WHERE release_id = @id");
        cmd.Parameters.AddWithValue("id", releaseId);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    private static Release ReadRelease(NpgsqlDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4),
        r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.GetDateTime(7), r.GetBoolean(8));

    // ---------------------------------------------------------------- service credentials

    public async Task CreateServiceCredentialAsync(
        string credentialId, string kind, string? tenantId, string name, string secretHash,
        string createdBy, DateTime createdAt, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("""
            INSERT INTO cp_service_credentials (credential_id, kind, tenant_id, name, secret_hash, created_by, created_at)
            VALUES (@id, @kind, @tenant, @name, @hash, @by, @at)
            """);
        cmd.Parameters.AddWithValue("id", credentialId);
        cmd.Parameters.AddWithValue("kind", kind);
        cmd.Parameters.AddWithValue("tenant", (object?)tenantId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddWithValue("hash", secretHash);
        cmd.Parameters.AddWithValue("by", createdBy);
        cmd.Parameters.AddWithValue("at", createdAt);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<ServiceCredential>> ListServiceCredentialsAsync(string kind, string? tenantId, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("""
            SELECT credential_id, kind, tenant_id, name, status, created_by, created_at, last_used_at, revoked_at
            FROM cp_service_credentials
            WHERE kind = @kind AND (@tenant::text IS NULL OR tenant_id = @tenant)
            ORDER BY created_at DESC
            """);
        cmd.Parameters.AddWithValue("kind", kind);
        cmd.Parameters.AddWithValue("tenant", (object?)tenantId ?? DBNull.Value);
        var list = new List<ServiceCredential>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new ServiceCredential(
                r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                r.GetString(3), r.GetString(4), r.GetString(5), r.GetDateTime(6),
                r.IsDBNull(7) ? null : r.GetDateTime(7), r.IsDBNull(8) ? null : r.GetDateTime(8)));
        }
        return list;
    }

    public async Task<bool> SetServiceCredentialStatusAsync(string kind, string? tenantId, string credentialId, string status, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("""
            UPDATE cp_service_credentials
            SET status = @status, revoked_at = CASE WHEN @status = 'revoked' THEN now() ELSE NULL END
            WHERE credential_id = @id AND kind = @kind AND (tenant_id IS NOT DISTINCT FROM @tenant)
            """);
        cmd.Parameters.AddWithValue("id", credentialId);
        cmd.Parameters.AddWithValue("kind", kind);
        cmd.Parameters.AddWithValue("tenant", (object?)tenantId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("status", status);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<ServiceCredentialSecret?> GetServiceCredentialAsync(string credentialId, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand(
            "SELECT credential_id, kind, tenant_id, secret_hash, status FROM cp_service_credentials WHERE credential_id = @id");
        cmd.Parameters.AddWithValue("id", credentialId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)
            ? new ServiceCredentialSecret(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.GetString(4))
            : null;
    }

    public async Task TouchServiceCredentialAsync(string credentialId, DateTime now, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("UPDATE cp_service_credentials SET last_used_at = @now WHERE credential_id = @id");
        cmd.Parameters.AddWithValue("id", credentialId);
        cmd.Parameters.AddWithValue("now", now);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
