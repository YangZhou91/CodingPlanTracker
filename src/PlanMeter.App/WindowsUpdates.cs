using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using PlanMeter.Core.Updates;

namespace PlanMeter.App;

internal static class WindowsUpdates
{
    private static readonly HttpClient Client = ReleaseUpdater.CreateClient();
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PlanMeter","versions-win-x64");
    private static readonly ManagedUpdateSelection Selection = new(Root,ReleasePlatform.WindowsX64);
    private static readonly SemaphoreSlim Gate = new(1,1);
    internal static Version Current
    {
        get
        {
            var v=Assembly.GetExecutingAssembly().GetName().Version??new Version(0,0,0);
            return new(v.Major,v.Minor,Math.Max(v.Build,0));
        }
    }
    internal static bool Supported => RuntimeInformation.ProcessArchitecture == Architecture.X64;
    internal static ReleaseCheckResult? LatestCheck {get;private set;}
    internal static ReleaseUpdate? Available => LatestCheck?.Available;
    internal static event Action? Changed;
    internal static async Task<ReleaseUpdate?> CheckAsync(CancellationToken ct)
    {
        if(!Supported)return null;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await Gate.WaitAsync(timeout.Token);
        try
        {
            LatestCheck=await new ReleaseUpdater(Client,ReleasePlatform.WindowsX64).CheckReleaseAsync(Current,timeout.Token);
            Changed?.Invoke();
            return Available;
        }
        catch { LatestCheck=null; Changed?.Invoke(); throw; }
        finally{Gate.Release();}
    }
    internal static async Task InstallAndStartAsync(ReleaseUpdate update,CancellationToken ct)
    {
        if(!Supported || update.Version<=Current)throw new InvalidOperationException("No supported newer release.");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var installed=await new ReleaseUpdater(Client,ReleasePlatform.WindowsX64).StageAsync(update,Root,timeout.Token);
        using var next=Start(installed.Executable,Environment.ProcessId);
        Selection.Activate(installed,Current);
    }
    internal static bool TryRedirect()
    {
        try
        {
            var next=Selection.FindNewer(Current);
            if(next is null)return false;
            using var child=Start(next.Executable,null);
            return true;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception){return false;}
    }
    internal static async Task WaitForOldProcessAsync(string[] args)
    {
        var item=args.FirstOrDefault(x=>x.StartsWith("--wait-for-exit=",StringComparison.Ordinal));
        if(item is null || !int.TryParse(item["--wait-for-exit=".Length..],out int pid) || pid==Environment.ProcessId)return;
        try
        {
            using var old=Process.GetProcessById(pid);
            // Do not kill the previous instance. If it does not exit, normal
            // named-mutex handling below prevents a second widget.
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await old.WaitForExitAsync(timeout.Token);
        }
        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException or OperationCanceledException){}
    }
    private static Process Start(string executable,int? previous)
    {
        var start=new ProcessStartInfo(executable){UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(executable)!};
        start.ArgumentList.Add("--managed-update");
        if(previous is int pid)start.ArgumentList.Add($"--wait-for-exit={pid}");
        return Process.Start(start)??throw new IOException("Cannot launch updated PlanMeter.");
    }
}
