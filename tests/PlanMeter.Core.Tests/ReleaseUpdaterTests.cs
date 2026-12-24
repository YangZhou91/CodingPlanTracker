using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using PlanMeter.Core.Updates;
using Xunit;

namespace PlanMeter.Core.Tests;

public sealed class ReleaseUpdaterTests : IDisposable
{
    private const string GoodUrl = "https://github.com/YangZhou91/CodingPlanTracker/releases/download/v1.2.3/PlanMeter-linux-x64.zip";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pm-update-" + Guid.NewGuid().ToString("N"));
    private sealed class Handler(Func<HttpRequestMessage,HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(response(request));
        }
    }
    private static HttpResponseMessage Metadata(byte[] bytes,string tag="v1.2.3",string url=GoodUrl,bool pre=false,string? digest=null,string asset=ReleaseUpdater.AssetName,object? notes=null)
        => new(HttpStatusCode.OK) { Content=new StringContent(JsonSerializer.Serialize(new
        {
            draft=false, prerelease=pre, tag_name=tag, body=notes, assets=new[]{new {
            name=asset, size=bytes.Length, browser_download_url=url, digest=digest ?? "sha256:"+Convert.ToHexString(SHA256.HashData(bytes))
            }}
        })) };
    private static byte[] Package(string? malicious=null,bool symlink=false)
    {
        using var mem=new MemoryStream();
        using(var zip=new ZipArchive(mem,ZipArchiveMode.Create,true))
        {
            foreach(var name in new[]{"PlanMeter.Linux","PlanMeter.Linux.dll","PlanMeter.Linux.runtimeconfig.json","planmeter-version.txt"}.Concat(malicious is null ? [] : new[]{malicious}))
            {
                var e=zip.CreateEntry(name);
                if(symlink && name==malicious)e.ExternalAttributes=unchecked((int)0xA0000000);
                using var w=new StreamWriter(e.Open());w.Write(name=="planmeter-version.txt"?"1.2.3":"synthetic");
            }
        }
        return mem.ToArray();
    }
    private static ReleaseUpdate Update(byte[] bytes,string? digest=null) => new(new Version(1,2,3),new Uri(GoodUrl),bytes.Length,digest??Convert.ToHexString(SHA256.HashData(bytes)));
    [Fact] public async Task Finds_new_stable_version_without_authorization()
    {
        var package=Package();using var http=new HttpClient(new Handler(r=>{Assert.Equal("api.github.com",r.RequestUri!.Host);return Metadata(package);}));
        var available=await new ReleaseUpdater(http).CheckAsync(new Version(1,2,2));
        Assert.Equal(new Version(1,2,3),available!.Version);Assert.Equal(package.Length,available.Bytes);
    }
    [Theory]
    [InlineData(ReleasePlatform.WindowsX64)]
    [InlineData(ReleasePlatform.LinuxX64)]
    public async Task Release_notes_match_the_verified_platform_update(ReleasePlatform platform)
    {
        const string body="## Fixes\n- 中文 release notes\n<script>alert('inert')</script>";
        string asset=platform==ReleasePlatform.WindowsX64?ReleaseUpdater.WindowsAssetName:ReleaseUpdater.AssetName;
        string url=$"https://github.com/YangZhou91/CodingPlanTracker/releases/download/v1.2.3/{asset}";
        using var http=new HttpClient(new Handler(_=>Metadata(Package(),url:url,asset:asset,notes:body)));
        var result=await new ReleaseUpdater(http,platform).CheckReleaseAsync(new Version(1,2,2));
        Assert.Equal(new Version(1,2,3),result.LatestVersion);
        Assert.Equal("Release notes · v1.2.3",result.NotesTitle);
        Assert.Equal(body,result.NotesText);
        Assert.Equal(platform,result.Available!.Platform);
    }
    [Theory]
    [InlineData("1.2.3")]
    [InlineData("1.3.0")]
    public async Task Up_to_date_or_newer_local_version_still_shows_latest_published_notes(string current)
    {
        using var http=new HttpClient(new Handler(_=>Metadata(Package(),notes:"Changes")));
        var result=await new ReleaseUpdater(http).CheckReleaseAsync(Version.Parse(current));
        Assert.Null(result.Available);
        Assert.Equal(new Version(1,2,3),result.LatestVersion);
        Assert.Equal("Changes",result.NotesText);
    }
    [Theory]
    [InlineData("null")]
    [InlineData("123")]
    [InlineData("{}")]
    [InlineData("\"   \"")]
    public async Task Optional_or_wrong_type_notes_do_not_block_valid_updates(string value)
    {
        using var json=JsonDocument.Parse(value);
        using var http=new HttpClient(new Handler(_=>Metadata(Package(),notes:json.RootElement)));
        var result=await new ReleaseUpdater(http).CheckReleaseAsync(new Version(1,2,2));
        Assert.NotNull(result.Available);
        Assert.Equal("No release notes published.",result.NotesText);
    }
    [Fact] public async Task Missing_notes_property_does_not_block_a_valid_update()
    {
        using var fixture=Metadata(Package());
        string data=(await fixture.Content.ReadAsStringAsync()).Replace("\"body\":null,", "");
        using var http=new HttpClient(new Handler(_=>new(HttpStatusCode.OK){Content=new StringContent(data)}));
        var result=await new ReleaseUpdater(http).CheckReleaseAsync(new Version(1,2,2));
        Assert.NotNull(result.Available);
        Assert.Equal("No release notes published.",result.NotesText);
    }
    [Fact] public async Task Long_notes_truncate_without_splitting_unicode()
    {
        var body=new string('x',15999)+"😀tail";
        using var http=new HttpClient(new Handler(_=>Metadata(Package(),notes:body)));
        var result=await new ReleaseUpdater(http).CheckReleaseAsync(new Version(1,2,2));
        Assert.StartsWith(new string('x',15999)+"\n",result.NotesText);
        Assert.Contains("truncated",result.NotesText);
        Assert.DoesNotContain("tail",result.NotesText);
        Assert.NotNull(result.Available);
    }
    [Fact] public async Task Unstable_release_does_not_show_notes()
    {
        using var http=new HttpClient(new Handler(_=>Metadata(Package(),pre:true,notes:"Prerelease")));
        var result=await new ReleaseUpdater(http).CheckReleaseAsync(new Version(1,2,2));
        Assert.Null(result.LatestVersion);
        Assert.Null(result.Available);
        Assert.Equal("No stable release found.",result.NotesText);
    }
    [Fact] public async Task Notes_do_not_bypass_invalid_asset_metadata()
    {
        using var http=new HttpClient(new Handler(_=>Metadata(Package(),digest:"invalid",notes:"Informational only")));
        await Assert.ThrowsAsync<InvalidDataException>(()=>new ReleaseUpdater(http).CheckReleaseAsync(new Version(1,2,2)));
    }
    [Theory]
    [InlineData("v1.2.2",false)]
    [InlineData("v1.2.3",true)]
    [InlineData("v1.2.3-beta",false)]
    [InlineData("invalid",false)]
    public async Task Rejects_old_or_unstable(string tag,bool pre)
    {
        using var http=new HttpClient(new Handler(_=>Metadata(Package(),tag,pre:pre)));
        Assert.Null(await new ReleaseUpdater(http).CheckAsync(new Version(1,2,2)));
    }
    [Fact] public async Task No_release_is_not_error()
    {
        using var http=new HttpClient(new Handler(_=>new(HttpStatusCode.NotFound)));
        Assert.Null(await new ReleaseUpdater(http).CheckAsync(new Version(1,2,2)));
    }
    [Theory]
    [InlineData("https://evil.example/PlanMeter-linux-x64.zip","sha256:0000000000000000000000000000000000000000000000000000000000000000","PlanMeter-linux-x64.zip")]
    [InlineData(GoodUrl,"","PlanMeter-linux-x64.zip")]
    [InlineData(GoodUrl,"sha256:0000000000000000000000000000000000000000000000000000000000000000","PlanMeter.exe")]
    public async Task Rejects_invalid_metadata(string url,string digest,string asset)
    {
        using var http=new HttpClient(new Handler(_=>Metadata(Package(),url:url,digest:digest,asset:asset)));
        await Assert.ThrowsAsync<InvalidDataException>(()=>new ReleaseUpdater(http).CheckAsync(new Version(1,2,2)));
    }
    [Fact] public async Task Verified_update_stages_separately_and_preserves_existing_binary()
    {
        Directory.CreateDirectory(_root);File.WriteAllText(Path.Combine(_root,"old"),"original");
        var bytes=Package();
        using var http=new HttpClient(new Handler(r=>{
            if(r.RequestUri!.Host=="github.com")
            {var redirect=new HttpResponseMessage(HttpStatusCode.Found);redirect.Headers.Location=new Uri("https://release-assets.githubusercontent.com/fixture");return redirect;}
            return new(HttpStatusCode.OK){Content=new ByteArrayContent(bytes)};
        }));
        var installed=await new ReleaseUpdater(http).StageAsync(Update(bytes),_root);
        Assert.Equal("synthetic",File.ReadAllText(installed.Executable));
        Assert.Equal("original",File.ReadAllText(Path.Combine(_root,"old")));
        Assert.Empty(Directory.GetDirectories(_root,".stage-*"));
        if(OperatingSystem.IsLinux())Assert.True(File.GetUnixFileMode(installed.Executable).HasFlag(UnixFileMode.UserExecute));
    }
    [Theory]
    [InlineData("../escape",false)]
    [InlineData("/outside",false)]
    [InlineData("link",true)]
    public async Task Rejects_archive_traversal_and_links(string entry,bool link)
    {
        var bytes=Package(entry,link);
        using var http=new HttpClient(new Handler(_=>new(HttpStatusCode.OK){Content=new ByteArrayContent(bytes)}));
        await Assert.ThrowsAsync<InvalidDataException>(()=>new ReleaseUpdater(http).StageAsync(Update(bytes),_root));
        Assert.Empty(Directory.GetDirectories(_root));
    }
    [Fact] public async Task Rejects_bad_hash_without_activating()
    {
        var bytes=Package();
        using var http=new HttpClient(new Handler(_=>new(HttpStatusCode.OK){Content=new ByteArrayContent(bytes)}));
        await Assert.ThrowsAsync<InvalidDataException>(()=>new ReleaseUpdater(http).StageAsync(Update(bytes,new string('0',64)),_root));
        Assert.Empty(Directory.GetDirectories(_root));
    }
    [Fact] public async Task Rejects_untrusted_redirect_before_request()
    {
        var bytes=Package();int calls=0;
        using var http=new HttpClient(new Handler(_=>{calls++;var r=new HttpResponseMessage(HttpStatusCode.Found);r.Headers.Location=new Uri("https://evil.example/x");return r;}));
        await Assert.ThrowsAsync<InvalidDataException>(()=>new ReleaseUpdater(http).StageAsync(Update(bytes),_root));
        Assert.Equal(1,calls);Assert.Empty(Directory.GetDirectories(_root));
    }
    [Fact] public async Task Cancellation_cleans_staging()
    {
        var bytes=Package();using var cts=new CancellationTokenSource();cts.Cancel();
        using var http=new HttpClient(new Handler(_=>throw new Exception("unexpected network")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>new ReleaseUpdater(http).StageAsync(Update(bytes),_root,cts.Token));
        Assert.Empty(Directory.GetDirectories(_root));
    }
    [Fact] public async Task Activation_is_atomic_and_only_selects_a_newer_staged_version()
    {
        var bytes=Package();
        using var http=new HttpClient(new Handler(_=>new(HttpStatusCode.OK){Content=new ByteArrayContent(bytes)}));
        var staged=await new ReleaseUpdater(http).StageAsync(Update(bytes),_root);
        var selection=new ManagedUpdateSelection(_root);
        var old=new Version(1,2,2);
        Assert.Null(selection.FindNewer(old));
        selection.Activate(staged,old);
        Assert.Equal(staged,selection.FindNewer(old));
        Assert.Null(selection.FindNewer(new Version(1,2,3)));
        Assert.Throws<InvalidDataException>(()=>selection.Activate(staged,new Version(1,2,4)));
        Assert.Equal(staged,selection.FindNewer(old));
        Assert.Empty(Directory.GetFiles(_root,".current-*"));
    }
    [Fact] public void Malformed_selection_cannot_escape_root()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root,"current"),"../1.2.3-"+Guid.NewGuid().ToString("N"));
        Assert.Null(new ManagedUpdateSelection(_root).FindNewer(new Version(1,2,2)));
    }
    [Fact] public async Task Incomplete_download_never_stages()
    {
        var bytes=Package();
        using var http=new HttpClient(new Handler(_=>new(HttpStatusCode.OK){Content=new ByteArrayContent(bytes[..^1])}));
        await Assert.ThrowsAsync<InvalidDataException>(()=>new ReleaseUpdater(http).StageAsync(Update(bytes),_root));
        Assert.Empty(Directory.GetDirectories(_root));
    }
    [Fact] public async Task Windows_asset_is_discovered_verified_and_activated_without_touching_old_exe()
    {
        const string url="https://github.com/YangZhou91/CodingPlanTracker/releases/download/v1.2.3/PlanMeter.exe";
        byte[] bytes=[0x4d,0x5a,1,2,3,4];
        using var http=new HttpClient(new Handler(r=>r.RequestUri!.Host=="api.github.com"
            ?Metadata(bytes,url:url,asset:"PlanMeter.exe")
            :new(HttpStatusCode.OK){Content=new ByteArrayContent(bytes)}));
        Directory.CreateDirectory(_root);
        string old=Path.Combine(_root,"old.exe");File.WriteAllText(old,"original");
        var updater=new ReleaseUpdater(http,ReleasePlatform.WindowsX64);
        var release=await updater.CheckAsync(new Version(1,2,2));
        Assert.Equal(ReleasePlatform.WindowsX64,release!.Platform);
        var result=await updater.StageAsync(release,_root);
        Assert.Equal("PlanMeter.exe",Path.GetFileName(result.Executable));
        Assert.Equal(bytes,File.ReadAllBytes(result.Executable));Assert.Equal("original",File.ReadAllText(old));
        var selection=new ManagedUpdateSelection(_root,ReleasePlatform.WindowsX64);
        selection.Activate(result,new Version(1,2,2));
        Assert.Equal(result,selection.FindNewer(new Version(1,2,2)));
    }
    [Fact] public async Task Rejects_wrong_platform_asset()
    {
        var bytes=Package();
        using var http=new HttpClient(new Handler(_=>Metadata(bytes)));
        var updater=new ReleaseUpdater(http,ReleasePlatform.WindowsX64);
        await Assert.ThrowsAsync<InvalidDataException>(()=>updater.CheckAsync(new Version(1,2,2)));
        await Assert.ThrowsAsync<InvalidDataException>(()=>updater.StageAsync(Update(bytes),_root));
    }
    public void Dispose(){if(Directory.Exists(_root))Directory.Delete(_root,true);}
}
