using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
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
    [Fact]
    public void Windows_uses_full_height_sidebar_without_horizontal_titlebar()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName,"src","PlanMeter.App","SettingsWindow.xaml"))) dir=dir.Parent;
        Assert.NotNull(dir);
        var doc=XDocument.Load(Path.Combine(dir!.FullName,"src","PlanMeter.App","SettingsWindow.xaml"));
        XNamespace x="http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace w="http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var root=doc.Root!;
        var grid=Assert.Single(root.Elements(w+"Grid"));
        Assert.Null(grid.Element(w+"Grid.RowDefinitions"));
        Assert.Contains(root.Descendants(),n=>(string?)n.Attribute(x+"Name")=="SelectionMarker");
        var rail=Assert.Single(grid.Elements().Where(n=>(string?)n.Attribute(x+"Name")=="SettingsRail"));
        Assert.Contains(rail.Descendants(),n=>(string?)n.Attribute(x+"Name")=="RailBrand");
        Assert.Contains(rail.Descendants(),n=>(string?)n.Attribute(x+"Name")=="PageNavigation");
        var chrome=Assert.Single(root.Descendants().Where(n=>n.Name.LocalName=="WindowChrome"));
        Assert.Equal("0",(string?)chrome.Attribute("CaptionHeight"));
        Assert.Equal("0",(string?)chrome.Attribute("GlassFrameThickness"));
        Assert.Equal("6",(string?)chrome.Attribute("ResizeBorderThickness"));
        Assert.Equal("10",(string?)chrome.Attribute("CornerRadius"));
        var controls=Assert.Single(grid.Descendants().Where(n=>(string?)n.Attribute(x+"Name")=="WindowControls"));
        Assert.False(rail.Descendants().Contains(controls));
        Assert.Contains(controls.Descendants(),n=>(string?)n.Attribute("Click")=="CloseButton_Click");
        Assert.Contains(controls.Descendants(),n=>(string?)n.Attribute("Click")=="MinimizeButton_Click");
    }
}
