using System.Collections.Concurrent;
using ControlPlane.Host;
using MultiTenantSaas.Abstractions.Auditing;
using MultiTenantSaas.ControlPlane;
using MultiTenantSaas.Core;

var builder = WebApplication.CreateBuilder(args);

// Independently deployable Control Plane host — isolated credentials, role & DB permissions (ADR-004).
builder.Services.AddAuthentication();
builder.Services.AddAuthorization();
builder.Services.AddMultiTenantSaasCore();
builder.Services.AddSingleton<ITenantAuditSink, InMemoryDurableAuditSink>();
builder.Services.AddMultiTenantControlPlane(options =>
{
    options.RequiredAdminRole = "control-plane-admin";
});

var app = builder.Build();

app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { service = "control-plane", status = "ok" }));
app.MapTenantControlPlane("/platform");

app.Run();

namespace ControlPlane.Host
{
    internal sealed class InMemoryDurableAuditSink : ITenantAuditSink
    {
        private readonly ConcurrentQueue<TenantAuditEvent> _events = new();

        public ValueTask WriteAsync(TenantAuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            _events.Enqueue(auditEvent);
            return ValueTask.CompletedTask;
        }
    }
}
