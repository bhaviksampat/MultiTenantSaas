using System.Globalization;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Microsoft.Extensions.Options;
using MultiTenantSaas.Abstractions.Metadata;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Abstractions.Resolution;
using MultiTenantSaas.Caching;
using MultiTenantSaas.Core.Metadata;
using MultiTenantSaas.Core.Options;
using MultiTenantSaas.Core.Primitives;
using MultiTenantSaas.Core.Resolution;

namespace MultiTenantSaas.Benchmarks;

public static class Program
{
    public static void Main(string[] args) => BenchmarkRunner.Run<CoreHotPathBenchmarks>(args: args);
}

[MemoryDiagnoser]
public class CoreHotPathBenchmarks
{
    private readonly UuidV7TenantIdGenerator _idGen = new();
    private TenantMetadata _tenant = null!;
    private InMemoryTenantMetadataCache _metadataCache = null!;
    private TenantCandidate[] _candidates = null!;

    [GlobalSetup]
    public void Setup()
    {
        var id = _idGen.NewId();
        var slug = TenantSlug.Parse("acme-corp", CultureInfo.InvariantCulture);
        _tenant = new TenantMetadata(
            id,
            slug,
            "Acme Corp",
            TenantStatus.Active,
            IsolationMode.SharedDatabase,
            "pro",
            1,
            new TenantStorageDescriptor(IsolationMode.SharedDatabase),
            DateTimeOffset.UtcNow);

        _metadataCache = new InMemoryTenantMetadataCache(Options.Create(new MultiTenantSaasCoreOptions()));
        _metadataCache.Store(_tenant);

        _candidates =
        [
            TenantCandidate.FromId("jwt:tid", TrustLevel.Authoritative, id),
            TenantCandidate.FromSlug("subdomain", TrustLevel.Hint, slug)
        ];
    }

    [Benchmark]
    public TenantId GenerateTenantId() => _idGen.NewId();

    [Benchmark]
    public static TenantSlug ParseTenantSlug() => TenantSlug.Parse("acme-enterprise-01", CultureInfo.InvariantCulture);

    [Benchmark]
    public TenantResolutionResult EvaluateResolution() => TenantResolutionEvaluator.Evaluate(_candidates);

    [Benchmark]
    public bool MetadataCacheHit() => _metadataCache.TryGetById(_tenant.TenantId, out _);

    [Benchmark]
    public string BuildCacheKey() => QuotaEnforcingTenantCache.BuildKey(_tenant.TenantId, _tenant.MetadataVersion, "invoices:recent");
}
