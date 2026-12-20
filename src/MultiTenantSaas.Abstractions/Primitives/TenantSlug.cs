using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MultiTenantSaas.Abstractions.Primitives;

/// <summary>
/// Strongly typed, DNS-safe tenant slug used for subdomain and route resolution.
/// Normalized to lowercase ASCII [a-z0-9-], length 3..63, no leading/trailing hyphens, no reserved labels.
/// </summary>
[JsonConverter(typeof(TenantSlugJsonConverter))]
public readonly record struct TenantSlug : IParsable<TenantSlug>, IComparable<TenantSlug>
{
    public const int MinLength = 3;
    public const int MaxLength = 63;

    private static readonly HashSet<string> ReservedSlugs = new(StringComparer.Ordinal)
    {
        "admin", "api", "app", "auth", "control", "controlplane",
        "health", "internal", "localhost", "login", "metrics",
        "platform", "root", "static", "status", "system", "www"
    };

    private readonly string? _value;

    private TenantSlug(string normalized) => _value = normalized;

    public string Value => _value ?? string.Empty;

    public bool IsEmpty => string.IsNullOrEmpty(_value);

    public static TenantSlug Parse(string s, IFormatProvider? provider = null)
    {
        if (!TryParse(s, provider, out var slug))
        {
            throw new FormatException(
                $"Invalid TenantSlug '{s}'. Must be {MinLength}-{MaxLength} lowercase alphanumeric/hyphen characters, not start/end with '-', and not be reserved.");
        }

        return slug;
    }

    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out TenantSlug result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(s))
        {
            return false;
        }

        var normalized = s.Trim().ToLowerInvariant();
        if (normalized.Length is < MinLength or > MaxLength)
        {
            return false;
        }

        if (normalized[0] == '-' || normalized[^1] == '-')
        {
            return false;
        }

        foreach (var ch in normalized)
        {
            var isValid = (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-';
            if (!isValid)
            {
                return false;
            }
        }

        if (ReservedSlugs.Contains(normalized))
        {
            return false;
        }

        result = new TenantSlug(normalized);
        return true;
    }

    public int CompareTo(TenantSlug other) =>
        string.CompareOrdinal(Value, other.Value);

    public static bool operator <(TenantSlug left, TenantSlug right) => left.CompareTo(right) < 0;
    public static bool operator <=(TenantSlug left, TenantSlug right) => left.CompareTo(right) <= 0;
    public static bool operator >(TenantSlug left, TenantSlug right) => left.CompareTo(right) > 0;
    public static bool operator >=(TenantSlug left, TenantSlug right) => left.CompareTo(right) >= 0;

    public override string ToString() => Value;

    private sealed class TenantSlugJsonConverter : JsonConverter<TenantSlug>
    {
        public override TenantSlug Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var raw = reader.GetString();
            if (!TryParse(raw, null, out var slug))
            {
                throw new JsonException("Invalid TenantSlug value.");
            }

            return slug;
        }

        public override void Write(Utf8JsonWriter writer, TenantSlug value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Value);
    }
}
