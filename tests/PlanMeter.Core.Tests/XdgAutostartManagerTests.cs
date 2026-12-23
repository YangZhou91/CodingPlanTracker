using PlanMeter.Core.Boot;
using Xunit;

namespace PlanMeter.Core.Tests;

public sealed class LinuxAutostartFactAttribute : FactAttribute
{
    public LinuxAutostartFactAttribute() { if (!OperatingSystem.IsLinux()) Skip = "Requires Linux desktop entry path semantics."; }
}

public sealed class XdgAutostartManagerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"planmeter-autostart-{Guid.NewGuid():N}");
    private string Entry => Path.Combine(_root,"autostart","planmeter.desktop");
    private string Executable => Path.Combine(_root,"Plan Meter","PlanMeter.Linux");
    private XdgAutostartManager Manager => new(Entry,()=>Executable);
    public XdgAutostartManagerTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Executable)!);
        File.WriteAllText(Executable,"fixture");
    }
    [LinuxAutostartFact] public void Default_is_disabled_and_disable_is_idempotent()
    {
        Assert.False(Manager.IsEnabled);
        Manager.Disable(); Manager.Disable();
        Assert.False(File.Exists(Entry));
    }
    [LinuxAutostartFact] public void Enable_writes_entry_for_space_path_and_survives_new_manager()
    {
        Manager.Enable();Manager.Enable();
        Assert.True(Manager.IsEnabled);
        Assert.Contains($"Exec=\"{Executable}\"",File.ReadAllText(Entry));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Entry)!));
        Manager.Disable();
        Assert.False(Manager.IsEnabled);
        Assert.False(File.Exists(Entry));
    }
    [LinuxAutostartFact] public void Disabled_entry_reflects_external_toggle()
    {
        Manager.Enable();File.WriteAllText(Entry,File.ReadAllText(Entry).Replace("Hidden=false","Hidden=true"));
        Assert.False(Manager.IsEnabled);
        Manager.Enable();Assert.True(Manager.IsEnabled);
    }
    [LinuxAutostartFact] public void Refuses_to_overwrite_or_remove_an_unowned_entry()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Entry)!);
        File.WriteAllText(Entry,"[Desktop Entry]\nName=Unrelated\n");
        Assert.Throws<IOException>(()=>Manager.Enable());
        Assert.Throws<IOException>(()=>Manager.Disable());
        Assert.Contains("Unrelated",File.ReadAllText(Entry));
    }
    [LinuxAutostartFact] public void Rejects_missing_or_unsafe_executable()
    {
        File.Delete(Executable);
        Assert.Throws<InvalidOperationException>(()=>Manager.Enable());
        if (!OperatingSystem.IsWindows())
        {
            string executable=Path.Combine(_root,"bad%f");
            File.WriteAllText(executable,"fixture");
            Assert.Throws<ArgumentException>(()=>new XdgAutostartManager(Entry,()=>executable).Enable());
        }
        Assert.False(File.Exists(Entry));
    }
    public void Dispose() { Directory.Delete(_root,true); }
}
