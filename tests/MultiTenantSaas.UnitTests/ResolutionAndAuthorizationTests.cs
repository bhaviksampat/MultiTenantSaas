using System.Globalization;
using Microsoft.Extensions.Options;
using MultiTenantSaas.Abstractions.Authorization;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Abstractions.Resolution;
using MultiTenantSaas.Core.Authorization;
using MultiTenantSaas.Core.Options;
using MultiTenantSaas.Core.Primitives;
using MultiTenantSaas.Core.Resolution;

namespace MultiTenantSaas.UnitTests;

public sealed class ResolutionAndAuthorizationTests
{
    private static readonly UuidV7TenantIdGenerator IdGen = new();

    private static TenantMetadata MakeTenant(string slug) =>
        new(
            IdGen.NewId(),
            TenantSlug.Parse(slug, CultureInfo.InvariantCulture),
            slug,
            TenantStatus.Active,
            IsolationMode.SharedDatabase,
            "pro",
            1,
            new TenantStorageDescriptor(IsolationMode.SharedDatabase),
            DateTimeOffset.UtcNow);

    [Fact]
    public void Resolver_RejectsConflictingAuthoritativeIdentities()
    {
        var a = IdGen.NewId();
        var b = IdGen.NewId();
        var result = TenantResolutionEvaluator.Evaluate(
        [
            TenantCandidate.FromId("jwt", TrustLevel.Authoritative, a),
            TenantCandidate.FromId("api-key", TrustLevel.Authoritative, b)
        ]);

        Assert.Equal(TenantResolutionStatus.Conflict, result.Status);
        Assert.Equal("tenant.authoritative_conflict", result.FailureCode);
    }

    [Fact]
    public void Resolver_FailsClosed_OnMalformedCandidate_WithoutFallingBack()
    {
        var a = IdGen.NewId();
        var result = TenantResolutionEvaluator.Evaluate(
        [
            TenantCandidate.FromId("jwt", TrustLevel.Authoritative, a),
            TenantCandidate.Malformed("header", TrustLevel.Hint, "BAD$$$TENANT")
        ]);

        Assert.Equal(TenantResolutionStatus.Invalid, result.Status);
    }

    [Fact]
    public async Task AuthZ_RejectsSpoofedHintHeader_EvenWhenPrincipalBelongsToAuthoritativeTenant()
    {
        var tenantA = MakeTenant("tenant-a");
        var tenantB = MakeTenant("tenant-b");
        var service = new DefaultTenantAuthorizationService(Options.Create(new MultiTenantSaasCoreOptions()));

        var principal = new TenantPrincipalContext(
            IsAuthenticated: true,
            SubjectId: "user-1",
            IsPlatformAdmin: false,
            AuthorizedTenants: new HashSet<TenantId> { tenantA.TenantId, tenantB.TenantId },
            Roles: ["member"]);

        var result = await service.AuthorizeAsync(
            principal,
            tenantA,
            [
                TenantCandidate.FromId("jwt", TrustLevel.Authoritative, tenantA.TenantId),
                TenantCandidate.FromSlug("header", TrustLevel.Hint, tenantB.TenantSlug)
            ]);

        Assert.False(result.IsAllowed);
        Assert.True(result.IsIdentityConflict);
        Assert.True(result.IsSecurityViolation);
    }

    [Fact]
    public async Task AuthZ_RejectsMultiTenantUser_AccessingUnauthorizedTenant()
    {
        var tenantA = MakeTenant("tenant-a");
        var tenantB = MakeTenant("tenant-b");
        var service = new DefaultTenantAuthorizationService(Options.Create(new MultiTenantSaasCoreOptions()));

        var principal = new TenantPrincipalContext(
            IsAuthenticated: true,
            SubjectId: "user-1",
            IsPlatformAdmin: false,
            AuthorizedTenants: new HashSet<TenantId> { tenantA.TenantId },
            Roles: ["member"]);

        var result = await service.AuthorizeAsync(
            principal,
            tenantB,
            [TenantCandidate.FromId("jwt", TrustLevel.Authoritative, tenantB.TenantId)]);

        Assert.False(result.IsAllowed);
        Assert.Equal("tenant.membership_denied", result.FailureCode);
    }

    [Fact]
    public async Task AuthZ_AllowsMultiTenantUser_ForSelectedAuthorizedTenant_Only()
    {
        var tenantA = MakeTenant("tenant-a");
        var tenantB = MakeTenant("tenant-b");
        var service = new DefaultTenantAuthorizationService(Options.Create(new MultiTenantSaasCoreOptions()));

        var principal = new TenantPrincipalContext(
            IsAuthenticated: true,
            SubjectId: "user-1",
            IsPlatformAdmin: false,
            AuthorizedTenants: new HashSet<TenantId> { tenantA.TenantId, tenantB.TenantId },
            Roles: ["member"]);

        var result = await service.AuthorizeAsync(
            principal,
            tenantB,
            [
                TenantCandidate.FromId("jwt", TrustLevel.Authoritative, tenantB.TenantId),
                TenantCandidate.FromSlug("subdomain", TrustLevel.Hint, tenantB.TenantSlug)
            ]);

        Assert.True(result.IsAllowed);
    }

    [Fact]
    public async Task AuthZ_RejectsHintOnly_OnAuthenticatedEndpoint()
    {
        var tenantA = MakeTenant("tenant-a");
        var service = new DefaultTenantAuthorizationService(Options.Create(new MultiTenantSaasCoreOptions()));

        var principal = new TenantPrincipalContext(
            IsAuthenticated: true,
            SubjectId: "user-1",
            IsPlatformAdmin: false,
            AuthorizedTenants: new HashSet<TenantId> { tenantA.TenantId },
            Roles: ["member"]);

        var result = await service.AuthorizeAsync(
            principal,
            tenantA,
            [TenantCandidate.FromSlug("subdomain", TrustLevel.Hint, tenantA.TenantSlug)]);

        Assert.False(result.IsAllowed);
        Assert.Equal("tenant.authoritative_required", result.FailureCode);
    }

    [Fact]
    public async Task AuthZ_AllowsPlatformAdminHintSwitch_OnlyWhenPolicyExplicitlyEnablesIt()
    {
        var tenantA = MakeTenant("tenant-a");
        var tenantB = MakeTenant("tenant-b");
        var options = new MultiTenantSaasCoreOptions
        {
            TrustPolicy = TenantTrustPolicy.AllowPlatformAdminHintSwitch
        };
        var service = new DefaultTenantAuthorizationService(Options.Create(options));

        var admin = new TenantPrincipalContext(
            IsAuthenticated: true,
            SubjectId: "admin-1",
            IsPlatformAdmin: true,
            AuthorizedTenants: new HashSet<TenantId>(),
            Roles: ["platform-admin"]);

        var result = await service.AuthorizeAsync(
            admin,
            tenantA,
            [
                TenantCandidate.FromId("jwt", TrustLevel.Authoritative, tenantA.TenantId),
                TenantCandidate.FromSlug("header", TrustLevel.Hint, tenantB.TenantSlug)
            ]);

        Assert.True(result.IsAllowed);
    }
}
