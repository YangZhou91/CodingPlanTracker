using System.Linq;
using PlanMeter.Core.Presentation;
using Xunit;

namespace PlanMeter.Core.Tests;

public sealed class SettingsPresentationTests
{
    [Fact]
    public void Approved_page_order_is_stable()
    {
        Assert.Equal(new[]{SettingsPage.Providers,SettingsPage.General,SettingsPage.Network,SettingsPage.Updates}, SettingsPresentation.Pages);
        Assert.Equal(4,SettingsPresentation.Pages.Select(SettingsPresentation.Description).Distinct().Count());
        Assert.Equal(4,SettingsPresentation.Pages.Select(SettingsPresentation.Glyph).Distinct().Count());
    }
    [Fact]
    public void Themes_have_identical_complete_tokens()
    {
        var light=SettingsPresentation.Palette(false);var dark=SettingsPresentation.Palette(true);
        Assert.Equal(light.Keys.OrderBy(x=>x),dark.Keys.OrderBy(x=>x));
        foreach(var key in new[]{"Surface","Rail","Panel","Border","Ink","Muted","Accent","AccentTint","AccentText","TrackOff","Disabled","White"})
        {
            Assert.Matches("^#[0-9A-F]{6}$",light[key]);
            Assert.Matches("^#[0-9A-F]{6}$",dark[key]);
        }
        Assert.NotEqual(light["Surface"],dark["Surface"]);Assert.NotEqual(light["Ink"],dark["Ink"]);
    }
}
