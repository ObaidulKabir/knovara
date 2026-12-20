namespace Knovara.Common.Device;

/// <summary>Supplies a valid bearer token on demand, refreshing before expiry.</summary>
public interface ITokenProvider
{
    Task<string> GetAccessTokenAsync(CancellationToken ct = default);
}

/// <summary>
/// Shared single-flight refresh loop for short-lived access tokens so concurrent callers share one refresh
/// and tokens are renewed before <see cref="RefreshMargin"/> prior to expiry.
/// </summary>
public abstract class RefreshingTokenProvider<TSession> : ITokenProvider where TSession : class
{
    /// <summary>Refresh this long before expiry so a token never expires mid-request.</summary>
    public static readonly TimeSpan RefreshMargin = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TSession? _current;

    protected RefreshingTokenProvider(TimeProvider? clock, TSession? initial = null)
    {
        _clock = clock ?? TimeProvider.System;
        _current = initial;
    }

    protected TSession? Current => _current;

    protected abstract string GetAccessToken(TSession session);
    protected abstract DateTime GetExpiresAt(TSession session);
    protected abstract Task<TSession> RefreshSessionAsync(CancellationToken ct);

    public async Task<string> GetAccessTokenAsync(CancellationToken ct = default)
    {
        if (IsFresh(_current)) return GetAccessToken(_current!);

        await _gate.WaitAsync(ct);
        try
        {
            // Another caller may have refreshed while this one waited for the gate.
            if (IsFresh(_current)) return GetAccessToken(_current!);

            _current = await RefreshSessionAsync(ct);
            return GetAccessToken(_current);
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool IsFresh(TSession? session)
        => session is not null && GetExpiresAt(session) - RefreshMargin > _clock.GetUtcNow().UtcDateTime;
}

/// <summary>
/// Keeps a valid device access token ready for the API. Tokens are short-lived on purpose (so that revoking a device
/// takes effect quickly), so this refreshes shortly before expiry, and concurrent callers share one refresh.
/// </summary>
public sealed class DeviceTokenProvider(
    ControlPlaneClient client, DeviceIdentity identity, string appVersion, string os, TimeProvider? clock = null, DeviceSession? initial = null)
    : RefreshingTokenProvider<DeviceSession>(clock, initial)
{
    public string TenantId => identity.TenantId;
    public string ApiBaseUrl => Current?.ApiBaseUrl ?? identity.ApiBaseUrl;
    public string ControlPlaneUrl => identity.ControlPlaneUrl;

    /// <summary>The newest installer version the control plane has published, as of the last refresh. Null if none.</summary>
    public string? LatestVersion => Current?.LatestVersion;

    protected override string GetAccessToken(DeviceSession session) => session.AccessToken;
    protected override DateTime GetExpiresAt(DeviceSession session) => session.ExpiresAt;
    protected override Task<DeviceSession> RefreshSessionAsync(CancellationToken ct)
        => client.RefreshAsync(identity, appVersion, os, ct);
}

/// <summary>Keeps a valid service access token ready for the CLI, MCP server, or worker.</summary>
public sealed class ServiceTokenProvider(
    ControlPlaneClient client, ServiceIdentity identity, TimeProvider? clock = null, ServiceTokenSession? initial = null)
    : RefreshingTokenProvider<ServiceTokenSession>(clock, initial)
{
    public string? TenantId => Current?.TenantId;
    public string? ApiBaseUrl => Current?.ApiBaseUrl;
    public string ControlPlaneUrl => identity.ControlPlaneUrl;

    protected override string GetAccessToken(ServiceTokenSession session) => session.AccessToken;
    protected override DateTime GetExpiresAt(ServiceTokenSession session) => session.ExpiresAt;
    protected override Task<ServiceTokenSession> RefreshSessionAsync(CancellationToken ct)
        => client.RefreshServiceTokenAsync(identity, ct);
}

/// <summary>Adds a current access token to every request, refreshing it when needed.</summary>
public sealed class BearerTokenHandler(ITokenProvider tokens) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await tokens.GetAccessTokenAsync(ct));
        return await base.SendAsync(request, ct);
    }
}
