using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Abstractions.Resolution;

namespace MultiTenantSaas.AspNetCore.Resolution;

/// <summary>
/// Extracts an authoritative tenant candidate from an authenticated principal's JWT/claims.
/// Marks malformed claims explicitly so the pipeline fails closed rather than silently falling back.
/// </summary>
public sealed class JwtClaimTenantCandidateSource : ITenantCandidateSource
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly string _claimType;

    public JwtClaimTenantCandidateSource(IHttpContextAccessor httpContextAccessor, string claimType = "tid")
    {
        ArgumentNullException.ThrowIfNull(httpContextAccessor);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimType);
        _httpContextAccessor = httpContextAccessor;
        _claimType = claimType;
    }

    public string SourceName => $"jwt:{_claimType}";
    public TrustLevel TrustLevel => TrustLevel.Authoritative;

    public ValueTask<TenantCandidate?> ExtractAsync(CancellationToken cancellationToken = default)
    {
        var user = _httpContextAccessor.HttpContext?.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return ValueTask.FromResult<TenantCandidate?>(null);
        }

        var claims = user.FindAll(_claimType).ToList();
        if (claims.Count == 0)
        {
            return ValueTask.FromResult<TenantCandidate?>(null);
        }

        if (claims.Count > 1)
        {
            return ValueTask.FromResult<TenantCandidate?>(
                TenantCandidate.Malformed(SourceName, TrustLevel, "multiple-claims"));
        }

        return ValueTask.FromResult<TenantCandidate?>(
            TenantCandidateParser.ParseIdentifier(SourceName, TrustLevel, claims[0].Value));
    }
}

/// <summary>
/// Resolves an inbound API key to an authoritative <see cref="TenantId"/>.
/// Implementations should verify keys using constant-time comparison or hashed lookup.
/// </summary>
public interface IApiKeyTenantResolver
{
    ValueTask<TenantId?> ResolveTenantByApiKeyAsync(string apiKey, CancellationToken cancellationToken = default);
}

/// <summary>
/// Extracts an authoritative tenant candidate from an API key header via <see cref="IApiKeyTenantResolver"/>.
/// </summary>
public sealed class ApiKeyTenantCandidateSource : ITenantCandidateSource
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IApiKeyTenantResolver _apiKeyResolver;
    private readonly string _headerName;

    public ApiKeyTenantCandidateSource(
        IHttpContextAccessor httpContextAccessor,
        IApiKeyTenantResolver apiKeyResolver,
        string headerName = "X-Api-Key")
    {
        ArgumentNullException.ThrowIfNull(httpContextAccessor);
        ArgumentNullException.ThrowIfNull(apiKeyResolver);
        ArgumentException.ThrowIfNullOrWhiteSpace(headerName);
        _httpContextAccessor = httpContextAccessor;
        _apiKeyResolver = apiKeyResolver;
        _headerName = headerName;
    }

    public string SourceName => $"api-key:{_headerName}";
    public TrustLevel TrustLevel => TrustLevel.Authoritative;

    public async ValueTask<TenantCandidate?> ExtractAsync(CancellationToken cancellationToken = default)
    {
        var context = _httpContextAccessor.HttpContext;
        if (context is null || !context.Request.Headers.TryGetValue(_headerName, out var values) || values.Count == 0)
        {
            return null;
        }

        if (values.Count > 1 || string.IsNullOrWhiteSpace(values[0]))
        {
            return TenantCandidate.Malformed(SourceName, TrustLevel, "invalid-api-key-header");
        }

        var resolvedId = await _apiKeyResolver.ResolveTenantByApiKeyAsync(values[0]!, cancellationToken)
            .ConfigureAwait(false);

        if (resolvedId is null || resolvedId.Value.IsEmpty)
        {
            return TenantCandidate.Malformed(SourceName, TrustLevel, "unrecognized-api-key");
        }

        return TenantCandidate.FromId(SourceName, TrustLevel, resolvedId.Value);
    }
}

/// <summary>
/// Extracts a caller-controlled HINT tenant candidate from an HTTP request header.
/// </summary>
public sealed class HeaderTenantCandidateSource : ITenantCandidateSource
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly string _headerName;

    public HeaderTenantCandidateSource(IHttpContextAccessor httpContextAccessor, string headerName = "X-Tenant-Id")
    {
        ArgumentNullException.ThrowIfNull(httpContextAccessor);
        ArgumentException.ThrowIfNullOrWhiteSpace(headerName);
        _httpContextAccessor = httpContextAccessor;
        _headerName = headerName;
    }

    public string SourceName => $"header:{_headerName}";
    public TrustLevel TrustLevel => TrustLevel.Hint;

    public ValueTask<TenantCandidate?> ExtractAsync(CancellationToken cancellationToken = default)
    {
        var context = _httpContextAccessor.HttpContext;
        if (context is null || !context.Request.Headers.TryGetValue(_headerName, out var values) || values.Count == 0)
        {
            return ValueTask.FromResult<TenantCandidate?>(null);
        }

        if (values.Count > 1)
        {
            return ValueTask.FromResult<TenantCandidate?>(
                TenantCandidate.Malformed(SourceName, TrustLevel, "multiple-headers"));
        }

        return ValueTask.FromResult<TenantCandidate?>(
            TenantCandidateParser.ParseIdentifier(SourceName, TrustLevel, values[0]));
    }
}

/// <summary>
/// Extracts a caller-controlled HINT tenant candidate from a route parameter.
/// </summary>
public sealed class RouteTenantCandidateSource : ITenantCandidateSource
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly string _parameterName;

    public RouteTenantCandidateSource(IHttpContextAccessor httpContextAccessor, string parameterName = "tenant")
    {
        ArgumentNullException.ThrowIfNull(httpContextAccessor);
        ArgumentException.ThrowIfNullOrWhiteSpace(parameterName);
        _httpContextAccessor = httpContextAccessor;
        _parameterName = parameterName;
    }

    public string SourceName => $"route:{_parameterName}";
    public TrustLevel TrustLevel => TrustLevel.Hint;

    public ValueTask<TenantCandidate?> ExtractAsync(CancellationToken cancellationToken = default)
    {
        var context = _httpContextAccessor.HttpContext;
        if (context is null || !context.Request.RouteValues.TryGetValue(_parameterName, out var raw) || raw is null)
        {
            return ValueTask.FromResult<TenantCandidate?>(null);
        }

        return ValueTask.FromResult<TenantCandidate?>(
            TenantCandidateParser.ParseIdentifier(SourceName, TrustLevel, raw.ToString()));
    }
}

/// <summary>
/// Extracts a caller-controlled HINT tenant slug from the request host subdomain.
/// Ignores bare hostnames, IP literals, and non-matching base domains.
/// </summary>
public sealed class SubdomainTenantCandidateSource : ITenantCandidateSource
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly string? _baseDomainSuffix;

    public SubdomainTenantCandidateSource(IHttpContextAccessor httpContextAccessor, string? baseDomain = null)
    {
        ArgumentNullException.ThrowIfNull(httpContextAccessor);
        _httpContextAccessor = httpContextAccessor;
        _baseDomainSuffix = string.IsNullOrWhiteSpace(baseDomain)
            ? null
            : "." + baseDomain.Trim().TrimStart('.').ToLowerInvariant();
    }

    public string SourceName => "subdomain";
    public TrustLevel TrustLevel => TrustLevel.Hint;

    public ValueTask<TenantCandidate?> ExtractAsync(CancellationToken cancellationToken = default)
    {
        var host = _httpContextAccessor.HttpContext?.Request.Host.Host;
        if (string.IsNullOrWhiteSpace(host) || System.Net.IPAddress.TryParse(host, out _))
        {
            return ValueTask.FromResult<TenantCandidate?>(null);
        }

        var normalized = host.ToLowerInvariant();
        string? label = null;

        if (_baseDomainSuffix is not null)
        {
            if (!normalized.EndsWith(_baseDomainSuffix, StringComparison.Ordinal))
            {
                return ValueTask.FromResult<TenantCandidate?>(null);
            }

            var prefix = normalized[..^_baseDomainSuffix.Length];
            if (prefix.Length == 0 || prefix.Contains('.', StringComparison.Ordinal))
            {
                return ValueTask.FromResult<TenantCandidate?>(
                    TenantCandidate.Malformed(SourceName, TrustLevel, host));
            }

            label = prefix;
        }
        else
        {
            var firstDot = normalized.IndexOf('.', StringComparison.Ordinal);
            if (firstDot <= 0 || normalized.IndexOf('.', firstDot + 1) <= 0)
            {
                return ValueTask.FromResult<TenantCandidate?>(null);
            }

            label = normalized[..firstDot];
        }

        return ValueTask.FromResult<TenantCandidate?>(
            TenantCandidateParser.ParseIdentifier(SourceName, TrustLevel, label));
    }
}
