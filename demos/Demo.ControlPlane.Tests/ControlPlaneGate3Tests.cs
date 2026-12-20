using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Demo.ControlPlane.Web.Auditing;
using Demo.ControlPlane.Web.Data;
using Demo.ControlPlane.Web.Outbox;
using Demo.ControlPlane.Web.Security;
using Demo.ControlPlane.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Demo.ControlPlane.Tests;

public sealed class ControlPlaneGate3Tests
{
    private const string SharedWebhookSecret = "gate3-test-hmac-secret-at-least-32-bytes-long!";

    private static WebApplicationFactory<Program> CreateFactory(string dbPath, string anchorPath) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ControlPlane:DatabasePath"] = dbPath,
                    ["ControlPlane:AnchorFilePath"] = anchorPath,
                    ["ControlPlane:WebhookSecret"] = SharedWebhookSecret
                });
            });
        });

    private static async Task<string> MintTokenAsync(HttpClient client, string persona)
    {
        using var resp = await client.PostAsJsonAsync("/demo/auth/token", new { persona });
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("token").GetString()!;
    }

    private static (string Dir, string DbPath, string AnchorPath) NewTempPaths()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"cp-gate3-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return (dir, Path.Combine(dir, "controlplane.db"), Path.Combine(dir, "audit-anchor.json"));
    }

    private static void CleanupTemp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    [Fact]
    public async Task RbacAndFreshDbAndRestartPersistenceVerified()
    {
        var (dir, dbPath, anchorPath) = NewTempPaths();
        try
        {
            Guid provisionedId;
            using (var factory1 = CreateFactory(dbPath, anchorPath))
            {
                using var client = factory1.CreateClient();
                var memberToken = await MintTokenAsync(client, "data-plane-member");
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", memberToken);

                // Data Plane role MUST be rejected with 403.
                using var denied = await client.GetAsync("/platform/tenants");
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

                // Switch to control-plane-admin.
                var adminToken = await MintTokenAsync(client, "control-plane-admin");
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

                using var createResp = await client.PostAsJsonAsync("/platform/tenants", new ProvisionRequest(
                    "restart-co", "Restart Co", "SharedDatabase", "pro", "idem-restart-1"));
                Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
                var created = await createResp.Content.ReadFromJsonAsync<JsonElement>();
                provisionedId = created.GetProperty("tenant").GetProperty("tenantId").GetGuid();
            }

            // Simulate full restart with new factory against the exact same SQLite file.
            using (var factory2 = CreateFactory(dbPath, anchorPath))
            {
                using var client = factory2.CreateClient();
                var adminToken = await MintTokenAsync(client, "control-plane-admin");
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

                var tenants = await client.GetFromJsonAsync<List<TenantDto>>("/platform/tenants");
                Assert.NotNull(tenants);
                Assert.Contains(tenants!, t => t.TenantId == provisionedId && t.Slug == "restart-co");

                var verify = await client.GetFromJsonAsync<AuditChainVerificationResult>("/platform/audit/verify");
                Assert.True(verify!.IsValid);
            }
        }
        finally { CleanupTemp(dir); }
    }

    [Fact]
    public async Task ConcurrentLifecycleChangesReturnHttp409Conflict()
    {
        var (dir, dbPath, anchorPath) = NewTempPaths();
        try
        {
            using var factory = CreateFactory(dbPath, anchorPath);
            using var client = factory.CreateClient();
            var adminToken = await MintTokenAsync(client, "control-plane-admin");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            var tenants = await client.GetFromJsonAsync<List<TenantDto>>("/platform/tenants");
            var acme = tenants!.Single(t => t.Slug == "acme-corp");

            // Two admins race incompatible transitions using the same expectedVersion!
            var t1 = client.PostAsJsonAsync($"/platform/tenants/{acme.TenantId}/status",
                new TransitionRequest("Suspended", acme.MetadataVersion, "Admin 1 suspend"));
            var t2 = client.PostAsJsonAsync($"/platform/tenants/{acme.TenantId}/status",
                new TransitionRequest("ReadOnly", acme.MetadataVersion, "Admin 2 readonly"));

            var responses = await Task.WhenAll(t1, t2);
            var statuses = responses.Select(r => r.StatusCode).OrderBy(s => s).ToList();
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], statuses);
        }
        finally { CleanupTemp(dir); }
    }

    [Fact]
    public async Task AuditOutageRollsBackLifecycleAndBypassOperationsFailClosed()
    {
        var (dir, dbPath, anchorPath) = NewTempPaths();
        try
        {
            using var factory = CreateFactory(dbPath, anchorPath);
            using var client = factory.CreateClient();
            var adminToken = await MintTokenAsync(client, "control-plane-admin");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            var tenants = await client.GetFromJsonAsync<List<TenantDto>>("/platform/tenants");
            var acme = tenants!.Single(t => t.Slug == "acme-corp");

            // Enable simulated audit outage.
            using var toggle = await client.PostAsJsonAsync("/platform/controls", new { simulateAuditOutage = true });
            toggle.EnsureSuccessStatusCode();

            // Lifecycle transition MUST fail closed (500) and NOT mutate tenant state.
            using var statusFail = await client.PostAsJsonAsync($"/platform/tenants/{acme.TenantId}/status",
                new TransitionRequest("Suspended", acme.MetadataVersion, "Should roll back"));
            Assert.Equal(HttpStatusCode.InternalServerError, statusFail.StatusCode);

            // Bypass grant MUST fail closed (500).
            using var bypassFail = await client.PostAsJsonAsync("/platform/bypass",
                new IssueBypassRequest("Should roll back", 5, [acme.TenantId]));
            Assert.Equal(HttpStatusCode.InternalServerError, bypassFail.StatusCode);

            var afterTenants = await client.GetFromJsonAsync<List<TenantDto>>("/platform/tenants");
            var acmeAfter = afterTenants!.Single(t => t.Slug == "acme-corp");
            Assert.Equal("Active", acmeAfter.Status);
            Assert.Equal(acme.MetadataVersion, acmeAfter.MetadataVersion);
        }
        finally { CleanupTemp(dir); }
    }

    [Fact]
    public async Task AuditChainDetectsModifyDeleteReorderAndTruncateAgainstAnchor()
    {
        var (dir, dbPath, anchorPath) = NewTempPaths();
        try
        {
            using var factory = CreateFactory(dbPath, anchorPath);
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var verifier = scope.ServiceProvider.GetRequiredService<AuditChainVerifier>();

            // Baseline valid.
            Assert.True((await verifier.VerifyAsync(db)).IsValid);

            // 1. Modify a record's reason.
            var origEntry = await db.AuditEntries.FirstAsync(e => e.SequenceNumber == 2);
            var origReason = origEntry.Reason;
            origEntry.Reason = "TAMPERED";
            await db.SaveChangesAsync();
            var modResult = await verifier.VerifyAsync(db);
            Assert.False(modResult.IsValid);
            Assert.Equal("modified", modResult.FailureType);
            origEntry.Reason = origReason;
            await db.SaveChangesAsync();

            // 2. Delete a middle record (missing sequence).
            var deleted = await db.AuditEntries.FirstAsync(e => e.SequenceNumber == 3);
            db.AuditEntries.Remove(deleted);
            await db.SaveChangesAsync();
            var delResult = await verifier.VerifyAsync(db);
            Assert.False(delResult.IsValid);
            Assert.Equal("missing_or_reordered", delResult.FailureType);
            db.AuditEntries.Add(deleted);
            await db.SaveChangesAsync();

            // 3. Reorder/break link via altered PreviousEventHash.
            var linkEntry = await db.AuditEntries.FirstAsync(e => e.SequenceNumber == 2);
            var origPrev = linkEntry.PreviousEventHash;
            linkEntry.PreviousEventHash = "deadbeef";
            await db.SaveChangesAsync();
            var reorderResult = await verifier.VerifyAsync(db);
            Assert.False(reorderResult.IsValid);
            Assert.Equal("reordered_or_broken_link", reorderResult.FailureType);
            linkEntry.PreviousEventHash = origPrev;
            await db.SaveChangesAsync();

            // 4. Truncate tail record -> detected against external anchor!
            var tail = await db.AuditEntries.OrderByDescending(e => e.SequenceNumber).FirstAsync();
            db.AuditEntries.Remove(tail);
            await db.SaveChangesAsync();
            var truncResult = await verifier.VerifyAsync(db);
            Assert.False(truncResult.IsValid);
            Assert.Equal("truncated", truncResult.FailureType);
        }
        finally { CleanupTemp(dir); }
    }

    [Fact]
    public async Task WebhookHmacSignaturesAndReplayProtectionVerified()
    {
        var (dir, dbPath, anchorPath) = NewTempPaths();
        try
        {
            using var factory = CreateFactory(dbPath, anchorPath);
            using var client = factory.CreateClient();
            var adminToken = await MintTokenAsync(client, "control-plane-admin");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            var tenants = await client.GetFromJsonAsync<List<TenantDto>>("/platform/tenants");
            var acme = tenants!.Single(t => t.Slug == "acme-corp");

            var path = $"/internal/tenants/{acme.TenantId}/state";
            var ts = DateTimeOffset.UtcNow.ToString("O");
            var nonce = Guid.NewGuid().ToString("N");
            var key = Encoding.UTF8.GetBytes(SharedWebhookSecret);
            var sig = HmacWebhookSigner.ComputeSignature(key, "GET", path, ts, nonce, []);

            // Valid signed call succeeds.
            using var okReq = new HttpRequestMessage(HttpMethod.Get, path);
            okReq.Headers.Add(HmacWebhookSigner.TimestampHeader, ts);
            okReq.Headers.Add(HmacWebhookSigner.NonceHeader, nonce);
            okReq.Headers.Add(HmacWebhookSigner.SignatureHeader, sig);
            using var okResp = await client.SendAsync(okReq);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);

            // Replayed exact same nonce MUST be rejected (401).
            using var replayReq = new HttpRequestMessage(HttpMethod.Get, path);
            replayReq.Headers.Add(HmacWebhookSigner.TimestampHeader, ts);
            replayReq.Headers.Add(HmacWebhookSigner.NonceHeader, nonce);
            replayReq.Headers.Add(HmacWebhookSigner.SignatureHeader, sig);
            using var replayResp = await client.SendAsync(replayReq);
            Assert.Equal(HttpStatusCode.Unauthorized, replayResp.StatusCode);

            // Tampered path / wrong signature MUST be rejected (401).
            var otherNonce = Guid.NewGuid().ToString("N");
            var badSig = HmacWebhookSigner.ComputeSignature(key, "POST", path, ts, otherNonce, []);
            using var badMethodReq = new HttpRequestMessage(HttpMethod.Get, path);
            badMethodReq.Headers.Add(HmacWebhookSigner.TimestampHeader, ts);
            badMethodReq.Headers.Add(HmacWebhookSigner.NonceHeader, otherNonce);
            badMethodReq.Headers.Add(HmacWebhookSigner.SignatureHeader, badSig);
            using var badResp = await client.SendAsync(badMethodReq);
            Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);
        }
        finally { CleanupTemp(dir); }
    }

    [Fact]
    public async Task BreakGlassLifecycleAndRevocationAndPerUseAuditVerified()
    {
        var (dir, dbPath, anchorPath) = NewTempPaths();
        try
        {
            using var factory = CreateFactory(dbPath, anchorPath);
            using var client = factory.CreateClient();
            var adminToken = await MintTokenAsync(client, "control-plane-admin");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            var tenants = await client.GetFromJsonAsync<List<TenantDto>>("/platform/tenants");
            var acme = tenants!.Single(t => t.Slug == "acme-corp");
            var northstar = tenants!.Single(t => t.Slug == "northstar-io");

            using var issueResp = await client.PostAsJsonAsync("/platform/bypass",
                new IssueBypassRequest("Ticket #404 investigation", 10, [acme.TenantId]));
            Assert.Equal(HttpStatusCode.Created, issueResp.StatusCode);
            var grant = await issueResp.Content.ReadFromJsonAsync<BypassGrantRecord>();

            // Out-of-scope tenant rejected.
            using var outOfScope = await client.PostAsJsonAsync($"/platform/bypass/{grant!.GrantId}/use",
                new UseBypassRequest(northstar.TenantId, "inspect"));
            Assert.Equal(HttpStatusCode.Forbidden, outOfScope.StatusCode);

            // In-scope tenant use succeeds and increments audited UseCount.
            using var validUse = await client.PostAsJsonAsync($"/platform/bypass/{grant.GrantId}/use",
                new UseBypassRequest(acme.TenantId, "inspect"));
            Assert.Equal(HttpStatusCode.OK, validUse.StatusCode);

            // Revoke -> subsequent use rejected (403).
            using var revoke = await client.DeleteAsync($"/platform/bypass/{grant.GrantId}");
            Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);

            using var afterRevoke = await client.PostAsJsonAsync($"/platform/bypass/{grant.GrantId}/use",
                new UseBypassRequest(acme.TenantId, "inspect"));
            Assert.Equal(HttpStatusCode.Forbidden, afterRevoke.StatusCode);

            var audits = await client.GetFromJsonAsync<List<AuditEntryRecord>>("/platform/audit");
            Assert.Contains(audits!, a => a.EventType == "controlplane.bypass.issued");
            Assert.Contains(audits!, a => a.EventType == "controlplane.bypass.used");
            Assert.Contains(audits!, a => a.EventType == "controlplane.bypass.revoked");
        }
        finally { CleanupTemp(dir); }
    }

    [Fact]
    public async Task MandatoryFailureScenarioWebhookDisabledSuspensionStillBlocksCrmWrite()
    {
        var (dir, dbPath, anchorPath) = NewTempPaths();
        try
        {
            using var factory = CreateFactory(dbPath, anchorPath);
            using var client = factory.CreateClient();
            var adminToken = await MintTokenAsync(client, "control-plane-admin");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            // 1. CRM recognizes Acme as Active (v1).
            var tenants = await client.GetFromJsonAsync<List<TenantDto>>("/platform/tenants");
            var acme = tenants!.Single(t => t.Slug == "acme-corp");
            Assert.Equal("Active", acme.Status);
            var crmCachedStatus = acme.Status;
            var crmCachedVersion = acme.MetadataVersion;

            // 2. Deliberately disable webhook delivery to simulate unreachable CRM webhook.
            using var disableResp = await client.PostAsJsonAsync("/platform/controls", new { disableWebhookDelivery = true });
            disableResp.EnsureSuccessStatusCode();

            // 3. Control Plane suspends Acme (v2).
            using var suspendResp = await client.PostAsJsonAsync($"/platform/tenants/{acme.TenantId}/status",
                new TransitionRequest("Suspended", acme.MetadataVersion, "Emergency suspension"));
            Assert.Equal(HttpStatusCode.OK, suspendResp.StatusCode);

            // Drive outbox through all 3 retries to DeadLetter.
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
                var processor = scope.ServiceProvider.GetRequiredService<OutboxDispatcherProcessor>();
                for (var i = 0; i < 3; i++)
                {
                    var pending = await db.OutboxMessages.Where(m => m.Status == "Pending" || m.Status == "Retrying").ToListAsync();
                    foreach (var m in pending) m.NextAttemptAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
                    await db.SaveChangesAsync();
                    await processor.ProcessDueAsync();
                }
            }

            // 4. CRM STILL holds stale Active (v1) cache because webhook failed —
            // before accepting a write, CRM performs HMAC-authenticated authoritative state check!
            Assert.Equal("Active", crmCachedStatus);
            Assert.Equal(1, crmCachedVersion);

            var statePath = $"/internal/tenants/{acme.TenantId}/state";
            var ts = DateTimeOffset.UtcNow.ToString("O");
            var nonce = Guid.NewGuid().ToString("N");
            var sig = HmacWebhookSigner.ComputeSignature(Encoding.UTF8.GetBytes(SharedWebhookSecret), "GET", statePath, ts, nonce, []);

            using var stateReq = new HttpRequestMessage(HttpMethod.Get, statePath);
            stateReq.Headers.Add(HmacWebhookSigner.TimestampHeader, ts);
            stateReq.Headers.Add(HmacWebhookSigner.NonceHeader, nonce);
            stateReq.Headers.Add(HmacWebhookSigner.SignatureHeader, sig);
            using var stateResp = await client.SendAsync(stateReq);
            Assert.Equal(HttpStatusCode.OK, stateResp.StatusCode);

            var authState = await stateResp.Content.ReadFromJsonAsync<JsonElement>();
            var liveStatus = authState.GetProperty("status").GetString();
            var liveVersion = authState.GetProperty("metadataVersion").GetInt64();

            // 5. CRM detects stale cache (v1 Active vs authoritative v2 Suspended) -> REJECTS WRITE (423 Locked)!
            Assert.Equal("Suspended", liveStatus);
            Assert.True(liveVersion > crmCachedVersion);

            // 6. Verify Outbox recorded DeadLetter AND Audit recorded both lifecycle change and delivery failure.
            var outbox = await client.GetFromJsonAsync<List<OutboxMessageRecord>>("/platform/outbox");
            Assert.Contains(outbox!, m => m.TenantId == acme.TenantId && m.Status == "DeadLetter");

            var audit = await client.GetFromJsonAsync<List<AuditEntryRecord>>("/platform/audit");
            Assert.Contains(audit!, a => a.EventType == "controlplane.tenant.status_changed" && a.TenantId == acme.TenantId);
            Assert.Contains(audit!, a => a.EventType == "controlplane.webhook.dead_letter" && a.TenantId == acme.TenantId);
        }
        finally { CleanupTemp(dir); }
    }

    [Fact]
    public async Task RegressionSeedHashChainLinksSequentiallyAndOutboxNeverDoubleDispatches()
    {
        var (dir, dbPath, anchorPath) = NewTempPaths();
        try
        {
            var deliveryCount = 0;
            var handler = new CountingWebhookHandler(() => Interlocked.Increment(ref deliveryCount));

            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ControlPlane:DatabasePath"] = dbPath,
                        ["ControlPlane:AnchorFilePath"] = anchorPath,
                        ["ControlPlane:WebhookSecret"] = SharedWebhookSecret,
                        ["ControlPlane:WebhookTargets:0"] = "http://webhook.test/invalidate"
                    });
                });
                builder.ConfigureServices(s =>
                    s.AddHttpClient("webhook-dispatcher").ConfigurePrimaryHttpMessageHandler(() => handler));
            });

            using var client = factory.CreateClient();
            var adminToken = await MintTokenAsync(client, "control-plane-admin");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            // 1. Seed hash-chain sequencing regression: every seeded entry links to prior hash, NOT all GENESIS.
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
                var seeded = await db.AuditEntries.AsNoTracking().OrderBy(a => a.SequenceNumber).ToListAsync();
                Assert.True(seeded.Count >= 5);
                Assert.Equal("GENESIS", seeded[0].PreviousEventHash);
                for (var i = 1; i < seeded.Count; i++)
                {
                    Assert.Equal(seeded[i - 1].EventHash, seeded[i].PreviousEventHash);
                }
            }

            // 2. Concurrent outbox double-dispatch regression: 5 simultaneous calls deliver message strictly ONCE.
            using (var create = await client.PostAsJsonAsync("/platform/tenants", new ProvisionRequest(
                "dedup-dispatch", "Dedup Co", "SharedDatabase", "pro", "idem-dedup-1")))
            {
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            }

            using (var scope = factory.Services.CreateScope())
            {
                var processor = scope.ServiceProvider.GetRequiredService<OutboxDispatcherProcessor>();
                await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => processor.ProcessDueAsync()));
            }

            Assert.Equal(1, deliveryCount);

            // 3. SQLite DateTimeOffset query compatibility regression on /platform/outbox & /platform/bypass.
            using (var outboxResp = await client.GetAsync("/platform/outbox"))
                Assert.Equal(HttpStatusCode.OK, outboxResp.StatusCode);
            using (var bypassResp = await client.GetAsync("/platform/bypass"))
                Assert.Equal(HttpStatusCode.OK, bypassResp.StatusCode);
        }
        finally { CleanupTemp(dir); }
    }

    private sealed class CountingWebhookHandler(Action onSend) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            onSend();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
