using Avalonia;
using Avalonia.Headless;

namespace PlanMeter.Linux;

internal static class Program
{
    internal static bool Mock { get; private set; }
    internal static bool Smoke { get; private set; }
    internal static string? PreviewDirectory { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        Smoke = args.Contains("--smoke") || args.Contains("--headless-smoke");
        Mock = Smoke || args.Contains("--mock");
        int preview = Array.IndexOf(args, "--preview-dir");
        if (preview >= 0)
        {
            if (!args.Contains("--headless-smoke") || preview + 1 >= args.Length)
                throw new ArgumentException("Preview capture is allowed only with a mock headless smoke.");
            PreviewDirectory = Path.GetFullPath(args[preview + 1]);
            Directory.CreateDirectory(PreviewDirectory);
        }
        if (!Mock && !OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Use the existing WPF app on Windows; this is the Linux host.");
        if (!Mock && !args.Contains("--no-update") && !args.Contains("--wait-for-instance") && DesktopUpdates.TryRedirect()) return 0;
        using var instance = Mock ? null : AcquireInstanceLock(args.Contains("--wait-for-instance"));
        var builder = AppBuilder.Configure<DesktopApp>();
        if (args.Contains("--headless-smoke"))
            builder.UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
        else
            builder.UsePlatformDetect();
        return builder.StartWithClassicDesktopLifetime(Array.Empty<string>());
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static FileStream AcquireInstanceLock(bool wait)
    {
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlanMeter");
        Directory.CreateDirectory(directory);
        DateTime until = DateTime.UtcNow.AddSeconds(wait ? 30 : 0);
        do
        {
            FileStream? stream = null;
            try
            {
                stream = new FileStream(Path.Combine(directory, "linux-instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                stream.Lock(0,1); return stream;
            }
            catch (IOException)
            {
                stream?.Dispose();
                if (!wait || DateTime.UtcNow >= until) break;
                Thread.Sleep(100);
            }
        } while (true);
        throw new InvalidOperationException("PlanMeter is already running or the instance lock is unavailable.");
    }
}
