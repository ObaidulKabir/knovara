namespace Knovara.ControlPlane.Data;

/// <summary>
/// The control plane owns its tables (cp_*) and creates them itself at startup, so adding it to an existing
/// Knovara database needs no manual migration. Everything here is idempotent. There is deliberately no
/// foreign key from the data plane's `resources` table to cp_tenants: the retrieval engine must keep working
/// without the control plane, and deleting a tenant here must never delete a customer's knowledge.
/// </summary>
internal static class Schema
{
    public const string Sql = """
        CREATE TABLE IF NOT EXISTS cp_tenants (
            tenant_id     TEXT PRIMARY KEY CHECK (tenant_id ~ '^[a-z0-9][a-z0-9_-]{1,62}$'),
            name          TEXT NOT NULL,
            device_limit  INTEGER CHECK (device_limit IS NULL OR device_limit > 0),
            created_at    TIMESTAMPTZ NOT NULL DEFAULT now()
        );

        CREATE TABLE IF NOT EXISTS cp_accounts (
            account_id       TEXT PRIMARY KEY,
            email            TEXT NOT NULL,
            password_hash    TEXT NOT NULL,
            role             TEXT NOT NULL CHECK (role IN ('platform', 'tenant')),
            tenant_id        TEXT REFERENCES cp_tenants(tenant_id) ON DELETE CASCADE,
            failed_attempts  INTEGER NOT NULL DEFAULT 0,
            locked_until     TIMESTAMPTZ,
            created_at       TIMESTAMPTZ NOT NULL DEFAULT now(),
            CHECK ((role = 'platform' AND tenant_id IS NULL) OR (role = 'tenant' AND tenant_id IS NOT NULL))
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_cp_accounts_email ON cp_accounts (lower(email));

        CREATE TABLE IF NOT EXISTS cp_enrollment_codes (
            code_id     TEXT PRIMARY KEY,
            tenant_id   TEXT NOT NULL REFERENCES cp_tenants(tenant_id) ON DELETE CASCADE,
            code_hash   TEXT NOT NULL UNIQUE,
            label       TEXT,
            created_by  TEXT NOT NULL,
            created_at  TIMESTAMPTZ NOT NULL DEFAULT now(),
            expires_at  TIMESTAMPTZ NOT NULL,
            max_uses    INTEGER NOT NULL DEFAULT 1 CHECK (max_uses > 0),
            uses        INTEGER NOT NULL DEFAULT 0,
            revoked     BOOLEAN NOT NULL DEFAULT false
        );

        CREATE TABLE IF NOT EXISTS cp_devices (
            device_id     TEXT PRIMARY KEY,
            tenant_id     TEXT NOT NULL REFERENCES cp_tenants(tenant_id) ON DELETE CASCADE,
            name          TEXT NOT NULL,
            secret_hash   TEXT NOT NULL,
            status        TEXT NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'revoked')),
            enrolled_via  TEXT REFERENCES cp_enrollment_codes(code_id) ON DELETE SET NULL,
            enrolled_at   TIMESTAMPTZ NOT NULL DEFAULT now(),
            last_seen_at  TIMESTAMPTZ,
            app_version   TEXT,
            os            TEXT,
            revoked_at    TIMESTAMPTZ
        );
        CREATE INDEX IF NOT EXISTS ix_cp_devices_tenant ON cp_devices (tenant_id);

        CREATE TABLE IF NOT EXISTS cp_releases (
            release_id   TEXT PRIMARY KEY,
            version      TEXT NOT NULL UNIQUE,
            file_name    TEXT NOT NULL,
            sha256       TEXT NOT NULL,
            size_bytes   BIGINT NOT NULL,
            notes        TEXT,
            uploaded_by  TEXT,
            uploaded_at  TIMESTAMPTZ NOT NULL DEFAULT now(),
            is_current   BOOLEAN NOT NULL DEFAULT false
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_cp_releases_current ON cp_releases (is_current) WHERE is_current;

        CREATE TABLE IF NOT EXISTS cp_service_credentials (
            credential_id TEXT PRIMARY KEY,
            kind          TEXT NOT NULL CHECK (kind IN ('tenant', 'worker')),
            tenant_id     TEXT REFERENCES cp_tenants(tenant_id) ON DELETE CASCADE,
            name          TEXT NOT NULL,
            secret_hash   TEXT NOT NULL,
            status        TEXT NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'revoked')),
            created_by    TEXT NOT NULL,
            created_at    TIMESTAMPTZ NOT NULL DEFAULT now(),
            last_used_at  TIMESTAMPTZ,
            revoked_at    TIMESTAMPTZ,
            CHECK ((kind = 'tenant' AND tenant_id IS NOT NULL) OR (kind = 'worker' AND tenant_id IS NULL))
        );
        CREATE INDEX IF NOT EXISTS ix_cp_service_credentials_tenant ON cp_service_credentials (tenant_id);
        """;
}
