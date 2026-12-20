using System.Globalization;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Abstractions.Resolution;

namespace MultiTenantSaas.AspNetCore.Resolution;

internal static class TenantCandidateParser
{
    public static TenantCandidate ParseIdentifier(string source, TrustLevel trustLevel, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return TenantCandidate.Malformed(source, trustLevel, raw);
        }

        var trimmed = raw.Trim();
        if (TenantId.TryParse(trimmed, CultureInfo.InvariantCulture, out var tenantId))
        {
            return TenantCandidate.FromId(source, trustLevel, tenantId);
        }

        if (TenantSlug.TryParse(trimmed, CultureInfo.InvariantCulture, out var slug))
        {
            return TenantCandidate.FromSlug(source, trustLevel, slug);
        }

        return TenantCandidate.Malformed(source, trustLevel, raw);
    }
}
