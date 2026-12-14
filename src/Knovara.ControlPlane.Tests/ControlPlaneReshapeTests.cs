using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Knovara.ControlPlane.Data;
using Knovara.ControlPlane.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace Knovara.ControlPlane.Tests;

/// <summary>
/// End-to-end HTTP tests proving the reshaped control plane operates as a single customer authority domain
/// (keeping enrollment and installer hosting while preventing cross-domain administration).
/// </summary>
public sealed class ControlPlaneReshapeTests
{
    private const string SigningKey = "0123456789abcdef0123456789abcdef-test-key";

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string HeaderAccount = "X-Test-Account";
        public const string HeaderEmail = "X-Test-Email";
        public const string HeaderRole = "X-Test-Role";
        public const string HeaderTenant = "X-Test-Tenant";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(HeaderRole, out var role) || string.IsNullOrWhiteSpace(role))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new List<Claim>
            {
                new(Principal.AccountClaim, Request.Headers[HeaderAccount].FirstOrDefault() ?? "acc-1"),
                new(ClaimTypes.Email, Request.Headers[HeaderEmail].FirstOrDefault() ?? "ops@acme.test"),
                new(ClaimTypes.Role, role.ToString())
            };
            var tenant = Request.Headers[HeaderTenant].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(tenant)) claims.Add(new Claim(Principal.TenantClaim, tenant));

            var identity = new ClaimsIdentity(claims, Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    private sealed class ReshapeFactory : WebApplicationFactory<Program>
    {
        private readonly string _releaseDir = Path.Combine(Path.GetTempPath(), "knovara-cp-reshape-" + Guid.NewGuid().ToString("n"));
        private readonly string _tenantId;
        private readonly string _displayName;
        public Mock<IControlPlaneStore> Store { get; } = new();

        public ReshapeFactory(string tenantId = "acme", string displayName = "Acme Corp")
        {
            _tenantId = tenantId;
            _displayName = displayName;
            Directory.CreateDirectory(_releaseDir);

            Store.Setup(s => s.MigrateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            Store.Setup(s => s.GetTenantAsync(tenantId, It.IsAny<CancellationToken>()))
                 .ReturnsAsync(new Tenant(tenantId, displayName, 25, DateTime.UtcNow, 1));
            Store.Setup(s => s.CountAccountsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);
            Store.Setup(s => s.ListDevicesAsync(tenantId, It.IsAny<CancellationToken>())).ReturnsAsync([]);
            Store.Setup(s => s.ListCodesAsync(tenantId, It.IsAny<CancellationToken>())).ReturnsAsync([]);
            Store.Setup(s => s.ListReleasesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
            Store.Setup(s => s.ListAccountsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:Postgres", "Host=localhost;Database=unused;Username=u;Password=p");
            builder.UseSetting("Tokens:SigningKey", SigningKey);
            builder.UseSetting("Authority:TenantId", _tenantId);
            builder.UseSetting("Authority:DisplayName", _displayName);
            builder.UseSetting("Releases:Directory", _releaseDir);

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IControlPlaneStore>();
                services.AddSingleton(Store.Object);

                services.AddAuthentication(options =>
                    {
                        options.DefaultAuthenticateScheme = "Test";
                        options.DefaultChallengeScheme = "Test";
                        options.DefaultForbidScheme = "Test";
                    })
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { });
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try { if (Directory.Exists(_releaseDir)) Directory.Delete(_releaseDir, true); } catch { /* best effort */ }
        }
    }

    private static HttpClient AsOperator(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderRole, Roles.Platform);
        client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderEmail, "ops@acme.test");
        return client;
    }

    private static HttpClient AsAdmin(WebApplicationFactory<Program> factory, string tenantId)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderRole, Roles.Tenant);
        client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderTenant, tenantId);
        client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderEmail, $"admin@{tenantId}.test");
        return client;
    }

    [Fact]
    public void Startup_RejectsInvalidAuthorityTenantId()
    {
        using var factory = new ReshapeFactory(tenantId: "Bad Id!");
        Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
    }

    [Fact]
    public async Task OperatorDashboard_IsSingleAuthorityDomain_WithNoMultiTenantTenantsPage()
    {
        using var factory = new ReshapeFactory("acme", "Acme Corp");
        using var client = AsOperator(factory);

        // No vendor-wide /Tenants console exists
        var tenantsResp = await client.GetAsync("/Tenants");
        Assert.Equal(HttpStatusCode.NotFound, tenantsResp.StatusCode);

        // Overview shows this single customer domain, not a multi-tenant operator table
        var overviewHtml = await (await client.GetAsync("/")).Content.ReadAsStringAsync();
        Assert.Contains("Acme Corp", overviewHtml);
        Assert.Contains("acme", overviewHtml);
        Assert.Contains("/Domain", overviewHtml);
        Assert.DoesNotContain("/Tenants", overviewHtml);
        Assert.DoesNotContain("Every tenant on this deployment", overviewHtml);
        factory.Store.Verify(s => s.ListTenantsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Operator_CannotAdministerAnotherCustomersDomain_ViaQueryOrForm()
    {
        using var factory = new ReshapeFactory("acme", "Acme Corp");
        using var client = AsOperator(factory);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/Devices?tenant=globex")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/Codes?tenant=globex")).StatusCode);

        // Extract anti-forgery token from valid /Devices and /Codes pages for POST tests
        var devicesHtml = await (await client.GetAsync("/Devices")).Content.ReadAsStringAsync();
        var token = ExtractAntiforgeryToken(devicesHtml);

        var revokeResp = await client.PostAsync("/Devices?handler=Revoke", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["tenant"] = "globex",
            ["deviceId"] = "dev-1"
        }));
        Assert.Equal(HttpStatusCode.NotFound, revokeResp.StatusCode);
        factory.Store.Verify(s => s.SetDeviceStatusAsync("globex", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        var codesHtml = await (await client.GetAsync("/Codes")).Content.ReadAsStringAsync();
        var codesToken = ExtractAntiforgeryToken(codesHtml);
        var createCodeResp = await client.PostAsync("/Codes?handler=Create", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = codesToken,
            ["tenant"] = "globex",
            ["label"] = "hijack"
        }));
        Assert.Equal(HttpStatusCode.NotFound, createCodeResp.StatusCode);
        factory.Store.Verify(s => s.CreateCodeAsync(
            It.IsAny<string>(), "globex", It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AccountFromAnotherDomain_CannotAccessThisDeployment()
    {
        using var factory = new ReshapeFactory("acme", "Acme Corp");
        using var foreignAdmin = AsAdmin(factory, "globex");

        Assert.Equal(HttpStatusCode.NotFound, (await foreignAdmin.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await foreignAdmin.GetAsync("/Devices")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await foreignAdmin.GetAsync("/Codes")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await foreignAdmin.GetAsync("/Domain")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await foreignAdmin.GetAsync("/download/rel-1")).StatusCode);
    }

    [Fact]
    public async Task DomainPage_PinsAdminsToOwnDomain_AndHidesOtherDomainAccounts()
    {
        using var factory = new ReshapeFactory("acme", "Acme Corp");
        factory.Store.Setup(s => s.ListAccountsAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Account("a1", "ops@acme.test", "h", Roles.Platform, null, 0, null),
                new Account("a2", "admin@acme.test", "h", Roles.Tenant, "acme", 0, null),
                new Account("a3", "stranger@globex.test", "h", Roles.Tenant, "globex", 0, null)
            ]);
        factory.Store.Setup(s => s.CreateAccountAsync(
                It.IsAny<string>(), "newadmin@acme.test", It.IsAny<string>(), Roles.Tenant, "acme", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        using var client = AsOperator(factory);
        var html = await (await client.GetAsync("/Domain")).Content.ReadAsStringAsync();
        Assert.Contains("ops@acme.test", html);
        Assert.Contains("admin@acme.test", html);
        Assert.DoesNotContain("stranger@globex.test", html);

        var token = ExtractAntiforgeryToken(html);
        var postResp = await client.PostAsync("/Domain?handler=CreateAdmin", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["tenantId"] = "globex",
            ["email"] = "newadmin@acme.test",
            ["password"] = "correct-horse-battery"
        }));
        Assert.Equal(HttpStatusCode.Redirect, postResp.StatusCode);

        // Must pin Roles.Tenant creation to "acme", ignoring any supplied tenantId="globex"
        factory.Store.Verify(s => s.CreateAccountAsync(
            It.IsAny<string>(), "newadmin@acme.test", It.IsAny<string>(), Roles.Tenant, "acme", It.IsAny<CancellationToken>()), Times.Once);
        factory.Store.Verify(s => s.CreateAccountAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), "globex", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnrollmentAndInstallerHosting_RemainFunctionalWithinAuthorityDomain()
    {
        using var factory = new ReshapeFactory("acme", "Acme Corp");
        var release = new Release("rel-1", "1.2.3", "Knovara-1.2.3.exe", new string('a', 64), 1024, null, "ops@acme.test", DateTime.UtcNow, true);
        factory.Store.Setup(s => s.GetCurrentReleaseAsync(It.IsAny<CancellationToken>())).ReturnsAsync(release);
        factory.Store.Setup(s => s.EnrollDeviceAsync(
                It.IsAny<string>(), It.IsAny<string>(), "Sam PC", It.IsAny<string>(), "Windows", "1.2.3",
                It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnrollResult(EnrollOutcome.Enrolled, "acme"));

        using var client = factory.CreateClient();
        var latestResp = await client.GetAsync("/api/releases/latest");
        Assert.Equal(HttpStatusCode.OK, latestResp.StatusCode);
        Assert.Contains("1.2.3", await latestResp.Content.ReadAsStringAsync());

        var enrollResp = await client.PostAsJsonAsync("/api/enroll", new
        {
            code = "KNV-7QH2-M9XD-4TRK",
            deviceName = "Sam PC",
            appVersion = "1.2.3",
            os = "Windows"
        });
        Assert.Equal(HttpStatusCode.OK, enrollResp.StatusCode);
        Assert.Contains("acme", await enrollResp.Content.ReadAsStringAsync());
    }

    private static string ExtractAntiforgeryToken(string html)
    {
        var match = Regex.Match(html, @"name=""__RequestVerificationToken""[^>]*value=""([^""]+)""");
        Assert.True(match.Success, "Could not locate anti-forgery token in page HTML.");
        return match.Groups[1].Value;
    }
}
