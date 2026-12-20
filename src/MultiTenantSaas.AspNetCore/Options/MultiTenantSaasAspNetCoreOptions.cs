using MultiTenantSaas.Core.Options;

namespace MultiTenantSaas.AspNetCore.Options;

/// <summary>
/// ASP.NET Core integration options for the 8-step tenant middleware pipeline.
/// </summary>
public sealed class MultiTenantSaasAspNetCoreOptions
{
    public string CorrelationIdHeader { get; set; } = "X-Correlation-Id";

    public string SubjectClaimType { get; set; } = "sub";

    public string TenantMembershipClaimType { get; set; } = "tenant_memberships";

    public string PlatformAdminRole { get; set; } = "platform-admin";

    /// <summary>
    /// When true, the middleware emits a durable audit event on resolution/authorization rejections.
    /// </summary>
    public bool AuditSecurityRejections { get; set; } = true;

    /// <summary>
    /// Optional shortcut to configure core runtime options alongside ASP.NET Core options.
    /// </summary>
    public Action<MultiTenantSaasCoreOptions>? ConfigureCore { get; set; }
}
