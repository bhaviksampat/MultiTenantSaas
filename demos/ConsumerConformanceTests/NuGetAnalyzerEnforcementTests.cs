using System.Diagnostics;

namespace ConsumerConformanceTests;

/// <summary>
/// Gate 2 Analyzer Enforcement Suite: compiles real isolated external consumer projects
/// referencing <c>MultiTenantSaas.Analyzers</c> <c>1.0.2-demo.1</c> STRICTLY via NuGet
/// (never ProjectReference). Proves every diagnostic MT001–MT004 fails the build when violated
/// and passes when written correctly.
/// </summary>
public sealed class NuGetAnalyzerEnforcementTests
{
    private const string LocalFeedPath = @"C:\Projects\MultiTenantSaas\demos\local-feed";
    private const string ReportsDir = @"C:\Projects\MultiTenantSaas\demos\artifacts\reports";
    private const string PackageVersion = "1.0.2-demo.1";

    [Theory]
    [InlineData("MT001", "mt001-invalid", """
        public interface IQuery { IQuery IgnoreQueryFilters(); }
        public class Bad { public IQuery Run(IQuery q) => q.IgnoreQueryFilters(); }
        """, false)]
    [InlineData("MT002", "mt002-invalid", """
        public interface IMemoryCache {}
        public class Bad { public IMemoryCache? Cache { get; set; } }
        """, false)]
    [InlineData("MT003", "mt003-invalid", """
        public interface IQuery { int ExecuteDeleteAsync(); }
        public class Bad { public int Run(IQuery q) => q.ExecuteDeleteAsync(); }
        """, false)]
    [InlineData("MT004", "mt004-invalid", """
        public interface IQuery { IQuery FromSqlRaw(string sql); }
        public class Bad { public IQuery Run(IQuery q) => q.FromSqlRaw("SELECT 1"); }
        """, true)]
    public async Task InvalidConsumerFailsBuildWithExpectedAnalyzerDiagnostic(
        string expectedDiagnosticId,
        string scenarioName,
        string sourceCode,
        bool escalateInfoToError)
    {
        var (exitCode, output) = await CompileExternalConsumerAsync(scenarioName, sourceCode, escalateInfoToError);
        SaveReport($"{scenarioName}.log", output);

        Assert.NotEqual(0, exitCode);
        Assert.Contains(expectedDiagnosticId, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidConsumerPassesBuildWithZeroAnalyzerErrors()
    {
        const string validSource = """
            public interface IQuery
            {
                IQuery IgnoreQueryFilters(string[] filterNames);
                int ExecuteDeleteForTenantAsync();
            }
            public interface ITenantCache {}
            public class Good
            {
                public ITenantCache? Cache { get; set; }
                public int Run(IQuery q)
                {
                    _ = q.IgnoreQueryFilters(["SoftDeleteFilter"]);
                    return q.ExecuteDeleteForTenantAsync();
                }
            }
            """;

        var (exitCode, output) = await CompileExternalConsumerAsync("valid-consumer", validSource, escalateMt004: true);
        SaveReport("valid-consumer.log", output);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("MT001", output, StringComparison.Ordinal);
        Assert.DoesNotContain("MT002", output, StringComparison.Ordinal);
        Assert.DoesNotContain("MT003", output, StringComparison.Ordinal);
        Assert.DoesNotContain("MT004", output, StringComparison.Ordinal);
    }

    private static async Task<(int ExitCode, string Output)> CompileExternalConsumerAsync(
        string scenarioName,
        string sourceCode,
        bool escalateMt004)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"mt-conformance-{scenarioName}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var nugetConfig = $"""
                <?xml version="1.0" encoding="utf-8"?>
                <configuration>
                  <packageSources>
                    <clear />
                    <add key="LocalFeed" value="{LocalFeedPath}" />
                  </packageSources>
                </configuration>
                """;
            await File.WriteAllTextAsync(Path.Combine(tempDir, "nuget.config"), nugetConfig);

            var editorConfig = escalateMt004
                ? """
                  is_global = true
                  dotnet_diagnostic.MT004.severity = error
                  """
                : "is_global = true";
            await File.WriteAllTextAsync(Path.Combine(tempDir, ".editorconfig"), editorConfig);

            var csproj = $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="MultiTenantSaas.Analyzers" Version="{PackageVersion}" PrivateAssets="all" />
                  </ItemGroup>
                </Project>
                """;
            await File.WriteAllTextAsync(Path.Combine(tempDir, "Consumer.csproj"), csproj);
            await File.WriteAllTextAsync(Path.Combine(tempDir, "Consumer.cs"), sourceCode);

            // Use an isolated global-packages cache folder per run so cached old versions can never mask issues.
            var isolatedPkgCache = Path.Combine(tempDir, ".nuget-cache");
            var psi = new ProcessStartInfo("dotnet", "build --nologo")
            {
                WorkingDirectory = tempDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.Environment["NUGET_PACKAGES"] = isolatedPkgCache;

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet build.");
            var stdout = await proc.StandardOutput.ReadToEndAsync();
            var stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            return (proc.ExitCode, stdout + Environment.NewLine + stderr);
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private static void SaveReport(string fileName, string content)
    {
        Directory.CreateDirectory(ReportsDir);
        File.WriteAllText(Path.Combine(ReportsDir, fileName), content);
    }
}
