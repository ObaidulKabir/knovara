using System.Security.Claims;
using Knovara.Api.Middleware;
using Microsoft.AspNetCore.Http;

namespace Knovara.Api.Tests;

public class TenantAuthMiddlewareTests
{
    private static DefaultHttpContext Context(string? header = null, params Claim[] claims)
    {
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        if (header is not null) context.Request.Headers[TenantHeader.Name] = header;
        // An identity with a non-empty authentication type is what makes IsAuthenticated true.
        if (claims.Length > 0) context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
        return context;
    }

    private static (TenantAuthMiddleware Middleware, Func<bool> NextCalled) Build(TenantAuthOptions options)
    {
        var called = false;
        var middleware = new TenantAuthMiddleware(_ => { called = true; return Task.CompletedTask; }, options);
        return (middleware, () => called);
    }

    [Fact]
    public async Task Disabled_PassesHeaderThrough()
    {
        var (middleware, nextCalled) = Build(new TenantAuthOptions { Enabled = false });
        var context = Context(header: "tenant-header");

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled());
        Assert.Equal("tenant-header", context.Request.Headers[TenantHeader.Name]);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task Enabled_SetsHeaderFromTokenClaim()
    {
        var (middleware, nextCalled) = Build(new TenantAuthOptions { Enabled = true });
        var context = Context(claims: new Claim("tid", "tenant-123"));

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled());
        Assert.Equal("tenant-123", context.Request.Headers[TenantHeader.Name]);
    }

    /// <summary>The point of the middleware: a caller cannot reach another tenant by setting the header.</summary>
    [Fact]
    public async Task Enabled_TokenClaimOverwritesSpoofedHeader()
    {
        var (middleware, nextCalled) = Build(new TenantAuthOptions { Enabled = true });
        var context = Context(header: "victim-tenant", claims: new Claim("tid", "attacker-tenant"));

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled());
        Assert.Equal("attacker-tenant", context.Request.Headers[TenantHeader.Name]);
    }

    [Fact]
    public async Task Enabled_RejectsUnauthenticatedRequest()
    {
        var (middleware, nextCalled) = Build(new TenantAuthOptions { Enabled = true });
        var context = Context();

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task Enabled_HeaderAloneCannotAuthenticate()
    {
        var (middleware, nextCalled) = Build(new TenantAuthOptions { Enabled = true });
        var context = Context(header: "tenant-header");

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task Enabled_RejectsTokenWithoutTenantClaim()
    {
        var (middleware, nextCalled) = Build(new TenantAuthOptions { Enabled = true });
        var context = Context(claims: new Claim(ClaimTypes.Name, "someone"));

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task Enabled_UsesConfiguredClaimName()
    {
        var (middleware, _) = Build(new TenantAuthOptions { Enabled = true, TenantClaim = "tenant" });
        var context = Context(claims: new Claim("tenant", "from-custom-claim"));

        await middleware.InvokeAsync(context);

        Assert.Equal("from-custom-claim", context.Request.Headers[TenantHeader.Name]);
    }

    [Fact]
    public async Task NullContext_Throws()
    {
        var (middleware, _) = Build(new TenantAuthOptions());

        await Assert.ThrowsAsync<ArgumentNullException>(() => middleware.InvokeAsync(null!));
    }

    [Theory]
    [InlineData("POST", "/api/resources/r1/version")]
    [InlineData("POST", "/api/resources/r1/nodes")]
    [InlineData("POST", "/api/resources/r1/failure")]
    [InlineData("GET", "/api/resources/r1/content")]
    public async Task Enabled_WorkerRole_AllowsWorkerRoutesWithTenantHeader(string method, string path)
    {
        var (middleware, nextCalled) = Build(new TenantAuthOptions { Enabled = true });
        var context = Context(header: "acme", claims: new Claim("role", "worker"));
        context.Request.Method = method;
        context.Request.Path = path;

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled());
        Assert.Equal("acme", context.Request.Headers[TenantHeader.Name]);
    }

    [Fact]
    public async Task Enabled_WorkerRole_RequiresTenantHeaderOnWorkerRoutes()
    {
        var (middleware, nextCalled) = Build(new TenantAuthOptions { Enabled = true });
        var context = Context(claims: new Claim("role", "worker"));
        context.Request.Method = "POST";
        context.Request.Path = "/api/resources/r1/version";

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("POST", "/api/retrieval/ask")]
    [InlineData("GET", "/api/resources")]
    [InlineData("POST", "/api/resources/upload")]
    [InlineData("DELETE", "/api/resources/r1")]
    public async Task Enabled_WorkerRole_IsForbiddenOnClientRoutes(string method, string path)
    {
        var (middleware, nextCalled) = Build(new TenantAuthOptions { Enabled = true });
        var context = Context(header: "acme", claims: new Claim("role", "worker"));
        context.Request.Method = method;
        context.Request.Path = path;

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("/api/resources/r1/version")]
    [InlineData("/api/resources/r1/nodes")]
    [InlineData("/api/resources/r1/failure")]
    public async Task Enabled_NonWorkerToken_IsForbiddenOnWorkerCallbackRoutes(string path)
    {
        var (middleware, nextCalled) = Build(new TenantAuthOptions { Enabled = true });
        var context = Context(claims: [new Claim("tid", "acme"), new Claim("role", "device")]);
        context.Request.Method = "POST";
        context.Request.Path = path;

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled());
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task Enabled_TenantToken_CanReadOwnContentWithTenantOverwritten()
    {
        var (middleware, nextCalled) = Build(new TenantAuthOptions { Enabled = true });
        var context = Context(header: "other", claims: new Claim("tid", "acme"));
        context.Request.Method = "GET";
        context.Request.Path = "/api/resources/r1/content";

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled());
        Assert.Equal("acme", context.Request.Headers[TenantHeader.Name]);
    }
}
