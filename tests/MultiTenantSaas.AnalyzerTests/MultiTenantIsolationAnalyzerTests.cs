using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using MultiTenantSaas.Analyzers;

namespace MultiTenantSaas.AnalyzerTests;

public sealed class MultiTenantIsolationAnalyzerTests
{
    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var refs = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location)
        };

        var compilation = CSharpCompilation.Create(
            "AnalyzerTestAssembly",
            [tree],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var withAnalyzers = compilation.WithAnalyzers(
            ImmutableArray.Create<DiagnosticAnalyzer>(new MultiTenantIsolationAnalyzer()));

        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }

    [Fact]
    public async Task FlagsParameterlessIgnoreQueryFilters_AndAllowsNamedVariant()
    {
        const string source = """
            public class Repo
            {
                public void Unsafe(dynamic q) { q.IgnoreQueryFilters(); }
                public void NamedSafe(dynamic q) { q.IgnoreQueryFilters(new[] { "SoftDeleteFilter" }); }
            }
            """;

        var diagnostics = await RunAnalyzerAsync(source);
        var mt001 = diagnostics.Where(d => d.Id == MultiTenantIsolationAnalyzer.IgnoreQueryFiltersId).ToList();
        Assert.Single(mt001);
    }

    [Fact]
    public async Task FlagsRawCacheInjection_DirectBulkOps_AndRawSql()
    {
        const string source = """
            public interface IMemoryCache {}
            public class UnsafeService
            {
                public IMemoryCache? Cache { get; set; }
                public void Run(dynamic q)
                {
                    q.ExecuteDeleteAsync();
                    q.FromSqlRaw("SELECT * FROM Invoices");
                }
            }
            """;

        var diagnostics = await RunAnalyzerAsync(source);
        Assert.Contains(diagnostics, d => d.Id == MultiTenantIsolationAnalyzer.RawCacheUsageId);
        Assert.Contains(diagnostics, d => d.Id == MultiTenantIsolationAnalyzer.DirectBulkOperationId);
        Assert.Contains(diagnostics, d => d.Id == MultiTenantIsolationAnalyzer.RawSqlUsageId);
    }
}
