using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using PlanMeter.Core.Updates;
using Xunit;

namespace PlanMeter.Core.Tests;

public sealed class ReleasePackageFactAttribute : FactAttribute
{
    public ReleasePackageFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PLANMETER_UPDATE_PACKAGE")))
            Skip = "Requires explicit synthetic Linux release package path.";
    }
}

public sealed class ReleasePackageSmokeTests
{
    private sealed class ArchiveHandler(string package) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(File.OpenRead(package))});
    }

    [ReleasePackageFact]
    [Trait("Category","LinuxUpdatePackage")]
    public async Task Stage_actual_release_archive_and_launch_mock_without_credentials()
    {
        string package=Environment.GetEnvironmentVariable("PLANMETER_UPDATE_PACKAGE")!;
        string tag=Environment.GetEnvironmentVariable("PLANMETER_UPDATE_VERSION")??"0.1.0";
        Assert.True(ReleaseUpdater.ParseStableTag(tag,out var version));
        string digest;
        await using(var source=File.OpenRead(package)) digest=Convert.ToHexString(await SHA256.HashDataAsync(source));
        var release=new ReleaseUpdate(version,new Uri($"https://github.com/YangZhou91/CodingPlanTracker/releases/download/v{version.ToString(3)}/{ReleaseUpdater.AssetName}"),new FileInfo(package).Length,digest);
        string root=Path.Combine(Path.GetTempPath(),"pm-package-smoke-"+Guid.NewGuid().ToString("N"));
        using var client=new HttpClient(new ArchiveHandler(package));
        try
        {
            var staged=await new ReleaseUpdater(client).StageAsync(release,root);
            var selection=new ManagedUpdateSelection(root);
            var previous=new Version(0,0,0);
            selection.Activate(staged,previous);
            Assert.Equal(staged,selection.FindNewer(previous));
            var start=new ProcessStartInfo(staged.Executable){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true};
            start.ArgumentList.Add("--headless-smoke");
            start.Environment["XDG_CACHE_HOME"]=Path.Combine(root,"cache");
            using var process=Process.Start(start)!;
            var stdout=process.StandardOutput.ReadToEndAsync();
            var stderr=process.StandardError.ReadToEndAsync();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(75));
            try{await process.WaitForExitAsync(timeout.Token);}
            catch(OperationCanceledException){process.Kill(entireProcessTree:true);await process.WaitForExitAsync();throw;}
            Assert.True(process.ExitCode==0,await stderr);
            Assert.Contains("PLANMETER_SMOKE_OK",await stdout);
            Assert.Contains("mock_only=true",await stdout);
        }
        finally { if(Directory.Exists(root))Directory.Delete(root,true); }
    }
}
