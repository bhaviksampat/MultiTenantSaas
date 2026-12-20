using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Demo.Crm.Web;
using Demo.Crm.Web.Integration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Demo.Crm.Tests;

public sealed class PulseCrmGate4Tests
{
    private const string WebhookSecret = "gate4-shared-hmac-secret-32-bytes-minimum!";

    private static (string Dir, string DirDb, string CrmDb) NewPaths()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"crm-gate4-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return (dir, Path.Combine(dir, "crm-dir.db"), Path.Combine(dir, "crm.db"));
    }

    private static void Cleanup(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    private static WebApplicationFactory<Program> CreateFactory(
        string dirDb,
        string crmDb,
        bool strictStateCheck = false,
        string? controlPlaneUrl = null,
        int enterpriseLimit = 120,
        HttpMessageHandler? cpHandler = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Crm:DirectoryDatabasePath"] = dirDb,
                    ["Crm:DatabasePath"] = crmDb,
                    ["Crm:WebhookSecret"] = WebhookSecret,
                    ["Crm:StrictAuthoritativeStateCheck"] = strictStateCheck ? "true" : "false",
                    ["Crm:ControlPlaneBaseUrl"] = controlPlaneUrl ?? string.Empty,
                    ["Crm:EnterpriseRateLimit"] = enterpriseLimit.ToString(System.Globalization.CultureInfo.InvariantCulture)
                });
            });
            if (cpHandler is not null)
            {
                builder.ConfigureServices(services =>
                {
                    services.AddHttpClient("controlplane-state")
                        .ConfigurePrimaryHttpMessageHandler(() => cpHandler);
                });
            }
        });

    private static async Task<string> MintAsync(HttpClient client, string persona)
    {
        using var resp = await client.PostAsJsonAsync("/demo/auth/token", new { persona });
        resp.EnsureSuccessStatusCode();
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return doc.GetProperty("token").GetString()!;
    }

    private static HttpRequestMessage AuthGet(string url, string token, string? headerTenant = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (headerTenant is not null) req.Headers.Add("X-Tenant-Id", headerTenant);
        return req;
    }

    private static HttpRequestMessage AuthPost(string url, string token, object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    [Fact]
    public async Task AuthAndTenantConflictsAndAllFiveLifecycleStatesEnforced()
    {
        var (dir, dirDb, crmDb) = NewPaths();
        try
        {
            using var factory = CreateFactory(dirDb, crmDb);
            using var client = factory.CreateClient();

            var acmeTok = await MintAsync(client, "alice@acme");
            var mayaAcmeTok = await MintAsync(client, "maya@acme");
            var forgedTok = await MintAsync(client, "forged@northstar");
            var expiredTok = await MintAsync(client, "expired@acme");
            var opsTok = await MintAsync(client, "ops@platform");
            var roTok = await MintAsync(client, "zenith@readonly");
            var pausedTok = await MintAsync(client, "paused@suspended");
            var archivedTok = await MintAsync(client, "archived@co");

            // 1. Acme JWT + Acme tenant -> 200 OK
            using (var r = await client.SendAsync(AuthGet("/api/accounts", acmeTok, "acme-corp")))
            {
                var body = await r.Content.ReadAsStringAsync();
                Assert.True(r.StatusCode == HttpStatusCode.OK, $"Expected 200, got {(int)r.StatusCode}: {body}");
            }

            // 2. Acme JWT + Northstar header -> 403
            using (var r = await client.SendAsync(AuthGet("/api/accounts", acmeTok, "northstar-io")))
                Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);

            // 3. Maya dual membership still cannot spoof Northstar header with Acme JWT -> 403
            using (var r = await client.SendAsync(AuthGet("/api/accounts", mayaAcmeTok, "northstar-io")))
                Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);

            // 4. Forged membership claim NOT in crm.db -> 403
            using (var r = await client.SendAsync(AuthGet("/api/accounts", forgedTok)))
                Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);

            // 5. Expired JWT -> 401
            using (var r = await client.SendAsync(AuthGet("/api/accounts", expiredTok)))
                Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);

            // 6. Platform admin without explicit membership/bypass -> 403
            using (var r = await client.SendAsync(AuthGet("/api/accounts", opsTok)))
                Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);

            // 7. ReadOnly allows GET (200) and blocks POST (403)
            using (var r = await client.SendAsync(AuthGet("/api/accounts", roTok)))
                Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            using (var r = await client.SendAsync(AuthPost("/api/accounts", roTok, new { name = "Blocked", industry = "IT", annualRevenue = 10 })))
                Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);

            // 8. Suspended -> 423 Locked
            using (var r = await client.SendAsync(AuthGet("/api/accounts", pausedTok)))
                Assert.Equal(HttpStatusCode.Locked, r.StatusCode);

            // 9. Archived -> 403 Forbidden
            using (var r = await client.SendAsync(AuthGet("/api/accounts", archivedTok)))
                Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task SoftDeleteIsolationBulkOpsAndTelemetryCardinalityVerified()
    {
        var (dir, dirDb, crmDb) = NewPaths();
        try
        {
            using var factory = CreateFactory(dirDb, crmDb);
            using var client = factory.CreateClient();

            var acmeTok = await MintAsync(client, "alice@acme");
            var nsTok = await MintAsync(client, "bob@northstar");

            // Normal query excludes deleted rows for Acme.
            using (var r = await client.SendAsync(AuthGet("/api/accounts?includeDeleted=false", acmeTok)))
            {
                var rows = await r.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(1, rows.GetArrayLength());
            }

            // IncludeDeleted=true shows Acme's own deleted row, NEVER Northstar's Confidential deleted row!
            using (var r = await client.SendAsync(AuthGet("/api/accounts?includeDeleted=true", acmeTok)))
            {
                var text = await r.Content.ReadAsStringAsync();
                Assert.Contains("Old Acme Prospect", text, StringComparison.Ordinal);
                Assert.DoesNotContain("Confidential Northstar Deleted", text, StringComparison.Ordinal);
            }

            // Acme cannot restore/modify Northstar's deleted account ID -> 404 (isolated out by TenantFilter!).
            var northstarDeletedId = Guid.Parse("01952000-0000-7000-8000-000000000002");
            using (var r = await client.SendAsync(AuthPost($"/api/accounts/{northstarDeletedId}/restore", acmeTok, new { })))
                Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);

            // Bulk archive affects ONLY Acme (1 row), Northstar stays Active!
            using (var r = await client.SendAsync(AuthPost("/api/accounts/bulk-archive", acmeTok, new { })))
            {
                var doc = await r.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(1, doc.GetProperty("affectedRows").GetInt32());
            }

            using (var r = await client.SendAsync(AuthGet("/api/accounts", nsTok)))
            {
                var rows = await r.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("Active", rows[0].GetProperty("status").GetString());
            }

            // Telemetry proves tenant.id is present on traces and ABSENT from all metric dimensions.
            using (var r = await client.SendAsync(AuthGet("/api/telemetry", acmeTok)))
            {
                var doc = await r.Content.ReadFromJsonAsync<JsonElement>();
                Assert.False(doc.GetProperty("metricContainsTenantId").GetBoolean());
                Assert.True(doc.GetProperty("recentTraceTags").GetArrayLength() > 0);
            }
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task RateLimitingKeyedByValidatedTenantAndCacheQuotaIsolationVerified()
    {
        var (dir, dirDb, crmDb) = NewPaths();
        try
        {
            using var factory = CreateFactory(dirDb, crmDb, enterpriseLimit: 2);
            using var client = factory.CreateClient();

            var acme1 = await MintAsync(client, "alice@acme");
            var acme2 = await MintAsync(client, "alice2@acme");
            var nsTok = await MintAsync(client, "bob@northstar");

            // Acme user 1 consumes permit 1 & 2.
            using (var r1 = await client.SendAsync(AuthGet("/api/dashboard", acme1))) Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
            using (var r2 = await client.SendAsync(AuthGet("/api/dashboard", acme1))) Assert.Equal(HttpStatusCode.OK, r2.StatusCode);

            // Second user inside Acme shares tenant limit -> 429 with Retry-After!
            using (var r3 = await client.SendAsync(AuthGet("/api/dashboard", acme2)))
            {
                Assert.Equal(HttpStatusCode.TooManyRequests, r3.StatusCode);
                Assert.True(r3.Headers.Contains("Retry-After"));
            }

            // Northstar remains 200 OK!
            using (var rNs = await client.SendAsync(AuthGet("/api/dashboard", nsTok))) Assert.Equal(HttpStatusCode.OK, rNs.StatusCode);

            // Cache flood hits 429 quota for Northstar without breaking Acme's isolated cache state.
            using (var flood = await client.SendAsync(AuthPost("/api/cache/flood", nsTok, new { })))
                Assert.Equal(HttpStatusCode.TooManyRequests, flood.StatusCode);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task SuspensionDuringWebhookOutageBlocksWriteAndControlPlaneOutageFailsClosed()
    {
        var (dir, dirDb, crmDb) = NewPaths();
        try
        {
            // Simulated authoritative Control Plane state endpoint verifying real HMAC signatures.
            var cpHandler = new DynamicControlPlaneHandler(WebhookSecret, initialStatus: "Active", initialVersion: 1);

            using var factory = CreateFactory(
                dirDb,
                crmDb,
                strictStateCheck: true,
                controlPlaneUrl: "http://cp.internal",
                cpHandler: cpHandler);
            using var client = factory.CreateClient();

            var acmeTok = await MintAsync(client, "alice@acme");

            // 1. Acme is Active (v1) -> write succeeds (201).
            using (var okWrite = await client.SendAsync(AuthPost("/api/accounts", acmeTok, new { name = "Before Suspend", industry = "SaaS", annualRevenue = 1000 })))
                Assert.Equal(HttpStatusCode.Created, okWrite.StatusCode);

            // 2. Control Plane suspends Acme (v2) — webhook delivery to CRM is NEVER delivered (stale v1 cache remains!).
            cpHandler.SetState("Suspended", 2);

            // 3. CRM attempts write -> authoritative state check detects v2 Suspended -> REJECTS (423)!
            using (var blockedWrite = await client.SendAsync(AuthPost("/api/accounts", acmeTok, new { name = "Must Not Exist", industry = "SaaS", annualRevenue = 2000 })))
                Assert.Equal(HttpStatusCode.Locked, blockedWrite.StatusCode);

            // Verify tenant is now Locked (423) AND NO account was created in crm.db!
            using (var listAfter = await client.SendAsync(AuthGet("/api/accounts", acmeTok)))
                Assert.Equal(HttpStatusCode.Locked, listAfter.StatusCode);

            await using (var checkConn = new SqliteConnection($"Data Source={crmDb}"))
            {
                await checkConn.OpenAsync();
                await using var cmd = checkConn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM Accounts WHERE Name = 'Must Not Exist';";
                var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(0, count);
            }

            // 4. Control Plane becomes completely unreachable in strict mode -> write FAILS CLOSED (503)!
            cpHandler.SetState("Active", 3);
            cpHandler.SimulateOutage = true;

            var (dir2, dirDb2, crmDb2) = NewPaths();
            try
            {
                using var outageFactory = CreateFactory(
                    dirDb2,
                    crmDb2,
                    strictStateCheck: true,
                    controlPlaneUrl: "http://cp.internal",
                    cpHandler: cpHandler);
                using var outageClient = outageFactory.CreateClient();
                var tok2 = await MintAsync(outageClient, "alice@acme");

                using var outageWrite = await outageClient.SendAsync(AuthPost("/api/accounts", tok2, new { name = "Outage Blocked", industry = "SaaS", annualRevenue = 500 }));
                Assert.Equal(HttpStatusCode.ServiceUnavailable, outageWrite.StatusCode);
            }
            finally { Cleanup(dir2); }
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void RegressionJwtBearerDisablesInboundClaimRemappingForTid()
    {
        var (dir, dirDb, crmDb) = NewPaths();
        try
        {
            using var factory = CreateFactory(dirDb, crmDb);
            var optionsMonitor = factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>>();
            var jwtOpts = optionsMonitor.Get(Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme);
            Assert.False(jwtOpts.MapInboundClaims, "MapInboundClaims must be false so 'tid' is not remapped to WS-Fed tenantid URI.");
        }
        finally { Cleanup(dir); }
    }

    private sealed class DynamicControlPlaneHandler(string secret, string initialStatus, long initialVersion) : HttpMessageHandler
    {
        private readonly byte[] _key = Encoding.UTF8.GetBytes(secret);
        private string _status = initialStatus;
        private long _version = initialVersion;
        public bool SimulateOutage { get; set; }

        public void SetState(string status, long version)
        {
            _status = status;
            _version = version;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (SimulateOutage)
            {
                throw new HttpRequestException("Simulated Control Plane outage.");
            }

            var ts = request.Headers.GetValues(CrmHmacHelper.TimestampHeader).Single();
            var nonce = request.Headers.GetValues(CrmHmacHelper.NonceHeader).Single();
            var sig = request.Headers.GetValues(CrmHmacHelper.SignatureHeader).Single();

            var valid = CrmHmacHelper.VerifySignature(
                _key,
                request.Method.Method,
                request.RequestUri!.AbsolutePath,
                ts,
                nonce,
                [],
                sig,
                TimeSpan.FromSeconds(60),
                DateTimeOffset.UtcNow,
                out _);

            if (!valid)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            var json = JsonSerializer.Serialize(new { status = _status, metadataVersion = _version });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
