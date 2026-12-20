using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiTenantSaas.Abstractions.Auditing;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.ControlPlane;
using MultiTenantSaas.Core;
using MultiTenantSaas.Core.Primitives;
using MultiTenantSaas.EntityFrameworkCore;

namespace MultiTenantSaas.IsolationTests;

public sealed class RemainingAcceptanceCriteriaTests
{
    private static readonly UuidV7TenantIdGenerator IdGen = new();

    [Fact]
    public void ControlledModelCacheKeyFactory_EnforcesBoundedSchemaCardinality()
    {
        var factory = new ControlledTenantModelCacheKeyFactory(new TenantModelCacheOptions
        {
            MaxDistinctSchemaModels = 2
        });

        var accessor = new ServiceCollection().AddMultiTenantSaasCore().BuildServiceProvider()
            .GetRequiredService<ITenantContextAccessor>();

        var opts = new DbContextOptions<SchemaTestDbContext>();
        using var ctx1 = new SchemaTestDbContext(opts, accessor, "t_one");
        using var ctx2 = new SchemaTestDbContext(opts, accessor, "t_two");
        using var ctx3 = new SchemaTestDbContext(opts, accessor, "t_three");

        _ = factory.Create(ctx1, designTime: false);
        _ = factory.Create(ctx2, designTime: false);
        Assert.Equal(2, factory.TrackedSchemaModelCount);

        // Repeat existing schema stays within bound.
        _ = factory.Create(ctx1, designTime: false);

        // Exceeding cardinality limit throws deterministically (no unbounded growth).
        Assert.Throws<InvalidOperationException>(() => factory.Create(ctx3, designTime: false));
    }

    [Fact]
    public async Task DatabasePerTenantLifecycle_BoundsCache_SupportsSecretRotation_AndIdleEviction()
    {
        var t1 = IdGen.NewId();
        var t2 = IdGen.NewId();
        var t3 = IdGen.NewId();

        var secrets = new RotatingSecretProvider();
        secrets.SetSecret("secret-1", "Server=db1;v=1");
        secrets.SetSecret("secret-2", "Server=db2;v=1");
        secrets.SetSecret("secret-3", "Server=db3;v=1");

        var storage = new MapStorageProvider(new Dictionary<TenantId, TenantStorageDescriptor>
        {
            [t1] = new(IsolationMode.DatabasePerTenant, SecretReference: "secret-1"),
            [t2] = new(IsolationMode.DatabasePerTenant, SecretReference: "secret-2"),
            [t3] = new(IsolationMode.DatabasePerTenant, SecretReference: "secret-3")
        });

        var manager = new TenantConnectionLifecycleManager(storage, secrets, maxCachedTenants: 2);

        Assert.Equal("Server=db1;v=1", await manager.ResolveConnectionStringAsync(t1));
        Assert.Equal("Server=db2;v=1", await manager.ResolveConnectionStringAsync(t2));
        Assert.Equal(2, manager.CachedTenantCount);

        // Adding 3rd tenant evicts oldest so cache stays bounded at 2.
        Assert.Equal("Server=db3;v=1", await manager.ResolveConnectionStringAsync(t3));
        Assert.Equal(2, manager.CachedTenantCount);

        // Secret rotation + explicit invalidation returns rotated connection string.
        secrets.SetSecret("secret-3", "Server=db3;v=2");
        manager.InvalidateConnection(t3);
        Assert.Equal("Server=db3;v=2", await manager.ResolveConnectionStringAsync(t3));

        // EvictIdle with zero window clears remaining entries.
        var evicted = manager.EvictIdle(TimeSpan.Zero);
        Assert.Equal(2, evicted);
        Assert.Equal(0, manager.CachedTenantCount);
    }

    [Fact]
    public async Task TenantMigrationRunner_IsolatesSingleTenantFailure()
    {
        var t1 = IdGen.NewId();
        var t2 = IdGen.NewId();
        var t3 = IdGen.NewId();

        var report = await TenantMigrationRunner.RunAsync(
            [t1, t2, t3],
            (id, _) => id == t2 ? Task.FromException(new IOException("DB locked")) : Task.CompletedTask,
            maxDegreeOfParallelism: 2);

        Assert.Equal(2, report.Succeeded);
        Assert.Single(report.Failures);
        Assert.True(report.Failures.ContainsKey(t2));
    }

    [Fact]
    public async Task ControlPlane_BlocksDataPlaneIdentity_AndAllowsAdminProvisioningAndBypass()
    {
        var auditEvents = new List<TenantAuditEvent>();
        using var host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder.UseTestServer();
                webBuilder.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddAuthentication(ControlPlaneTestAuth.SchemeName)
                        .AddScheme<AuthenticationSchemeOptions, ControlPlaneTestAuth>(ControlPlaneTestAuth.SchemeName, _ => { });
                    services.AddAuthorization();
                    services.AddMultiTenantSaasCore();
                    services.AddSingleton<ITenantAuditSink>(new ListAuditSink(auditEvents));
                    services.AddMultiTenantControlPlane(opts => opts.RequiredAdminRole = "control-plane-admin");
                });
                webBuilder.Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints => endpoints.MapTenantControlPlane("/platform"));
                });
            })
            .StartAsync();

        var client = host.GetTestClient();
        var payload = new ProvisionTenantRequest("acme-cp", "Acme CP", IsolationMode.SharedDatabase, "enterprise", "cp-idem-1");

        // 1. Data Plane caller ("member" role) MUST be rejected with 403 Forbidden.
        using var deniedReq = new HttpRequestMessage(HttpMethod.Post, "/platform/tenants")
        {
            Content = JsonContent.Create(payload)
        };
        deniedReq.Headers.Add(ControlPlaneTestAuth.RoleHeader, "data-plane-member");
        using var deniedResp = await client.SendAsync(deniedReq);
        Assert.Equal(HttpStatusCode.Forbidden, deniedResp.StatusCode);

        // 2. Isolated Control Plane admin role succeeds and emits hash-chained audit record.
        using var adminReq = new HttpRequestMessage(HttpMethod.Post, "/platform/tenants")
        {
            Content = JsonContent.Create(payload)
        };
        adminReq.Headers.Add(ControlPlaneTestAuth.RoleHeader, "control-plane-admin");
        using var adminResp = await client.SendAsync(adminReq);
        Assert.Equal(HttpStatusCode.Created, adminResp.StatusCode);

        // 3. Audited break-glass bypass grant via Control Plane endpoint.
        using var bypassReq = new HttpRequestMessage(HttpMethod.Post, "/platform/bypass")
        {
            Content = JsonContent.Create(new RequestBypassPayload("Incident #777", 15))
        };
        bypassReq.Headers.Add(ControlPlaneTestAuth.RoleHeader, "control-plane-admin");
        using var bypassResp = await client.SendAsync(bypassReq);
        Assert.Equal(HttpStatusCode.OK, bypassResp.StatusCode);

        Assert.Contains(auditEvents, e => e.EventType == "controlplane.tenant.provisioned");
        Assert.Contains(auditEvents, e => e.EventType == "tenant.bypass.granted");
    }

    private sealed class SchemaTestDbContext(
        DbContextOptions<SchemaTestDbContext> options,
        ITenantContextAccessor accessor,
        string schema) : MultiTenantDbContextBase(options, accessor)
    {
        public override string? CurrentSchema => schema;
    }

    private sealed class RotatingSecretProvider : ITenantSecretProvider
    {
        private readonly Dictionary<string, string> _secrets = new(StringComparer.Ordinal);
        public void SetSecret(string key, string value) => _secrets[key] = value;
        public ValueTask<string> GetSecretAsync(string secretReference, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_secrets[secretReference]);
    }

    private sealed class MapStorageProvider(IReadOnlyDictionary<TenantId, TenantStorageDescriptor> map) : ITenantStorageProvider
    {
        public ValueTask<TenantStorageDescriptor> GetStorageDescriptorAsync(TenantId tenantId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(map[tenantId]);
    }

    private sealed class ListAuditSink(List<TenantAuditEvent> items) : ITenantAuditSink
    {
        public ValueTask WriteAsync(TenantAuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            items.Add(auditEvent);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ControlPlaneTestAuth(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "ControlPlaneTestAuth";
        public const string RoleHeader = "X-Test-Role";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(RoleHeader, out var roleValues) || string.IsNullOrWhiteSpace(roleValues[0]))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new[]
            {
                new Claim(ClaimTypes.Name, "cp-operator"),
                new Claim(ClaimTypes.Role, roleValues[0]!)
            };
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
        }
    }
}
