using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace MultiTenantSaas.Analyzers;

/// <summary>
/// Roslyn compile-time guardrails preventing common multi-tenant isolation mistakes (Phase 6):
/// MT001: Direct IgnoreQueryFilters() call without documented bypass / named filter check.
/// MT002: Direct IMemoryCache / IDistributedCache reference instead of ITenantCache.
/// MT003: Direct ExecuteUpdate/ExecuteDelete call instead of tenant-enforced bulk helpers.
/// MT004: Direct FromSqlRaw/ExecuteSqlRaw call requiring documented DB RLS boundary review.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MultiTenantIsolationAnalyzer : DiagnosticAnalyzer
{
    public const string IgnoreQueryFiltersId = "MT001";
    public const string RawCacheUsageId = "MT002";
    public const string DirectBulkOperationId = "MT003";
    public const string RawSqlUsageId = "MT004";

    private static readonly DiagnosticDescriptor IgnoreQueryFiltersRule = new(
        id: IgnoreQueryFiltersId,
        title: "Avoid unguarded IgnoreQueryFilters() calls",
        messageFormat: "Calling '{0}()' may disable TenantFilter and leak cross-tenant data; use named filter disabling or an audited BypassGrant",
        category: "MultiTenantSaas.Security",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor RawCacheUsageRule = new(
        id: RawCacheUsageId,
        title: "Use ITenantCache instead of raw cache abstractions",
        messageFormat: "Direct usage of '{0}' risks cross-tenant cache collisions and bypasses per-tenant quotas; inject ITenantCache instead",
        category: "MultiTenantSaas.Security",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor DirectBulkOperationRule = new(
        id: DirectBulkOperationId,
        title: "Use tenant-enforced bulk helpers instead of direct ExecuteUpdate/ExecuteDelete",
        messageFormat: "'{0}' bypasses SaveChangesInterceptor; use ExecuteUpdateForTenantAsync / ExecuteDeleteForTenantAsync alongside DB RLS",
        category: "MultiTenantSaas.Security",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor RawSqlUsageRule = new(
        id: RawSqlUsageId,
        title: "Raw SQL requires documented database-level RLS boundary",
        messageFormat: "'{0}' bypasses EF Core query filters; ensure SQL Server RLS SESSION_CONTEXT or documented provider isolation covers this query",
        category: "MultiTenantSaas.Security",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(IgnoreQueryFiltersRule, RawCacheUsageRule, DirectBulkOperationRule, RawSqlUsageRule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterSyntaxNodeAction(AnalyzeInvocation, SyntaxKind.InvocationExpression);
        context.RegisterSyntaxNodeAction(AnalyzeIdentifierName, SyntaxKind.IdentifierName);
    }

    private static void AnalyzeInvocation(SyntaxNodeAnalysisContext context)
    {
        var invocation = (InvocationExpressionSyntax)context.Node;
        string? methodName = invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            IdentifierNameSyntax id => id.Identifier.ValueText,
            _ => null
        };

        if (methodName is null)
        {
            return;
        }

        if (string.Equals(methodName, "IgnoreQueryFilters", StringComparison.Ordinal))
        {
            // Named query filter call with arguments is allowed by default; parameterless disables ALL filters (including TenantFilter!).
            if (invocation.ArgumentList.Arguments.Count == 0)
            {
                context.ReportDiagnostic(Diagnostic.Create(IgnoreQueryFiltersRule, invocation.GetLocation(), methodName));
            }

            return;
        }

        if (methodName is "ExecuteUpdate" or "ExecuteUpdateAsync" or "ExecuteDelete" or "ExecuteDeleteAsync")
        {
            context.ReportDiagnostic(Diagnostic.Create(DirectBulkOperationRule, invocation.GetLocation(), methodName));
            return;
        }

        if (methodName is "FromSqlRaw" or "ExecuteSqlRaw" or "ExecuteSqlRawAsync")
        {
            context.ReportDiagnostic(Diagnostic.Create(RawSqlUsageRule, invocation.GetLocation(), methodName));
        }
    }

    private static void AnalyzeIdentifierName(SyntaxNodeAnalysisContext context)
    {
        var identifier = (IdentifierNameSyntax)context.Node;
        var name = identifier.Identifier.ValueText;
        if (name is not ("IMemoryCache" or "IDistributedCache"))
        {
            return;
        }

        // Unwrap nullable / qualified type syntax so `IMemoryCache?` and `Namespace.IMemoryCache` are caught.
        var parent = identifier.Parent;
        while (parent is NullableTypeSyntax or QualifiedNameSyntax)
        {
            parent = parent.Parent;
        }

        if (parent is ParameterSyntax or PropertyDeclarationSyntax or VariableDeclarationSyntax)
        {
            context.ReportDiagnostic(Diagnostic.Create(RawCacheUsageRule, identifier.GetLocation(), name));
        }
    }
}
