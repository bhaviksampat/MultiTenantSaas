using System.Security.Cryptography;

namespace Demo.ControlPlane.Web.Security;

/// <summary>
/// Ephemeral runtime cryptographic material and fault-injection toggles for the Control Plane demo.
/// Signing secrets are generated via CSPRNG at startup — never hardcoded or returned to browsers.
/// </summary>
public sealed class ControlPlaneRuntimeState
{
    public const string JwtIssuer = "https://controlplane.demo.local";
    public const string JwtAudience = "multitenantsaas-control-plane-api";

    public byte[] JwtSigningKey { get; } = RandomNumberGenerator.GetBytes(32);
    public byte[] WebhookSigningKey { get; }

    public ControlPlaneRuntimeState(string? configuredWebhookSecret = null)
    {
        WebhookSigningKey = string.IsNullOrWhiteSpace(configuredWebhookSecret)
            ? RandomNumberGenerator.GetBytes(32)
            : System.Text.Encoding.UTF8.GetBytes(configuredWebhookSecret);
    }

    /// <summary>
    /// Fault-injection flag simulating durable audit store outage to demonstrate FailClosed rollback.
    /// </summary>
    public bool SimulateAuditOutage { get; set; }

    /// <summary>
    /// Fault-injection flag simulating unreachable Data Plane webhook delivery endpoints.
    /// </summary>
    public bool DisableWebhookDelivery { get; set; }

    /// <summary>
    /// Serializes append-only hash-chained audit writes to guarantee strict monotonic ordering.
    /// </summary>
    public SemaphoreSlim AuditWriteGate { get; } = new(1, 1);
}
