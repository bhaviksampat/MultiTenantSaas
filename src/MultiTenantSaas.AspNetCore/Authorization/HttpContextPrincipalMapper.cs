using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using MultiTenantSaas.Abstractions.Authorization;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.AspNetCore.Endpoints;
using MultiTenantSaas.AspNetCore.Options;

namespace MultiTenantSaas.AspNetCore.Authorization;

/// <summary>
/// Maps an <see cref="HttpContext"/> to a host-agnostic <see cref="TenantPrincipalContext"/>.
/// Override to load tenant memberships from a database or distributed cache instead of JWT claims.
/// </summary>
public interface ITenantPrincipalFactory
{
    ValueTask<TenantPrincipalContext> CreateAsync(HttpContext httpContext, CancellationToken cancellationToken = default);
}

/// <summary>
/// Default claims-based implementation of <see cref="ITenantPrincipalFactory"/>.
/// </summary>
public sealed class ClaimsTenantPrincipalFactory : ITenantPrincipalFactory
{
    private readonly MultiTenantSaasAspNetCoreOptions _options;

    public ClaimsTenantPrincipalFactory(IOptions<MultiTenantSaasAspNetCoreOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
    }

    public ValueTask<TenantPrincipalContext> CreateAsync(HttpContext httpContext, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var endpoint = httpContext.GetEndpoint();
        var allowsHint = endpoint?.Metadata.GetMetadata<AllowHintTenantResolutionAttribute>() is not null;

        var user = httpContext.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return ValueTask.FromResult(new TenantPrincipalContext(
                IsAuthenticated: false,
                SubjectId: null,
                IsPlatformAdmin: false,
                AuthorizedTenants: new HashSet<TenantId>(),
                Roles: Array.Empty<string>(),
                EndpointAllowsHintResolution: allowsHint));
        }

        var subject = user.FindFirstValue(_options.SubjectClaimType)
            ?? user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? user.Identity.Name;

        var roles = user.FindAll(ClaimTypes.Role)
            .Concat(user.FindAll("role"))
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var isPlatformAdmin = roles.Contains(_options.PlatformAdminRole, StringComparer.OrdinalIgnoreCase);

        var authorizedTenants = new HashSet<TenantId>();
        foreach (var claim in user.FindAll(_options.TenantMembershipClaimType))
        {
            if (TenantId.TryParse(claim.Value, CultureInfo.InvariantCulture, out var id))
            {
                authorizedTenants.Add(id);
            }
        }

        // Support single-tenant tokens whose only tenant membership is encoded in the "tid" claim.
        foreach (var claim in user.FindAll("tid"))
        {
            if (TenantId.TryParse(claim.Value, CultureInfo.InvariantCulture, out var id))
            {
                authorizedTenants.Add(id);
            }
        }

        return ValueTask.FromResult(new TenantPrincipalContext(
            IsAuthenticated: true,
            SubjectId: subject,
            IsPlatformAdmin: isPlatformAdmin,
            AuthorizedTenants: authorizedTenants,
            Roles: roles,
            EndpointAllowsHintResolution: allowsHint));
    }
}
