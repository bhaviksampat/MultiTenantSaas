using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiTenantSaas.Abstractions.Auditing;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.AspNetCore;
using MultiTenantSaas.AspNetCore.Endpoints;
using MultiTenantSaas.AspNetCore.Resolution;
using MultiTenantSaas.Core.Primitives;

namespace MultiTenantSaas.IntegrationTests;

public sealed class AspNetCorePipelineTests
{
    private static readonly UuidV7TenantIdGenerator IdGen = new();

    private static TenantMetadata CreateTenant(string slug, TenantStatus status = TenantStatus.Active, string tier = "starter") =>
        new(
            IdGen.NewId(),
            TenantSlug.Parse(slug, CultureInfo.InvariantCulture),
            slug,
            status,
            IsolationMode.SharedDatabase,
            tier,
            1,
            new TenantStorageDescriptor(IsolationMode.SharedDatabase),
            DateTimeOffset.UtcNow);

    private static async Task<(IHost Host, HttpClient Client, InMemoryTenantStore Store, RecordingAuditSink Audit)> BuildHostAsync(
        int? starterRateLimit = null)
    {
        var store = new InMemoryTenantStore();
        var audit = new RecordingAuditSink();
        var apiKeys = new InMemoryApiKeyResolver();

        var host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder.UseTestServer();
                webBuilder.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddSingleton<ITenantStore>(store);
                    services.AddSingleton(apiKeys);
                    services.AddSingleton<IApiKeyTenantResolver>(apiKeys);
                    services.AddSingleton(audit);

                    services.AddAuthentication(TestAuthHandler.SchemeName)
                        .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
                    services.AddAuthorization();

                    var builder = services.AddMultiTenantSaas()
                        .WithAuditSink<RecordingAuditSink>()
                        .WithResolution(r => r
                            .FromJwtClaim("tid")
                            .FromApiKey<InMemoryApiKeyResolver>()
                            .FromHeader("X-Tenant-Id")
                            .FromSubdomain("saas.test"));

                    if (starterRateLimit.HasValue)
                    {
                        builder.WithTenantRateLimiting(rl =>
                        {
                            rl.TierPermitLimits["starter"] = starterRateLimit.Value;
                            rl.TenantWindow = TimeSpan.FromMinutes(1);
                            rl.PerUserPermitLimit = 1000;
                            rl.PerEndpointPermitLimit = 1000;
                        });
                    }

                    // Override singleton registration with our observable test instance.
                    services.AddSingleton<ITenantAuditSink>(audit);
                });
                webBuilder.Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();       // Step 1: Authenticate first
                    app.UseMultiTenantSaas();      // Steps 2-8
                    if (starterRateLimit.HasValue)
                    {
                        app.UseRateLimiter();
                    }

                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapGet("/health", (ITenantContextAccessor accessor) =>
                            Results.Ok(new { status = "ok", hasTenant = accessor.Current is not null }))
                            .AsGlobalEndpoint();

                        endpoints.MapGet("/public/info", (ITenantContextAccessor accessor) =>
                            Results.Ok(new { tenant = accessor.Required.TenantSlug.Value }))
                            .AllowHintTenantResolution();

                        endpoints.MapPost("/public/info", (ITenantContextAccessor accessor) =>
                            Results.Ok(new { tenant = accessor.Required.TenantSlug.Value }))
                            .AllowHintTenantResolution();

                        endpoints.MapGet("/api/invoices", (ITenantContextAccessor accessor) =>
                            Results.Ok(new
                            {
                                tenantId = accessor.Required.TenantId.ToString(),
                                slug = accessor.Required.TenantSlug.Value,
                                correlationId = accessor.Required.CorrelationId
                            }));

                        endpoints.MapPost("/api/invoices", (ITenantContextAccessor accessor) =>
                            Results.Ok(new { createdFor = accessor.Required.TenantId.ToString() }));
                    });
                });
            })
            .StartAsync();

        return (host, host.GetTestClient(), store, audit);
    }

    [Fact]
    public async Task MissingTenant_FailsClosed_With400ProblemDetails()
    {
        var (host, client, _, _) = await BuildHostAsync();
        using var _ = host;

        using var response = await client.GetAsync("/api/invoices");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("tenant.missing", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task GlobalEndpoint_SkipsResolution_AndHasNullTenantContext()
    {
        var (host, client, _, _) = await BuildHostAsync();
        using var _ = host;

        using var response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.GetProperty("hasTenant").GetBoolean());
    }

    [Fact]
    public async Task ValidJwtAndMatchingHint_Succeeds_AndSetsCorrelationHeader()
    {
        var (host, client, store, _) = await BuildHostAsync();
        using var _ = host;

        var tenantA = CreateTenant("tenant-a");
        store.Seed(tenantA);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/invoices");
        request.Headers.Add(TestAuthHandler.UserHeader, "user-1");
        request.Headers.Add(TestAuthHandler.TenantClaimHeader, tenantA.TenantId.ToString());
        request.Headers.Add("X-Tenant-Id", tenantA.TenantSlug.Value);
        request.Headers.Add("X-Correlation-Id", "corr-123");

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("corr-123", response.Headers.GetValues("X-Correlation-Id").Single());

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(tenantA.TenantId.ToString(), body.GetProperty("tenantId").GetString());
    }

    [Fact]
    public async Task SpoofedHeader_ContradictingJwt_Returns403_AndWritesAuditEvent()
    {
        var (host, client, store, audit) = await BuildHostAsync();
        using var _ = host;

        var tenantA = CreateTenant("tenant-a");
        var tenantB = CreateTenant("tenant-b");
        store.Seed(tenantA);
        store.Seed(tenantB);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/invoices");
        request.Headers.Add(TestAuthHandler.UserHeader, "user-1");
        request.Headers.Add(TestAuthHandler.TenantClaimHeader, tenantA.TenantId.ToString());
        request.Headers.Add("X-Tenant-Id", tenantB.TenantSlug.Value);

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("tenant.identity_conflict", body.GetProperty("code").GetString());
        Assert.Contains(audit.Events, e => e.EventType == "tenant.identity_conflict");
    }

    [Fact]
    public async Task ConflictingAuthoritativeSources_JwtVsApiKey_Returns403_AndAudits()
    {
        var (host, client, store, audit) = await BuildHostAsync();
        using var _ = host;

        var tenantA = CreateTenant("tenant-a");
        var tenantB = CreateTenant("tenant-b");
        store.Seed(tenantA);
        store.Seed(tenantB);

        var apiKeys = host.Services.GetRequiredService<InMemoryApiKeyResolver>();
        apiKeys.Register("key-for-b", tenantB.TenantId);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/invoices");
        request.Headers.Add(TestAuthHandler.UserHeader, "user-1");
        request.Headers.Add(TestAuthHandler.TenantClaimHeader, tenantA.TenantId.ToString());
        request.Headers.Add("X-Api-Key", "key-for-b");

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("tenant.authoritative_conflict", body.GetProperty("code").GetString());
        Assert.Contains(audit.Events, e => e.EventType == "tenant.identity_conflict");
    }

    [Fact]
    public async Task AuthenticatedRequest_WithHintOnly_FailsClosedWith403()
    {
        var (host, client, store, _) = await BuildHostAsync();
        using var _ = host;

        var tenantA = CreateTenant("tenant-a");
        store.Seed(tenantA);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/invoices");
        request.Headers.Add(TestAuthHandler.UserHeader, "user-1");
        request.Headers.Add("X-Tenant-Id", tenantA.TenantSlug.Value);

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("tenant.authoritative_required", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task PublicHintEndpoint_AllowsGet_AndBlocksPost()
    {
        var (host, client, store, _) = await BuildHostAsync();
        using var _ = host;

        var tenantA = CreateTenant("tenant-a");
        store.Seed(tenantA);

        using var getReq = new HttpRequestMessage(HttpMethod.Get, "/public/info");
        getReq.Headers.Host = "tenant-a.saas.test";
        using var getResp = await client.SendAsync(getReq);
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);

        using var postReq = new HttpRequestMessage(HttpMethod.Post, "/public/info");
        postReq.Headers.Host = "tenant-a.saas.test";
        using var postResp = await client.SendAsync(postReq);
        Assert.Equal(HttpStatusCode.Forbidden, postResp.StatusCode);
    }

    [Fact]
    public async Task SuspendedTenant_Returns423_AndReadOnlyTenant_AllowsGetButBlocksPost()
    {
        var (host, client, store, _) = await BuildHostAsync();
        using var _ = host;

        var suspended = CreateTenant("suspended-co", TenantStatus.Suspended);
        var readOnly = CreateTenant("readonly-co", TenantStatus.ReadOnly);
        store.Seed(suspended);
        store.Seed(readOnly);

        using var suspReq = new HttpRequestMessage(HttpMethod.Get, "/api/invoices");
        suspReq.Headers.Add(TestAuthHandler.UserHeader, "user-1");
        suspReq.Headers.Add(TestAuthHandler.TenantClaimHeader, suspended.TenantId.ToString());
        using var suspResp = await client.SendAsync(suspReq);
        Assert.Equal(HttpStatusCode.Locked, suspResp.StatusCode);

        using var roGet = new HttpRequestMessage(HttpMethod.Get, "/api/invoices");
        roGet.Headers.Add(TestAuthHandler.UserHeader, "user-1");
        roGet.Headers.Add(TestAuthHandler.TenantClaimHeader, readOnly.TenantId.ToString());
        using var roGetResp = await client.SendAsync(roGet);
        Assert.Equal(HttpStatusCode.OK, roGetResp.StatusCode);

        using var roPost = new HttpRequestMessage(HttpMethod.Post, "/api/invoices");
        roPost.Headers.Add(TestAuthHandler.UserHeader, "user-1");
        roPost.Headers.Add(TestAuthHandler.TenantClaimHeader, readOnly.TenantId.ToString());
        using var roPostResp = await client.SendAsync(roPost);
        Assert.Equal(HttpStatusCode.Forbidden, roPostResp.StatusCode);
        var body = await roPostResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("tenant.read_only", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task UnknownTenant_Returns404()
    {
        var (host, client, _, _) = await BuildHostAsync();
        using var _ = host;

        var unknownId = IdGen.NewId();
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/invoices");
        req.Headers.Add(TestAuthHandler.UserHeader, "user-1");
        req.Headers.Add(TestAuthHandler.TenantClaimHeader, unknownId.ToString());

        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task MalformedHintHeader_FailsClosed_EvenWithValidJwt()
    {
        var (host, client, store, audit) = await BuildHostAsync();
        using var _ = host;

        var tenantA = CreateTenant("tenant-a");
        store.Seed(tenantA);

        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/invoices");
        req.Headers.Add(TestAuthHandler.UserHeader, "user-1");
        req.Headers.Add(TestAuthHandler.TenantClaimHeader, tenantA.TenantId.ToString());
        req.Headers.Add("X-Tenant-Id", "admin"); // reserved slug -> malformed

        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains(audit.Events, e => e.EventType == "tenant.resolution_invalid");
    }

    [Fact]
    public async Task MultiTenantUser_CannotSpoofOtherOwnedTenant_WithMismatchedHeader()
    {
        var (host, client, store, _) = await BuildHostAsync();
        using var _ = host;

        var tenantA = CreateTenant("tenant-a");
        var tenantB = CreateTenant("tenant-b");
        store.Seed(tenantA);
        store.Seed(tenantB);

        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/invoices");
        req.Headers.Add(TestAuthHandler.UserHeader, "user-multi");
        req.Headers.Add(TestAuthHandler.TenantClaimHeader, tenantA.TenantId.ToString());
        req.Headers.Add(TestAuthHandler.MembershipsHeader, $"{tenantA.TenantId},{tenantB.TenantId}");
        req.Headers.Add("X-Tenant-Id", tenantB.TenantSlug.Value);

        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("tenant.identity_conflict", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task LayeredRateLimiter_ThrottlesNoisyTenant_WithoutBlockingOtherTenant()
    {
        var (host, client, store, _) = await BuildHostAsync(starterRateLimit: 2);
        using var _ = host;

        var noisy = CreateTenant("noisy-co", tier: "starter");
        var quiet = CreateTenant("quiet-co", tier: "starter");
        store.Seed(noisy);
        store.Seed(quiet);

        for (var i = 0; i < 2; i++)
        {
            using var okReq = new HttpRequestMessage(HttpMethod.Get, "/api/invoices");
            okReq.Headers.Add(TestAuthHandler.UserHeader, "user-1");
            okReq.Headers.Add(TestAuthHandler.TenantClaimHeader, noisy.TenantId.ToString());
            using var okResp = await client.SendAsync(okReq);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        }

        using var blockedReq = new HttpRequestMessage(HttpMethod.Get, "/api/invoices");
        blockedReq.Headers.Add(TestAuthHandler.UserHeader, "user-1");
        blockedReq.Headers.Add(TestAuthHandler.TenantClaimHeader, noisy.TenantId.ToString());
        using var blockedResp = await client.SendAsync(blockedReq);
        Assert.Equal(HttpStatusCode.TooManyRequests, blockedResp.StatusCode);
        var body = await blockedResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("tenant.rate_limit_exceeded", body.GetProperty("code").GetString());

        // Quiet tenant is completely unaffected.
        using var quietReq = new HttpRequestMessage(HttpMethod.Get, "/api/invoices");
        quietReq.Headers.Add(TestAuthHandler.UserHeader, "user-2");
        quietReq.Headers.Add(TestAuthHandler.TenantClaimHeader, quiet.TenantId.ToString());
        using var quietResp = await client.SendAsync(quietReq);
        Assert.Equal(HttpStatusCode.OK, quietResp.StatusCode);
    }

    private sealed class InMemoryTenantStore : ITenantStore
    {
        private readonly ConcurrentDictionary<TenantId, TenantMetadata> _byId = new();
        private readonly ConcurrentDictionary<TenantSlug, TenantMetadata> _bySlug = new();

        public void Seed(TenantMetadata metadata)
        {
            _byId[metadata.TenantId] = metadata;
            _bySlug[metadata.TenantSlug] = metadata;
        }

        public ValueTask<TenantMetadata?> FindByIdAsync(TenantId tenantId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_byId.TryGetValue(tenantId, out var m) ? m : null);

        public ValueTask<TenantMetadata?> FindBySlugAsync(TenantSlug slug, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_bySlug.TryGetValue(slug, out var m) ? m : null);

        public ValueTask<IReadOnlyList<TenantId>> ListActiveIdsAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<TenantId>>(
                _byId.Values.Where(v => v.Status == TenantStatus.Active).Select(v => v.TenantId).ToList());
    }

    private sealed class InMemoryApiKeyResolver : IApiKeyTenantResolver
    {
        private readonly ConcurrentDictionary<string, TenantId> _keys = new(StringComparer.Ordinal);

        public void Register(string apiKey, TenantId tenantId) => _keys[apiKey] = tenantId;

        public ValueTask<TenantId?> ResolveTenantByApiKeyAsync(string apiKey, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<TenantId?>(_keys.TryGetValue(apiKey, out var id) ? id : null);
    }

    private sealed class RecordingAuditSink : ITenantAuditSink
    {
        public ConcurrentQueue<TenantAuditEvent> Events { get; } = new();

        public ValueTask WriteAsync(TenantAuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            Events.Enqueue(auditEvent);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "TestAuth";
        public const string UserHeader = "X-Test-User";
        public const string TenantClaimHeader = "X-Test-Tid";
        public const string MembershipsHeader = "X-Test-Memberships";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(UserHeader, out var userValues) || string.IsNullOrWhiteSpace(userValues[0]))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new List<Claim> { new("sub", userValues[0]!) };
            if (Request.Headers.TryGetValue(TenantClaimHeader, out var tidValues) && !string.IsNullOrWhiteSpace(tidValues[0]))
            {
                claims.Add(new Claim("tid", tidValues[0]!));
            }

            if (Request.Headers.TryGetValue(MembershipsHeader, out var memberships) && !string.IsNullOrWhiteSpace(memberships[0]))
            {
                foreach (var m in memberships[0]!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    claims.Add(new Claim("tenant_memberships", m));
                }
            }

            var identity = new ClaimsIdentity(claims, SchemeName);
            var principal = new ClaimsPrincipal(identity);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
        }
    }
}
