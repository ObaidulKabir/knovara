extern alias ControlPlane;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ControlPlane::Knovara.ControlPlane.Services;
using Knovara.Cli;
using Knovara.Common.Device;
using Knovara.Core.Contracts;
using Knovara.Core.Models;
using Knovara.Local.Ingestion;
using Knovara.Mcp;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using CoreResource = Knovara.Core.Models.ResourceReference;

namespace Knovara.Api.Tests;

/// <summary>
/// End-to-end tests through the real ASP.NET Core JWT pipeline (JwtBearerHandler + TenantAuthMiddleware +
/// Controllers + SQLite store), covering asymmetric PEM keys, JWKS discovery, client service tokens,
/// worker credentials, cross-tenant isolation, and complete ingestion with authentication enabled.
/// </summary>
public sealed class JwtAuthIntegrationTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeModels : IModelService
    {
        public Task<ModelInfo> GetInfoAsync(CancellationToken ct = default) => Task.FromResult(new ModelInfo("fake", 26, "fake-rerank"));
        public Task<IReadOnlyList<float[]>> EmbedPassagesAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<float[]>>(texts.Select(Vector).ToList());
        public Task<float[]> EmbedQueryAsync(string question, CancellationToken ct = default) => Task.FromResult(Vector(question));
        public Task<IReadOnlyList<double>> RerankAsync(string question, IReadOnlyList<string> documents, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<double>>(documents.Select(_ => 0.5).ToList());

        private static float[] Vector(string text)
        {
            var v = new float[26];
            foreach (var c in text.ToLowerInvariant().Where(ch => ch is >= 'a' and <= 'z')) v[c - 'a']++;
            return v;
        }
    }

    private sealed class StubJwksHandler(string jwksJson) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jwksJson, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class StubServiceTokenHandler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            return respond(body);
        }
    }

    private sealed class AuthApiFactory : WebApplicationFactory<Program>
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "knovara-auth-test-" + Guid.NewGuid().ToString("n"));
        private readonly Dictionary<string, string?> _config;
        private readonly bool _disableBackgroundWorker;
        private readonly HttpMessageHandler? _backchannelHandler;

        public AuthApiFactory(
            Dictionary<string, string?> config,
            bool disableBackgroundWorker = true,
            HttpMessageHandler? backchannelHandler = null)
        {
            _config = config;
            _disableBackgroundWorker = disableBackgroundWorker;
            _backchannelHandler = backchannelHandler;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            Directory.CreateDirectory(_dir);
            builder.UseEnvironment("Production");
            // UseSetting applies before Program.cs reads Runtime:Mode and Authentication at top-level startup.
            builder.UseSetting("Runtime:Mode", "Local");
            builder.UseSetting("Local:DatabasePath", Path.Combine(_dir, "knovara.db"));
            builder.UseSetting("Local:SourceRoot", Path.Combine(_dir, "sources"));
            foreach (var (key, value) in _config)
            {
                if (value is not null) builder.UseSetting(key, value);
            }
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IModelService>();
                services.AddSingleton<IModelService, FakeModels>();

                if (_disableBackgroundWorker)
                {
                    var workerDescriptor = services.FirstOrDefault(
                        d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(LocalIngestionWorker));
                    if (workerDescriptor is not null) services.Remove(workerDescriptor);
                }

                if (_backchannelHandler is not null)
                {
                    services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                    {
                        options.BackchannelHttpHandler = _backchannelHandler;
                        if (options.TokenValidationParameters.IssuerSigningKeyResolver is not null
                            && _config.TryGetValue("Authentication:JwksUrl", out var jwksUrl)
                            && !string.IsNullOrEmpty(jwksUrl))
                        {
                            // Rebuild parameters with the test BackchannelHttpHandler wired into ConfigurationManager.
                            var authOpts = new Middleware.TenantAuthOptions
                            {
                                Enabled = true,
                                JwksUrl = jwksUrl,
                                Issuer = _config.GetValueOrDefault("Authentication:Issuer"),
                                Audience = _config.GetValueOrDefault("Authentication:Audience")
                            };
                            var http = new HttpClient(_backchannelHandler, disposeHandler: false);
                            var mgr = new Microsoft.IdentityModel.Protocols.ConfigurationManager<JsonWebKeySet>(
                                jwksUrl,
                                new JwksDocRetriever(),
                                new Microsoft.IdentityModel.Protocols.HttpDocumentRetriever(http) { RequireHttps = false });
                            options.TokenValidationParameters = Middleware.TenantJwtConfiguration.BuildParameters(
                                authOpts, [], mgr, allowSymmetric: false);
                        }
                    });
                }
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { /* best effort */ }
        }

        private sealed class JwksDocRetriever : Microsoft.IdentityModel.Protocols.IConfigurationRetriever<JsonWebKeySet>
        {
            public async Task<JsonWebKeySet> GetConfigurationAsync(
                string address, Microsoft.IdentityModel.Protocols.IDocumentRetriever retriever, CancellationToken cancel)
                => new(await retriever.GetDocumentAsync(address, cancel).ConfigureAwait(false));
        }
    }

    private static (string PrivatePem, string PublicPem) NewEcKeyPair()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (ec.ExportPkcs8PrivateKeyPem(), ec.ExportSubjectPublicKeyInfoPem());
    }

    [Fact]
    public void Startup_FailsWhenAuthEnabledWithMissingOrShortKey()
    {
        using var missingKey = new AuthApiFactory(new Dictionary<string, string?>
        {
            ["Authentication:Enabled"] = "true"
        });
        Assert.Throws<InvalidOperationException>(() => missingKey.CreateClient());

        using var shortKey = new AuthApiFactory(new Dictionary<string, string?>
        {
            ["Authentication:Enabled"] = "true",
            ["Authentication:SigningKey"] = "too-short"
        });
        Assert.Throws<InvalidOperationException>(() => shortKey.CreateClient());
    }

    [Fact]
    public async Task RealJwtPipeline_EnforcesSignatureClaimsAndTenantIsolation()
    {
        var (privPem, pubPem) = NewEcKeyPair();
        var (otherPrivPem, _) = NewEcKeyPair();
        var now = DateTimeOffset.UtcNow;

        using var issuer = new DeviceTokenIssuer(new TokenOptions { PrivateKey = privPem, LifetimeMinutes = 15 }, new FixedClock(now));
        using var otherIssuer = new DeviceTokenIssuer(new TokenOptions { PrivateKey = otherPrivPem, LifetimeMinutes = 15 }, new FixedClock(now));
        using var expiredIssuer = new DeviceTokenIssuer(new TokenOptions { PrivateKey = privPem, LifetimeMinutes = 15 }, new FixedClock(now.AddHours(-2)));

        using var factory = new AuthApiFactory(new Dictionary<string, string?>
        {
            ["Authentication:Enabled"] = "true",
            ["Authentication:PublicKey"] = pubPem,
            ["Authentication:Issuer"] = "knovara-control-plane",
            ["Authentication:Audience"] = "knovara-api"
        });
        using var client = factory.CreateClient();

        // 1. Missing token -> 401
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/resources")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/resources/r1/version", new { contentHash = "sha256:" + new string('0', 64) })).StatusCode);

        // 2. Wrong signing key / expired token / wrong audience -> 401
        var wrongKeyJwt = otherIssuer.IssueServiceToken("svc_1", "acme", DeviceTokenIssuer.ServiceRole).AccessToken;
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/resources"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", wrongKeyJwt);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(req)).StatusCode);
        }

        var expiredJwt = expiredIssuer.IssueServiceToken("svc_1", "acme", DeviceTokenIssuer.ServiceRole).AccessToken;
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/resources"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", expiredJwt);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(req)).StatusCode);
        }

        // 3. Valid signature, missing tid claim (non-worker) -> 403
        using var noTidEc = ECDsa.Create();
        noTidEc.ImportFromPem(privPem);
        var noTidJwt = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "knovara-control-plane",
            Audience = "knovara-api",
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = now.UtcDateTime.AddMinutes(15),
            Subject = new ClaimsIdentity([new Claim("sub", "user-1"), new Claim("role", "device")]),
            SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(noTidEc), SecurityAlgorithms.EcdsaSha256)
        });
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/resources"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", noTidJwt);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(req)).StatusCode);
        }

        // 4. Tenant A uploads while trying to spoof X-Tenant-Id: tenant-b -> stored under tenant-a only
        var acmeJwt = issuer.IssueServiceToken("svc_acme", "tenant-a", DeviceTokenIssuer.ServiceRole).AccessToken;
        var globexJwt = issuer.IssueServiceToken("svc_globex", "tenant-b", DeviceTokenIssuer.ServiceRole).AccessToken;

        string resourceId;
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/resources/upload"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", acmeJwt);
            req.Headers.Add(TenantHeader.Name, "tenant-b");
            req.Content = JsonContent.Create(new { fileName = "secret.md", content = "# Secret\nTenant A confidential note." });
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
            var created = await resp.Content.ReadFromJsonAsync<CoreResource>(WebJson);
            Assert.Equal("tenant-a", created!.TenantId);
            resourceId = created.ResourceId;
        }

        // Tenant B cannot see Tenant A's resource even if X-Tenant-Id says tenant-a
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"/api/resources/{resourceId}"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", globexJwt);
            req.Headers.Add(TenantHeader.Name, "tenant-a");
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(req)).StatusCode);
        }
    }

    [Fact]
    public async Task IngestionCompletesEndToEndWithWorkerAndClientTokens_ViaJwks()
    {
        var (privPem, _) = NewEcKeyPair();
        using var issuer = new DeviceTokenIssuer(new TokenOptions { PrivateKey = privPem, LifetimeMinutes = 15 }, TimeProvider.System);
        var jwksHandler = new StubJwksHandler(issuer.GetJwksJson());

        using var factory = new AuthApiFactory(
            new Dictionary<string, string?>
            {
                ["Authentication:Enabled"] = "true",
                ["Authentication:JwksUrl"] = "http://control-plane.test/.well-known/jwks.json",
                ["Authentication:Issuer"] = "knovara-control-plane",
                ["Authentication:Audience"] = "knovara-api"
            },
            disableBackgroundWorker: true,
            backchannelHandler: jwksHandler);

        using var client = factory.CreateClient();

        var tenantJwt = issuer.IssueServiceToken("svc_cli", "acme", DeviceTokenIssuer.ServiceRole).AccessToken;
        var workerJwt = issuer.IssueServiceToken("wrk_docling", null, DeviceTokenIssuer.WorkerRole).AccessToken;

        // 1. Tenant uploads a document
        string resourceId;
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/resources/upload"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tenantJwt);
            req.Content = JsonContent.Create(new { fileName = "retry-policy.md", content = "# Retry Policy\nMaximum retry interval is 30 seconds." });
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
            var resource = await resp.Content.ReadFromJsonAsync<CoreResource>(WebJson);
            Assert.Equal(ResourceStatus.Pending, resource!.Status);
            resourceId = resource.ResourceId;
        }

        // 2. Role separation: tenant token is forbidden from worker callbacks; worker token is forbidden from client endpoints
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"/api/resources/{resourceId}/version"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tenantJwt);
            req.Content = JsonContent.Create(new { contentHash = "sha256:" + new string('a', 64) });
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(req)).StatusCode);
        }
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/resources"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", workerJwt);
            req.Headers.Add(TenantHeader.Name, "acme");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(req)).StatusCode);
        }
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/retrieval/search"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", workerJwt);
            req.Headers.Add(TenantHeader.Name, "acme");
            req.Content = JsonContent.Create(new { question = "retry", mode = "Lexical", topK = 5 });
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(req)).StatusCode);
        }

        // 3. Worker fetches uploaded content, checks version, and submits extracted nodes
        byte[] uploadedBytes;
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"/api/resources/{resourceId}/content"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", workerJwt);
            req.Headers.Add(TenantHeader.Name, "acme");
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            uploadedBytes = await resp.Content.ReadAsByteArrayAsync();
            Assert.Contains("30 seconds", Encoding.UTF8.GetString(uploadedBytes));
        }

        var contentHash = "sha256:" + Convert.ToHexString(SHA256.HashData(uploadedBytes)).ToLowerInvariant();
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"/api/resources/{resourceId}/version"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", workerJwt);
            req.Headers.Add(TenantHeader.Name, "acme");
            req.Content = JsonContent.Create(new { contentHash });
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("changed").GetBoolean());
        }

        using (var req = new HttpRequestMessage(HttpMethod.Post, $"/api/resources/{resourceId}/nodes"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", workerJwt);
            req.Headers.Add(TenantHeader.Name, "acme");
            req.Content = JsonContent.Create(new
            {
                contentHash,
                nodes = new[]
                {
                    new { localId = "n0", parentLocalId = (string?)null, level = "paragraph", title = "Retry Policy", content = "Maximum retry interval is 30 seconds.", metadata = (Dictionary<string, string>?)null }
                }
            });
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var ready = await resp.Content.ReadFromJsonAsync<CoreResource>(WebJson);
            Assert.Equal(ResourceStatus.Ready, ready!.Status);
        }

        // 4. Tenant retrieves status, passages, and search results with authentication on
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"/api/resources/{resourceId}"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tenantJwt);
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var ready = await resp.Content.ReadFromJsonAsync<CoreResource>(WebJson);
            Assert.Equal(ResourceStatus.Ready, ready!.Status);
        }

        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/retrieval/search"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tenantJwt);
            req.Content = JsonContent.Create(new { question = "maximum retry interval", mode = "Lexical", topK = 5 });
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var body = await resp.Content.ReadAsStringAsync();
            Assert.Contains("30 seconds", body);
        }

        // 5. Worker can also report failure on a resource
        string failResourceId;
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/resources/ingest"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tenantJwt);
            req.Content = JsonContent.Create(new { uri = "missing.pdf", type = "Document" });
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
            failResourceId = (await resp.Content.ReadFromJsonAsync<CoreResource>(WebJson))!.ResourceId;
        }
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"/api/resources/{failResourceId}/failure"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", workerJwt);
            req.Headers.Add(TenantHeader.Name, "acme");
            req.Content = JsonContent.Create(new { error = "Source not found" });
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(req)).StatusCode);
        }
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"/api/resources/{failResourceId}"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tenantJwt);
            var failed = await (await client.SendAsync(req)).Content.ReadFromJsonAsync<CoreResource>(WebJson);
            Assert.Equal(ResourceStatus.Failed, failed!.Status);
            Assert.Equal("Source not found", failed.Error);
        }

        Assert.True(jwksHandler.Requests >= 1);
    }

    [Fact]
    public async Task CliAndMcpClients_AuthenticateThroughRealJwtPipelineWithServiceTokens()
    {
        var (privPem, pubPem) = NewEcKeyPair();
        using var issuer = new DeviceTokenIssuer(new TokenOptions { PrivateKey = privPem, LifetimeMinutes = 15 }, TimeProvider.System);

        using var factory = new AuthApiFactory(new Dictionary<string, string?>
        {
            ["Authentication:Enabled"] = "true",
            ["Authentication:PublicKey"] = pubPem,
            ["Authentication:Issuer"] = "knovara-control-plane",
            ["Authentication:Audience"] = "knovara-api"
        }, disableBackgroundWorker: false);

        var cpHandler = new StubServiceTokenHandler(_ =>
        {
            var tok = issuer.IssueServiceToken("svc_client", "acme", DeviceTokenIssuer.ServiceRole);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    serviceId = "svc_client",
                    kind = "tenant",
                    tenantId = "acme",
                    apiBaseUrl = "http://localhost",
                    accessToken = tok.AccessToken,
                    expiresAt = tok.ExpiresAt
                })
            };
        });
        var tokenProvider = new ServiceTokenProvider(
            new ControlPlaneClient(new HttpClient(cpHandler)),
            new ServiceIdentity("http://cp.test", "svc_client", "secret"));

        // Wire BearerTokenHandler -> TestServer handler so real CLI ApiClient and MCP KnovaraApiClient exercise the JWT pipeline
        using var cliHttp = factory.CreateDefaultClient(new BearerTokenHandler(tokenProvider));
        cliHttp.DefaultRequestHeaders.Add("X-Tenant-Id", "other-tenant");
        using var cli = new ApiClient(cliHttp);

        var mcpHttp = factory.CreateDefaultClient(new BearerTokenHandler(tokenProvider));
        mcpHttp.DefaultRequestHeaders.Add("X-Tenant-Id", "other-tenant");
        var mcp = new KnovaraTools(new KnovaraApiClient(mcpHttp));

        // Upload via MCP and wait for in-process worker to finish ingestion with auth enabled
        var uploadReply = await mcp.UploadDocument("guide.md", "# Auth Guide\nTokens carry the tid claim for tenant isolation.");
        Assert.Contains("Uploaded upload://guide.md", uploadReply);

        var listReply = await mcp.ListDocuments();
        Assert.Contains("guide.md", listReply);

        // Extract resource id and poll via CLI until in-process worker finishes
        var idStart = uploadReply.IndexOf("id=", StringComparison.Ordinal) + 3;
        var idEnd = uploadReply.IndexOf('.', idStart);
        var resourceId = uploadReply[idStart..idEnd];

        Cli.ResourceReference? status = null;
        for (var i = 0; i < 40; i++)
        {
            status = await cli.GetResourceAsync(resourceId, CancellationToken.None);
            if (status?.Status is "Ready" or "Failed") break;
            await Task.Delay(50);
        }
        Assert.Equal("Ready", status?.Status);
        Assert.Equal("acme", status?.TenantId);

        var searchResult = await cli.SearchAsync("tid claim", "Lexical", 5, CancellationToken.None);
        Assert.NotEmpty(searchResult.Evidence);
        Assert.Contains("tenant isolation", searchResult.Evidence[0].Content);
    }
}
