using Knovara.ControlPlane.Data;

namespace Knovara.ControlPlane.Services;

public static class Bootstrap
{
    /// <summary>
    /// Ensures this deployment's single authority domain exists and, when no accounts exist yet, creates
    /// the first deployment operator from configuration (Bootstrap:AdminEmail / Bootstrap:AdminPassword).
    /// Idempotent, so leaving settings in place later does nothing.
    /// </summary>
    public static async Task EnsureDomainAndAdminAsync(
        IControlPlaneStore store, AccountService accounts, AuthorityOptions authority, BootstrapOptions options, ILogger logger)
    {
        if (await store.GetTenantAsync(authority.TenantId) is null)
        {
            await store.CreateTenantAsync(authority.TenantId, authority.DisplayName.Trim(), authority.DeviceLimit);
        }

        if (await store.CountAccountsAsync() > 0) return;

        if (string.IsNullOrWhiteSpace(options.AdminEmail) || string.IsNullOrWhiteSpace(options.AdminPassword))
        {
            logger.LogWarning(
                "No accounts exist, so nobody can sign in. Set Bootstrap__AdminEmail and Bootstrap__AdminPassword "
                + "(at least {Min} characters) and restart to create the first deployment operator.", AccountService.MinPasswordLength);
            return;
        }

        var outcome = await accounts.CreateAsync(options.AdminEmail, options.AdminPassword, Roles.Platform, tenantId: null);
        if (outcome == CreateAccountOutcome.Created)
        {
            logger.LogInformation(
                "Created the first deployment operator {Email} for authority domain '{Domain}'. Remove the Bootstrap settings now.",
                options.AdminEmail, authority.TenantId);
        }
        else
        {
            logger.LogError("Could not create the bootstrap deployment operator: {Outcome}.", outcome);
        }
    }
}
