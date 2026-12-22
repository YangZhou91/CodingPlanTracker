namespace PlanMeter.Core.Updates;

/// <summary>Atomic, user-local version selection. The caller owns process launch. No existing binary is deleted.</summary>
public sealed class ManagedUpdateSelection(string root, ReleasePlatform platform = ReleasePlatform.LinuxX64)
{
    private readonly string _root = Path.GetFullPath(root);
    private string ExecutableName => platform == ReleasePlatform.WindowsX64 ? ReleaseUpdater.WindowsAssetName : "PlanMeter.Linux";

    public void Activate(InstalledUpdate update, Version current)
    {
        string relative = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(update.Executable)))!;
        if (!TryVersion(relative,out var version) || version != update.Version || version <= current ||
            Path.GetFullPath(update.Executable) != Path.Combine(_root,relative,ExecutableName) ||
            !File.Exists(update.Executable))
            throw new InvalidDataException("Invalid staged update.");
        string temp = Path.Combine(_root, ".current-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(temp,relative);
            File.Move(temp,Path.Combine(_root,"current"),true);
        }
        finally { if(File.Exists(temp)) File.Delete(temp); }
    }

    public InstalledUpdate? FindNewer(Version current)
    {
        string marker=Path.Combine(_root,"current");
        if(!File.Exists(marker)) return null;
        string relative=File.ReadAllText(marker).Trim();
        if(!TryVersion(relative,out var version) || version<=current) return null;
        string executable=Path.Combine(_root,relative,ExecutableName);
        return File.Exists(executable)?new(version,executable):null;
    }

    private static bool TryVersion(string relative,out Version version)
    {
        version=new(0,0,0);
        int index=relative.LastIndexOf('-');
        return index>0 && Guid.TryParseExact(relative[(index+1)..],"N",out _) &&
            ReleaseUpdater.ParseStableTag(relative[..index],out version) && version.ToString(3)==relative[..index];
    }
}
