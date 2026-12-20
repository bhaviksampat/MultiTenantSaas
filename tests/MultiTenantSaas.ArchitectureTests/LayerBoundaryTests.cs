using System.Reflection;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.AspNetCore;
using MultiTenantSaas.BackgroundJobs;
using MultiTenantSaas.Caching;
using MultiTenantSaas.ControlPlane;
using MultiTenantSaas.Core.Context;
using MultiTenantSaas.EntityFrameworkCore;
using MultiTenantSaas.Observability;
using NetArchTest.Rules;

namespace MultiTenantSaas.ArchitectureTests;

public sealed class LayerBoundaryTests
{
    private static readonly Assembly AbstractionsAssembly = typeof(ITenantContext).Assembly;
    private static readonly Assembly CoreAssembly = typeof(TenantContext).Assembly;
    private static readonly Assembly AspNetCoreAssembly = typeof(MultiTenantSaasBuilder).Assembly;
    private static readonly Assembly EfCoreAssembly = typeof(MultiTenantDbContextBase).Assembly;
    private static readonly Assembly CachingAssembly = typeof(ITenantCache).Assembly;
    private static readonly Assembly BackgroundJobsAssembly = typeof(TenantWorkItemProcessor).Assembly;
    private static readonly Assembly ObservabilityAssembly = typeof(MultiTenantTelemetry).Assembly;
    private static readonly Assembly ControlPlaneAssembly = typeof(TenantProvisioningOrchestrator).Assembly;

    [Fact]
    public void Abstractions_MustHaveZeroFrameworkOrCoreDependencies()
    {
        var result = Types.InAssembly(AbstractionsAssembly)
            .ShouldNot()
            .HaveDependencyOnAny(
                "MultiTenantSaas.Core",
                "MultiTenantSaas.AspNetCore",
                "MultiTenantSaas.EntityFrameworkCore",
                "MultiTenantSaas.Caching",
                "MultiTenantSaas.BackgroundJobs",
                "MultiTenantSaas.Observability",
                "MultiTenantSaas.ControlPlane",
                "Microsoft.AspNetCore",
                "Microsoft.EntityFrameworkCore",
                "Microsoft.Extensions")
            .GetResult();

        Assert.True(result.IsSuccessful, FormatFailure(result));
    }

    [Fact]
    public void Core_MustNotDependOnHostingOrmOrControlPlane()
    {
        var result = Types.InAssembly(CoreAssembly)
            .ShouldNot()
            .HaveDependencyOnAny(
                "MultiTenantSaas.AspNetCore",
                "MultiTenantSaas.EntityFrameworkCore",
                "MultiTenantSaas.ControlPlane",
                "Microsoft.AspNetCore",
                "Microsoft.EntityFrameworkCore")
            .GetResult();

        Assert.True(result.IsSuccessful, FormatFailure(result));
    }

    [Fact]
    public void DataPlaneLibraries_MustNeverDependOnControlPlane()
    {
        Assembly[] dataPlane = [AspNetCoreAssembly, EfCoreAssembly, CachingAssembly, BackgroundJobsAssembly, ObservabilityAssembly];
        foreach (var assembly in dataPlane)
        {
            var result = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOn("MultiTenantSaas.ControlPlane")
                .GetResult();

            Assert.True(result.IsSuccessful, $"{assembly.GetName().Name}: {FormatFailure(result)}");
        }
    }

    [Fact]
    public void AspNetCore_MustNotDependOnOrm()
    {
        var result = Types.InAssembly(AspNetCoreAssembly)
            .ShouldNot()
            .HaveDependencyOnAny("MultiTenantSaas.EntityFrameworkCore", "Microsoft.EntityFrameworkCore")
            .GetResult();

        Assert.True(result.IsSuccessful, FormatFailure(result));
    }

    [Fact]
    public void ControlPlane_MustNotDependOnAspNetCoreDataPlaneMiddleware()
    {
        var result = Types.InAssembly(ControlPlaneAssembly)
            .ShouldNot()
            .HaveDependencyOn("MultiTenantSaas.AspNetCore")
            .GetResult();

        Assert.True(result.IsSuccessful, FormatFailure(result));
    }

    [Fact]
    public void Core_ScopeManager_MustRemainInternal()
    {
        var scopeManagerType = CoreAssembly.GetType("MultiTenantSaas.Core.Context.TenantContextScopeManager");
        Assert.NotNull(scopeManagerType);
        Assert.False(scopeManagerType!.IsPublic, "Mutable TenantContextScopeManager must remain internal to MultiTenantSaas.Core (ADR-002).");
    }

    [Fact]
    public void Abstractions_Interfaces_MustNotExposeMutableSettersOnTenantContext()
    {
        var properties = typeof(ITenantContext).GetProperties();
        Assert.All(properties, prop => Assert.False(prop.CanWrite, $"ITenantContext.{prop.Name} must be immutable (read-only)."));
    }

    private static string FormatFailure(TestResult result) =>
        result.FailingTypeNames is { Count: > 0 }
            ? $"Architecture rule violated by: {string.Join(", ", result.FailingTypeNames)}"
            : "Architecture rule violated.";
}
