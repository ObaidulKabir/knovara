using Knovara.Common.Device;
using Knovara.Common.Runtime;
using Knovara.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Knovara MCP server (stdio). Configuration comes from environment variables so that MCP clients can set
// it in their server config without putting a tenant or token on a command line:
//   KNOVARA_TENANT_ID         (optional) default "local" (the local runtime is single-user); a team/SaaS server
//                                        needs a real tenant
//   KNOVARA_API_URL           (optional) default http://127.0.0.1:5299
//   KNOVARA_JWT               (optional) bearer token, when the API has Authentication:Enabled
//   KNOVARA_CONTROL_PLANE_URL (optional) control plane URL for automatic service-token refresh
//   KNOVARA_SERVICE_ID        (optional) service credential id (with KNOVARA_SERVICE_SECRET)
//   KNOVARA_SERVICE_SECRET    (optional) service credential secret
var tenant = Environment.GetEnvironmentVariable("KNOVARA_TENANT_ID") is { Length: > 0 } configuredTenant ? configuredTenant : "local";
var apiUrl = Environment.GetEnvironmentVariable("KNOVARA_API_URL") is { Length: > 0 } url ? url : "http://127.0.0.1:5299";
var jwt = Environment.GetEnvironmentVariable("KNOVARA_JWT");
var cpUrl = Environment.GetEnvironmentVariable("KNOVARA_CONTROL_PLANE_URL");
var serviceId = Environment.GetEnvironmentVariable("KNOVARA_SERVICE_ID");
var serviceSecret = Environment.GetEnvironmentVariable("KNOVARA_SERVICE_SECRET");

// No-op against a remote KNOVARA_API_URL; against the default loopback address, starts the installed
// runtime if it is not already running, so "Add to Claude" works right after installing.
await LocalRuntimeLauncher.EnsureRunningAsync(apiUrl, warn: msg => Console.Error.WriteLine($"knovara-mcp: {msg}"));

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

if (string.IsNullOrWhiteSpace(jwt)
    && !string.IsNullOrWhiteSpace(cpUrl)
    && !string.IsNullOrWhiteSpace(serviceId)
    && !string.IsNullOrWhiteSpace(serviceSecret))
{
    var tokens = new ServiceTokenProvider(new ControlPlaneClient(new HttpClient()), new ServiceIdentity(cpUrl, serviceId, serviceSecret));
    builder.Services.AddSingleton(new KnovaraApiClient(KnovaraApiClient.CreateHttpClient(apiUrl, tenant, tokens)));
}
else
{
    builder.Services.AddSingleton(new KnovaraApiClient(KnovaraApiClient.CreateHttpClient(apiUrl, tenant, jwt)));
}
builder.Services
    .AddMcpServer(o => o.ServerInfo = new() { Name = "knovara", Version = "1.0.0" })
    .WithStdioServerTransport()
    .WithTools<KnovaraTools>();

await builder.Build().RunAsync();
return 0;
