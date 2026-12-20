using MultiTenantSaas.Abstractions.Resolution;

namespace MultiTenantSaas.Core.Resolution;

/// <summary>
/// Aggregates all registered <see cref="ITenantCandidateSource"/> extractors and delegates to
/// <see cref="TenantResolutionEvaluator"/>. Never authorizes access.
/// </summary>
public sealed class CompositeTenantResolver : ITenantResolver
{
    private readonly List<ITenantCandidateSource> _sources;

    public CompositeTenantResolver(IEnumerable<ITenantCandidateSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        _sources = sources.ToList();
    }

    public async ValueTask<TenantResolutionResult> ResolveAsync(CancellationToken cancellationToken = default)
    {
        if (_sources.Count == 0)
        {
            return TenantResolutionResult.Missing(Array.Empty<TenantCandidate>());
        }

        var candidates = new List<TenantCandidate>(_sources.Count);
        foreach (var source in _sources)
        {
            var candidate = await source.ExtractAsync(cancellationToken).ConfigureAwait(false);
            if (candidate is not null)
            {
                candidates.Add(candidate);
            }
        }

        return TenantResolutionEvaluator.Evaluate(candidates);
    }
}
