namespace PlanMeter.Core.Presentation;

/// <summary>Shared presentation contract; intentionally not persisted.</summary>
public enum SettingsPage { Providers, General, Network, Updates }

public static class SettingsPresentation
{
    public static IReadOnlyList<SettingsPage> Pages { get; } =
        Array.AsReadOnly(new[] { SettingsPage.Providers, SettingsPage.General, SettingsPage.Network, SettingsPage.Updates });

    public static string Description(SettingsPage page) => page switch
    {
        SettingsPage.Providers => "Choose what appears in your usage meter and manage connections.",
        SettingsPage.General => "Adjust refresh frequency, startup behavior and application appearance.",
        SettingsPage.Network => "Configure the HTTP proxy for services that need it.",
        SettingsPage.Updates => "Check for new releases and install verified updates.",
        _ => throw new ArgumentOutOfRangeException(nameof(page))
    };

    public static string Glyph(SettingsPage page) => page switch
    {
        SettingsPage.Providers => "▦", SettingsPage.General => "☷",
        SettingsPage.Network => "◎", SettingsPage.Updates => "↻",
        _ => throw new ArgumentOutOfRangeException(nameof(page))
    };

    // Separate from the widget's existing theme tokens.
    public static IReadOnlyDictionary<string, string> Palette(bool dark) =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Surface"] = dark ? "#17232E" : "#FFFFFF",
            ["Rail"] = dark ? "#202E3A" : "#F3F6F8",
            ["Panel"] = dark ? "#23333F" : "#F7F9FB",
            ["Border"] = dark ? "#3A4D5B" : "#DDE4E9",
            ["Ink"] = dark ? "#EDF4F7" : "#142636",
            ["Muted"] = dark ? "#ACBEC9" : "#607284",
            ["Accent"] = dark ? "#0B8172" : "#087F70",
            ["AccentTint"] = dark ? "#254941" : "#E0F1ED",
            ["AccentText"] = dark ? "#97E2D3" : "#086B60",
            ["TrackOff"] = dark ? "#536773" : "#D7E0E6",
            ["Disabled"] = dark ? "#81939E" : "#A1ADB6",
            ["White"] = "#FFFFFF"
        };
}
