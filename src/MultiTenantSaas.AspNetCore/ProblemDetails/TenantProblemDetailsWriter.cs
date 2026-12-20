using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace MultiTenantSaas.AspNetCore.ProblemDetails;

/// <summary>
/// Writes sanitized RFC 9457 ProblemDetails responses for tenant resolution, status, authorization,
/// and rate-limiting failures without leaking internal state or cross-tenant metadata.
/// </summary>
public static class TenantProblemDetailsWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task WriteAsync(
        HttpContext httpContext,
        int statusCode,
        string code,
        string title,
        string detail,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        httpContext.Response.StatusCode = statusCode;
        httpContext.Response.ContentType = "application/problem+json";

        var payload = new
        {
            type = $"https://multitenantsaas.dev/errors/{code}",
            title,
            status = statusCode,
            detail,
            code,
            correlationId,
            instance = httpContext.Request.Path.Value
        };

        await JsonSerializer.SerializeAsync(httpContext.Response.Body, payload, JsonOptions, cancellationToken)
            .ConfigureAwait(false);
    }
}
