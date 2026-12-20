using System.Text.Json;
using MultiTenantSaas.Abstractions.Primitives;
using MultiTenantSaas.Core.Primitives;

namespace MultiTenantSaas.UnitTests;

public sealed class PrimitivesTests
{
    [Fact]
    public void UuidV7Generator_CreatesNonEmptyVersion7TenantIds()
    {
        var generator = new UuidV7TenantIdGenerator();

        var id1 = generator.NewId();
        var id2 = generator.NewId();

        Assert.False(id1.IsEmpty);
        Assert.NotEqual(id1, id2);
        Assert.Equal(7, id1.Value.Version);
        Assert.Equal(7, id2.Value.Version);
    }

    [Fact]
    public async Task UuidV7Generator_ProducesMonotonicallyOrderedIdsAcrossMilliseconds()
    {
        var generator = new UuidV7TenantIdGenerator();

        var id1 = generator.NewId();
        await Task.Delay(5);
        var id2 = generator.NewId();
        await Task.Delay(5);
        var id3 = generator.NewId();

        Assert.True(id1 < id2, $"Expected {id1} < {id2}");
        Assert.True(id2 < id3, $"Expected {id2} < {id3}");
    }

    [Fact]
    public void TenantId_RejectsEmptyGuid_AndRoundTripsJson()
    {
        Assert.Throws<ArgumentException>(() => TenantId.From(Guid.Empty));
        Assert.False(TenantId.TryParse(Guid.Empty.ToString(), null, out _));

        var id = new UuidV7TenantIdGenerator().NewId();
        var json = JsonSerializer.Serialize(id);
        var restored = JsonSerializer.Deserialize<TenantId>(json);
        Assert.Equal(id, restored);
    }

    [Theory]
    [InlineData("acme-corp", true, "acme-corp")]
    [InlineData("  Acme-123  ", true, "acme-123")]
    [InlineData("ab", false, "")]
    [InlineData("-acme", false, "")]
    [InlineData("acme-", false, "")]
    [InlineData("acme_corp", false, "")]
    [InlineData("admin", false, "")]
    [InlineData("platform", false, "")]
    [InlineData("api", false, "")]
    public void TenantSlug_ValidatesAndNormalizes(string input, bool expectedValid, string expectedNormalized)
    {
        var valid = TenantSlug.TryParse(input, null, out var slug);
        Assert.Equal(expectedValid, valid);
        if (expectedValid)
        {
            Assert.Equal(expectedNormalized, slug.Value);
        }
    }
}
