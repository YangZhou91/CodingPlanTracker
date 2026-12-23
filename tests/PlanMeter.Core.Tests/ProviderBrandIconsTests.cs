using System.Buffers.Binary;
using FluentAssertions;
using PlanMeter.Core.Presentation;
using Xunit;

namespace PlanMeter.Core.Tests;

public sealed class ProviderBrandIconsTests
{
    [Theory]
    [InlineData("zai",128)]
    [InlineData("grok",128)]
    [InlineData("opencode",128)]
    [InlineData("minimax",32)]
    [InlineData("codex",128)]
    [InlineData("commandcode",128)]
    public void Every_known_provider_has_valid_local_png_in_both_themes(string id,int size)
    {
        foreach (bool dark in new[]{false,true})
        {
            using var icon=ProviderBrandIcons.OpenPng(id,dark);
            icon.Should().NotBeNull();
            icon!.CanWrite.Should().BeFalse();
            byte[] header=new byte[24];
            icon.ReadExactly(header);
            header[..8].Should().Equal(new byte[]{137,80,78,71,13,10,26,10});
            header[12..16].Should().Equal("IHDR"u8.ToArray());
            BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16,4)).Should().Be(size);
            BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20,4)).Should().Be(size);
            icon.Length.Should().BeGreaterThan(100);
            using var again=ProviderBrandIcons.OpenPng(id,dark);
            again!.Position.Should().Be(0);
        }
    }

    [Theory]
    [InlineData("opencode")]
    [InlineData("codex")]
    [InlineData("commandcode")]
    public void Official_light_and_dark_variants_are_distinct(string id)
    {
        ProviderBrandIcons.Variant(id,false).Should().NotBe(ProviderBrandIcons.Variant(id,true));
        using var light=ProviderBrandIcons.OpenPng(id,false)!;
        using var dark=ProviderBrandIcons.OpenPng(id,true)!;
        using var a=new MemoryStream();using var b=new MemoryStream();
        light.CopyTo(a);dark.CopyTo(b);
        a.ToArray().SequenceEqual(b.ToArray()).Should().BeFalse();
    }

    [Theory]
    [InlineData("zai")]
    [InlineData("grok")]
    [InlineData("minimax")]
    public void Fixed_brand_tiles_remain_unchanged_across_themes(string id)
    {
        ProviderBrandIcons.Variant(id,false).Should().Be(ProviderBrandIcons.Variant(id,true));
    }

    [Fact]
    public void Unknown_provider_has_monogram_fallback_not_random_brand()
    {
        ProviderBrandIcons.Variant("future-provider",false).Should().BeNull();
        ProviderBrandIcons.OpenPng("future-provider",true).Should().BeNull();
    }
}
