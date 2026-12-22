using System.Text;

namespace PlanMeter.Core.Boot;

/// <summary>Per-user Freedesktop autostart entry; no shell, systemd service or privileged writes.</summary>
public sealed class XdgAutostartManager
{
    public const string EntryFileName = "planmeter.desktop";
    public const string InstalledLauncher = "/usr/bin/planmeter";
    private const string OwnerMarker = "X-PlanMeter-Owned=true";
    private readonly string _entryPath;
    private readonly Func<string?> _resolveExecutable;

    public XdgAutostartManager() : this(ResolveEntryPath(), ResolveExecutable) { }
    internal XdgAutostartManager(string entryPath, Func<string?> resolveExecutable)
    {
        _entryPath = entryPath;
        _resolveExecutable = resolveExecutable;
    }

    public string EntryPath => _entryPath;
    private static string ResolveEntryPath()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(config) || !Path.IsPathFullyQualified(config))
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(config, "autostart", EntryFileName);
    }
    private static string? ResolveExecutable()
    {
        if (File.Exists(InstalledLauncher)) return InstalledLauncher;
        var process = Environment.ProcessPath;
        return process is not null && Path.GetFileName(process) == "PlanMeter.Linux" ? process : null;
    }

    public bool IsEnabled
    {
        get
        {
            var lines = ReadOwnedEntry();
            return lines is not null && !lines.Any(x =>
                x.Trim().Equals("Hidden=true", StringComparison.OrdinalIgnoreCase) ||
                x.Trim().Equals("X-GNOME-Autostart-enabled=false", StringComparison.OrdinalIgnoreCase));
        }
    }

    private string[]? ReadOwnedEntry()
    {
        if (!File.Exists(_entryPath)) return null;
        var lines = File.ReadAllLines(_entryPath);
        if (!lines.Contains(OwnerMarker, StringComparer.Ordinal))
            throw new IOException("A different autostart entry already uses this filename.");
        return lines;
    }

    public void Enable()
    {
        _ = ReadOwnedEntry(); // Never replace a different app's entry.
        string? executable = _resolveExecutable();
        if (string.IsNullOrEmpty(executable) || !Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new InvalidOperationException("PlanMeter executable is not a stable, existing app launcher.");
        // Desktop-entry Exec is not a shell command. Restrict uncommon metacharacters
        // instead of building an unsafe escaped command. Paths with spaces and Unicode work.
        if (executable.IndexOfAny(['\\', '"', '$', '`', '%', '\r', '\n', '\0']) >= 0)
            throw new ArgumentException("The executable path cannot be safely represented in a desktop entry.");
        string? directory = Path.GetDirectoryName(_entryPath);
        if (string.IsNullOrEmpty(directory)) throw new IOException("Autostart location is unavailable.");
        Directory.CreateDirectory(directory);
        string contents = "[Desktop Entry]\nType=Application\nName=PlanMeter\nComment=LLM plan quota widget\n"
            + $"Exec=\"{executable}\"\nTerminal=false\nHidden=false\nX-GNOME-Autostart-enabled=true\n{OwnerMarker}\n";
        string temporary = Path.Combine(directory, $".planmeter-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, contents, new UTF8Encoding(false));
            File.Move(temporary, _entryPath, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public void Disable()
    {
        if (ReadOwnedEntry() is not null) File.Delete(_entryPath);
    }
}
