using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Exceptions;

namespace MultiTenantSaas.Core.Context;

/// <summary>
/// Core-internal mutable LIFO scope stack backed by <see cref="AsyncLocal{T}"/>.
/// Guarantees exact frame restoration, detects out-of-order disposal, and supports idempotent double-dispose.
/// </summary>
internal sealed class TenantContextScopeManager : ITenantContextAccessor, ITenantScopeFactory
{
    private static readonly AsyncLocal<ScopeFrame?> CurrentFrame = new();
    private readonly TimeProvider _timeProvider;

    public TenantContextScopeManager(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public ITenantContext? Current
    {
        get
        {
            var frame = CurrentFrame.Value;
            return frame is null || frame.IsSuppressed ? null : frame.Context;
        }
    }

    public ITenantContext Required => Current ?? throw new TenantContextMissingException();

    public IDisposable BeginScope(ITenantContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!context.IsBypassActive && context.TenantId.IsEmpty)
        {
            throw new TenantContextMissingException("Cannot establish a non-bypass tenant scope with an empty TenantId.");
        }

        return PushFrame(context, isSuppressed: false);
    }

    public IDisposable BeginBypassScope(BypassGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);

        if (string.IsNullOrWhiteSpace(grant.ActorId))
        {
            throw new TenantBypassDeniedException("bypass.missing_actor", "Bypass grant must specify an ActorId.");
        }

        if (string.IsNullOrWhiteSpace(grant.Reason))
        {
            throw new TenantBypassDeniedException("bypass.missing_reason", "Bypass grant must specify a non-empty Reason.");
        }

        var now = _timeProvider.GetUtcNow();
        if (grant.IsExpired(now))
        {
            throw new TenantBypassDeniedException("bypass.expired", $"Bypass grant '{grant.GrantId}' expired at {grant.ExpiresAtUtc:O}.");
        }

        var bypassContext = TenantContext.ForBypass(grant, now);
        return PushFrame(bypassContext, isSuppressed: false);
    }

    public IDisposable BeginSuppressedScope() => PushFrame(context: null, isSuppressed: true);

    /// <summary>
    /// Synchronously executes an action with <see cref="ExecutionContext"/> flow suppressed so fire-and-forget
    /// work started inside <paramref name="action"/> does not accidentally inherit ambient tenant context.
    /// </summary>
    public static void RunWithSuppressedFlow(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        var flow = ExecutionContext.SuppressFlow();
        try
        {
            action();
        }
        finally
        {
            flow.Undo();
        }
    }

    private static ScopeHandle PushFrame(ITenantContext? context, bool isSuppressed)
    {
        var previous = CurrentFrame.Value;
        var next = new ScopeFrame(context, isSuppressed, previous);
        CurrentFrame.Value = next;
        return new ScopeHandle(next);
    }

    private sealed class ScopeFrame
    {
        public ScopeFrame(ITenantContext? context, bool isSuppressed, ScopeFrame? previous)
        {
            Context = context;
            IsSuppressed = isSuppressed;
            Previous = previous;
        }

        public ITenantContext? Context { get; }
        public bool IsSuppressed { get; }
        public ScopeFrame? Previous { get; }
    }

    private sealed class ScopeHandle : IDisposable
    {
        private readonly ScopeFrame _frame;
        private int _disposed;

        public ScopeHandle(ScopeFrame frame)
        {
            _frame = frame;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return; // Idempotent double-dispose
            }

            var active = CurrentFrame.Value;
            if (!ReferenceEquals(active, _frame))
            {
                // Restore stack safely if possible while surfacing the LIFO bug loudly.
                throw new InvalidOperationException(
                    "Tenant context scopes must be disposed in strict LIFO order. Detected out-of-order disposal.");
            }

            CurrentFrame.Value = _frame.Previous;
        }
    }
}
