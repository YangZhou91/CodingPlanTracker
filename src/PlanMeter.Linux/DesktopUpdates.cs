using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using PlanMeter.Core.Updates;

namespace PlanMeter.Linux;

internal sealed class DesktopUpdates : IDisposable
{
    private readonly HttpClient _client = ReleaseUpdater.CreateClient();
    private readonly string _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlanMeter", "versions");
    internal static Version Current
    {
        get
        {
            Version v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0,0,0);
            return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
        }
    }
    internal static bool Supported => RuntimeInformation.ProcessArchitecture == Architecture.X64;
    internal async Task<ReleaseCheckResult> CheckAsync(CancellationToken ct)
    {
        if (!Supported) return new(null, "", null);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        return await new ReleaseUpdater(_client).CheckReleaseAsync(Current, timeout.Token);
    }

    internal async Task<InstalledUpdate> StageAsync(ReleaseUpdate release, CancellationToken ct)
    {
        if (!Supported || release.Version <= Current) throw new InvalidOperationException("Not a supported newer version.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        return await new ReleaseUpdater(_client).StageAsync(release, _root, timeout.Token);
    }

    internal void ActivateAndStart(InstalledUpdate update)
    {
        // New process waits for the old UI's process-wide lock; old binary remains untouched.
        using var next = Start(update.Executable);
        new ManagedUpdateSelection(_root).Activate(update,Current);
    }
    internal static bool TryRedirect()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlanMeter", "versions");
        try
        {
            var update = new ManagedUpdateSelection(root).FindNewer(Current);
            if (update is null) return false;
            using var next = Start(update.Executable);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return false; }
    }
    private static Process Start(string executable)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)! };
        start.ArgumentList.Add("--wait-for-instance");
        return Process.Start(start) ?? throw new IOException("Cannot launch the installed update.");
    }
    public void Dispose() => _client.Dispose();
}
