using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MultiTenantSaas.Abstractions.Primitives;

/// <summary>
/// Strongly typed tenant identifier backed by a <see cref="Guid"/> (UUIDv7 recommended).
/// Prevents accidentally mixing tenant identifiers with arbitrary GUIDs or strings.
/// </summary>
[JsonConverter(typeof(TenantIdJsonConverter))]
public readonly record struct TenantId(Guid Value) : IParsable<TenantId>, ISpanParsable<TenantId>, IComparable<TenantId>
{
    public static readonly TenantId Empty = new(Guid.Empty);

    public bool IsEmpty => Value == Guid.Empty;

    public static TenantId From(Guid value) =>
        value == Guid.Empty
            ? throw new ArgumentException("TenantId cannot be empty.", nameof(value))
            : new TenantId(value);

    public static TenantId Parse(string s, IFormatProvider? provider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(s);
        return From(Guid.Parse(s, provider));
    }

    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out TenantId result)
    {
        if (Guid.TryParse(s, provider, out var guid) && guid != Guid.Empty)
        {
            result = new TenantId(guid);
            return true;
        }

        result = Empty;
        return false;
    }

    public static TenantId Parse(ReadOnlySpan<char> s, IFormatProvider? provider = null) =>
        From(Guid.Parse(s, provider));

    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out TenantId result)
    {
        if (Guid.TryParse(s, provider, out var guid) && guid != Guid.Empty)
        {
            result = new TenantId(guid);
            return true;
        }

        result = Empty;
        return false;
    }

    public int CompareTo(TenantId other) => Value.CompareTo(other.Value);

    public static bool operator <(TenantId left, TenantId right) => left.CompareTo(right) < 0;
    public static bool operator <=(TenantId left, TenantId right) => left.CompareTo(right) <= 0;
    public static bool operator >(TenantId left, TenantId right) => left.CompareTo(right) > 0;
    public static bool operator >=(TenantId left, TenantId right) => left.CompareTo(right) >= 0;

    public override string ToString() => Value.ToString("D");

    private sealed class TenantIdJsonConverter : JsonConverter<TenantId>
    {
        public override TenantId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var raw = reader.GetString();
            if (!TryParse(raw, null, out var id))
            {
                throw new JsonException("Invalid or empty TenantId value.");
            }

            return id;
        }

        public override void Write(Utf8JsonWriter writer, TenantId value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Value.ToString("D"));
    }
}
