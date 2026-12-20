using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Demo.Inventory.Web.Data;
using Demo.Inventory.Web.Integration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Demo.Inventory.Tests;

public sealed class StockFlowGate5Tests
{
    private const string WebhookSecret = "gate5-shared-hmac-secret-32-bytes-minimum!";

    private static (string Dir, string PlatDb, string InvDb) NewPaths()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"inv-gate5-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return (dir, Path.Combine(dir, "inv-plat.db"), Path.Combine(dir, "inv.db"));
    }

    private static void Cleanup(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    private static WebApplicationFactory<Program> CreateFactory(
        string platDb,
        string invDb,
        bool strictStateCheck = false,
        HttpMessageHandler? cpHandler = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Inventory:PlatformDatabasePath"] = platDb,
                    ["Inventory:DatabasePath"] = invDb,
                    ["Inventory:WebhookSecret"] = WebhookSecret,
                    ["Inventory:StrictAuthoritativeStateCheck"] = strictStateCheck ? "true" : "false",
                    ["Inventory:ControlPlaneBaseUrl"] = strictStateCheck ? "http://cp.internal" : string.Empty
                });
            });
            if (cpHandler is not null)
            {
                builder.ConfigureServices(s =>
                    s.AddHttpClient("controlplane-state").ConfigurePrimaryHttpMessageHandler(() => cpHandler));
            }
        });

    private static async Task<string> MintAsync(HttpClient client, string persona)
    {
        using var r = await client.PostAsJsonAsync("/demo/auth/token", new { persona });
        r.EnsureSuccessStatusCode();
        var doc = await r.Content.ReadFromJsonAsync<JsonElement>();
        return doc.GetProperty("token").GetString()!;
    }

    private static HttpRequestMessage AuthGet(string url, string token)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    private static HttpRequestMessage AuthPost(string url, string token, object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    [Fact]
    public async Task BulkRestockAndBulkDeleteRespectTenantAndLifecycleRestrictions()
    {
        var (dir, platDb, invDb) = NewPaths();
        try
        {
            using var factory = CreateFactory(platDb, invDb);
            using var client = factory.CreateClient();

            var acmeTok = await MintAsync(client, "alice@acme");
            var nsTok = await MintAsync(client, "bob@northstar");
            var roTok = await MintAsync(client, "zenith@readonly");
            var suspTok = await MintAsync(client, "paused@suspended");
            var archTok = await MintAsync(client, "archived@co");

            // Bulk delete empty touches ONLY Acme (1 SKU: ACME-EMPTY); NS-EMPTY stays!
            using (var del = await client.SendAsync(AuthPost("/api/products/bulk-delete-empty", acmeTok, new { })))
            {
                Assert.Equal(HttpStatusCode.OK, del.StatusCode);
                var doc = await del.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(1, doc.GetProperty("affectedRows").GetInt32());
            }

            // Bulk restock (+10) touches ONLY Acme's remaining 1 SKU (20 -> 30).
            using (var rst = await client.SendAsync(AuthPost("/api/products/bulk-restock", acmeTok, new { delta = 10 })))
            {
                Assert.Equal(HttpStatusCode.OK, rst.StatusCode);
                var doc = await rst.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(1, doc.GetProperty("affectedRows").GetInt32());
            }

            using (var acmeProds = await client.SendAsync(AuthGet("/api/products", acmeTok)))
            {
                var rows = await acmeProds.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(1, rows.GetArrayLength());
                Assert.Equal(30, rows[0].GetProperty("quantity").GetInt32());
            }

            // Northstar untouched (still 2 SKUs including NS-EMPTY, NS-200 still qty 5).
            using (var nsProds = await client.SendAsync(AuthGet("/api/products", nsTok)))
            {
                var rows = await nsProds.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(2, rows.GetArrayLength());
                Assert.Equal(5, rows[0].GetProperty("quantity").GetInt32());
            }

            // ReadOnly (403), Suspended (423), Archived (403) blocked!
            using (var r1 = await client.SendAsync(AuthPost("/api/products/bulk-restock", roTok, new { delta = 5 })))
                Assert.Equal(HttpStatusCode.Forbidden, r1.StatusCode);
            using (var r2 = await client.SendAsync(AuthPost("/api/products/bulk-restock", suspTok, new { delta = 5 })))
                Assert.Equal(HttpStatusCode.Locked, r2.StatusCode);
            using (var r3 = await client.SendAsync(AuthPost("/api/products/bulk-restock", archTok, new { delta = 5 })))
                Assert.Equal(HttpStatusCode.Forbidden, r3.StatusCode);

            // Audit log records successful bulk ops.
            using (var audit = await client.SendAsync(AuthGet("/api/audit", acmeTok)))
            {
                var txt = await audit.Content.ReadAsStringAsync();
                Assert.Contains("inventory.products.bulk_restock", txt, StringComparison.Ordinal);
                Assert.Contains("inventory.products.bulk_delete_empty", txt, StringComparison.Ordinal);
            }
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task DurableJobsSurviveRestartAndDeduplicateConcurrentIdempotencyKeys()
    {
        var (dir, platDb, invDb) = NewPaths();
        try
        {
            const string key = "idem-restart-job-01";

            // 1. Enqueue durable job on Host 1, then simulate full restart!
            using (var factory1 = CreateFactory(platDb, invDb))
            {
                using var c1 = factory1.CreateClient();
                var acmeTok = await MintAsync(c1, "alice@acme");
                using var enq = await c1.SendAsync(AuthPost("/api/jobs/restock", acmeTok, new { sku = "ACME-100", delta = 15, idempotencyKey = key }));
                Assert.Equal(HttpStatusCode.Created, enq.StatusCode);
            }

            // 2. Host 2 restarts against exact same DBs, replays SAME idempotency key concurrently!
            using (var factory2 = CreateFactory(platDb, invDb))
            {
                using var c2 = factory2.CreateClient();
                var acmeTok = await MintAsync(c2, "alice@acme");

                var replayResponses = await Task.WhenAll(
                    c2.SendAsync(AuthPost("/api/jobs/restock", acmeTok, new { sku = "ACME-100", delta = 15, idempotencyKey = key })),
                    c2.SendAsync(AuthPost("/api/jobs/restock", acmeTok, new { sku = "ACME-100", delta = 15, idempotencyKey = key })),
                    c2.SendAsync(AuthPost("/api/jobs/restock", acmeTok, new { sku = "ACME-100", delta = 15, idempotencyKey = key })));

                foreach (var r in replayResponses)
                {
                    var doc = await r.Content.ReadFromJsonAsync<JsonElement>();
                    Assert.True(doc.GetProperty("skippedDuplicate").GetBoolean());
                    Assert.Equal("SkippedDuplicate", doc.GetProperty("outcome").GetString());
                }

                // Process pending jobs -> EXACTLY ONE execution (ACME-100 goes 20 -> 35, never 50/65/80!).
                using (var proc = await c2.SendAsync(AuthPost("/api/jobs/process-pending", acmeTok, new { })))
                    Assert.Equal(HttpStatusCode.OK, proc.StatusCode);

                using (var prods = await c2.SendAsync(AuthGet("/api/products", acmeTok)))
                {
                    var rows = await prods.Content.ReadFromJsonAsync<JsonElement>();
                    var acme100 = rows.EnumerateArray().Single(p => p.GetProperty("sku").GetString() == "ACME-100");
                    Assert.Equal(35, acme100.GetProperty("quantity").GetInt32());
                }
            }
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task QueuedJobRevalidatesAuthoritativeStateAndRejectsSuspendedTenantAfterWebhookOutage()
    {
        var (dir, platDb, invDb) = NewPaths();
        try
        {
            var cp = new StubControlPlaneHandler(WebhookSecret);
            using var factory = CreateFactory(platDb, invDb, strictStateCheck: true, cpHandler: cp);
            using var client = factory.CreateClient();
            var acmeTok = await MintAsync(client, "alice@acme");

            // 1. Enqueue while Acme is Active (v1).
            using (var enq = await client.SendAsync(AuthPost("/api/jobs/restock", acmeTok, new { sku = "ACME-100", delta = 99, idempotencyKey = "suspend-midflight-1" })))
                Assert.Equal(HttpStatusCode.Created, enq.StatusCode);

            // 2. Suspend Acme in Control Plane (v2) — webhook delivery disabled (local cache stays stale Active v1!).
            cp.SetOverride(Guid.Parse("01950000-0000-7000-8000-000000000001"), "Suspended", 2);

            // 3. Execute queued job directly via DurableJobProcessor -> MUST revalidate authoritative state & mark SkippedSuspended!
            using (var scope = factory.Services.CreateScope())
            {
                var processor = scope.ServiceProvider.GetRequiredService<DurableJobProcessor>();
                var results = await processor.ProcessPendingJobsAsync();
                Assert.Single(results);
                Assert.Equal("SkippedSuspended", results[0].Status);
            }

            // 4. Verify ACME-100 quantity remained 20 (NO +99 applied!).
            await using var conn = new SqliteConnection($"Data Source={invDb}");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Quantity FROM Products WHERE Sku = 'ACME-100';";
            var qty = Convert.ToInt32(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(20, qty);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task FanOutReportsAllOutcomesSeparatelyAndGracefulRecoveryRestoresInterruptedJobs()
    {
        var (dir, platDb, invDb) = NewPaths();
        try
        {
            using var factory = CreateFactory(platDb, invDb);
            using var client = factory.CreateClient();
            var acmeTok = await MintAsync(client, "alice@acme");

            // 1. Fan-out distinguishes Active (2), ReadOnly (1), Suspended (1), Archived (1).
            using (var fan = await client.SendAsync(AuthPost("/api/jobs/fanout", acmeTok, new { })))
            {
                Assert.Equal(HttpStatusCode.OK, fan.StatusCode);
                var doc = await fan.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(2, doc.GetProperty("executed").GetInt32());
                Assert.Equal(1, doc.GetProperty("skippedReadOnly").GetInt32());
                Assert.Equal(1, doc.GetProperty("skippedSuspended").GetInt32());
                Assert.Equal(1, doc.GetProperty("skippedArchived").GetInt32());
            }

            // 2. Simulate interrupted Running job left behind on crash -> RecoverInterruptedJobsAsync returns it to Pending!
            using (var scope = factory.Services.CreateScope())
            {
                var plat = scope.ServiceProvider.GetRequiredService<InventoryPlatformDbContext>();
                var job = new DurableJobRecord
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = Guid.Parse("01950000-0000-7000-8000-000000000001"),
                    IdempotencyKey = "recovered-job-1",
                    EnqueuedMetadataVersion = 1,
                    CorrelationId = "c-rec",
                    ActorId = "tester",
                    EnvelopeJson = "{}",
                    Status = "Running",
                    CreatedAtUtc = DateTimeOffset.UtcNow
                };
                plat.Jobs.Add(job);
                await plat.SaveChangesAsync();

                var processor = scope.ServiceProvider.GetRequiredService<DurableJobProcessor>();
                var recovered = await processor.RecoverInterruptedJobsAsync();
                Assert.Equal(1, recovered);

                var reloaded = await plat.Jobs.AsNoTracking().FirstAsync(j => j.Id == job.Id);
                Assert.Equal("Pending", reloaded.Status);
            }
        }
        finally { Cleanup(dir); }
    }

    private sealed class StubControlPlaneHandler(string secret) : HttpMessageHandler
    {
        private readonly byte[] _key = Encoding.UTF8.GetBytes(secret);
        private readonly Dictionary<Guid, (string Status, long Version)> _overrides = new();

        public void SetOverride(Guid tenantId, string status, long version) => _overrides[tenantId] = (status, version);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var ts = request.Headers.GetValues(InventoryHmacHelper.TimestampHeader).Single();
            var nonce = request.Headers.GetValues(InventoryHmacHelper.NonceHeader).Single();
            var sig = request.Headers.GetValues(InventoryHmacHelper.SignatureHeader).Single();

            if (!InventoryHmacHelper.VerifySignature(_key, request.Method.Method, request.RequestUri!.AbsolutePath, ts, nonce, [], sig, TimeSpan.FromSeconds(60), DateTimeOffset.UtcNow, out _))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            var idText = request.RequestUri.AbsolutePath.Split('/')[3];
            var tid = Guid.Parse(idText);
            var (status, version) = _overrides.TryGetValue(tid, out var ov) ? ov : ("Active", 1L);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { status, metadataVersion = version }), Encoding.UTF8, "application/json")
            });
        }
    }
}
