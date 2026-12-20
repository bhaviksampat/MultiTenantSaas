using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.Abstractions.Exceptions;

/// <summary>
/// Base exception for all MultiTenantSaas framework failures.
/// </summary>
public abstract class MultiTenantException : Exception
{
    protected MultiTenantException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public string Code { get; }
}

public sealed class TenantContextMissingException : MultiTenantException
{
    public TenantContextMissingException(string message = "No validated tenant context is established for the current execution flow.")
        : base("tenant.context_missing", message) { }
}

public sealed class TenantResolutionException : MultiTenantException
{
    public TenantResolutionException(string code, string message, Exception? innerException = null)
        : base(code, message, innerException) { }
}

public sealed class TenantAuthorizationException : MultiTenantException
{
    public TenantAuthorizationException(string code, string message, bool isSecurityViolation = false)
        : base(code, message)
    {
        IsSecurityViolation = isSecurityViolation;
    }

    public bool IsSecurityViolation { get; }
}

public sealed class TenantBypassDeniedException : MultiTenantException
{
    public TenantBypassDeniedException(string code, string message)
        : base(code, message) { }
}

public sealed class TenantStateTransitionException : MultiTenantException
{
    public TenantStateTransitionException(TenantId tenantId, TenantStatus from, TenantStatus to, string? message = null)
        : base("tenant.invalid_state_transition", message ?? $"Illegal transition for tenant '{tenantId}' from '{from}' to '{to}'.")
    {
        TenantId = tenantId;
        From = from;
        To = to;
    }

    public TenantId TenantId { get; }
    public TenantStatus From { get; }
    public TenantStatus To { get; }
}

public sealed class TenantAuditPersistenceException : MultiTenantException
{
    public TenantAuditPersistenceException(string message, Exception? innerException = null)
        : base("tenant.audit_persistence_failed", message, innerException) { }
}
