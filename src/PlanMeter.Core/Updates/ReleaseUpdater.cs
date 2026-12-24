using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PlanMeter.Core.Updates;

public enum ReleasePlatform { LinuxX64, WindowsX64 }
public sealed record ReleaseUpdate(Version Version, Uri DownloadUrl, long Bytes, string Sha256, ReleasePlatform Platform = ReleasePlatform.LinuxX64);
/// <summary>Latest stable release notes are informational only; the installable update remains separately validated.</summary>
public sealed record ReleaseCheckResult(Version? LatestVersion, string Notes, ReleaseUpdate? Available)
{
    public string NotesTitle => LatestVersion is { } version ? $"Release notes · v{version.ToString(3)}" : "Release notes";
    public string NotesText => LatestVersion is null ? "No stable release found." :
        string.IsNullOrWhiteSpace(Notes) ? "No release notes published." : Notes;
}
public sealed record InstalledUpdate(Version Version, string Executable);

/// <summary>Explicit release checks use a separate unauthenticated HTTP client. Provider tokens never enter this path.</summary>
public sealed class ReleaseUpdater(HttpClient client, ReleasePlatform platform = ReleasePlatform.LinuxX64)
{
    public const string AssetName = "PlanMeter-linux-x64.zip";
    public const string WindowsAssetName = "PlanMeter.exe";
    private string PlatformAsset => platform == ReleasePlatform.WindowsX64 ? WindowsAssetName : AssetName;
    private const string Repo = "YangZhou91/CodingPlanTracker";
    private const long MaxArchive = 350L * 1024 * 1024;
    private const long MaxExtracted = 800L * 1024 * 1024;
    private static readonly Uri Latest = new($"https://api.github.com/repos/{Repo}/releases/latest");

    public static HttpClient CreateClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false,
        Credentials = null
    }) { Timeout = TimeSpan.FromMinutes(5) };

    public static bool ParseStableTag(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (tag is null || !Regex.IsMatch(tag, @"^v?(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$")) return false;
        return Version.TryParse(tag.TrimStart('v'), out version!);
    }

    public async Task<ReleaseUpdate?> CheckAsync(Version current, CancellationToken ct = default)
        => (await CheckReleaseAsync(current, ct)).Available;

    public async Task<ReleaseCheckResult> CheckReleaseAsync(Version current, CancellationToken ct = default)
    {
        using var request = Request(Latest);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return new(null, "", null);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var memory = new MemoryStream();
        await CopyBounded(stream, memory, 2 * 1024 * 1024, ct);
        using var json = JsonDocument.Parse(memory.ToArray());
        var root = json.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()) return new(null, "", null);
        string? tag = root.GetProperty("tag_name").GetString();
        if (!ParseStableTag(tag, out var version)) return new(null, "", null);
        // GitHub release bodies can be absent, null, or malformed; notes must never
        // make otherwise valid package metadata unusable. Treat remote text as inert.
        string notes = ReadNotes(root);
        if (version <= current) return new(version, notes, null);
        var asset = root.GetProperty("assets").EnumerateArray().SingleOrDefault(a => a.GetProperty("name").GetString() == PlatformAsset);
        if (asset.ValueKind == JsonValueKind.Undefined) throw new InvalidDataException("New release has no matching platform package.");
        long size = asset.GetProperty("size").GetInt64();
        string? digest = asset.TryGetProperty("digest", out var d) ? d.GetString() : null;
        string? url = asset.GetProperty("browser_download_url").GetString();
        if (size <= 0 || size > MaxArchive || digest is null || !Regex.IsMatch(digest, @"^sha256:[a-fA-F0-9]{64}$")
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !ExpectedUrl(uri, tag!))
            throw new InvalidDataException("Release package metadata could not be validated.");
        return new(version, notes, new(version, uri, size, digest[7..], platform));
    }

    private static string ReadNotes(JsonElement root)
    {
        if (!root.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.String) return "";
        string text = (body.GetString() ?? "").Trim();
        const int max = 16000;
        if (text.Length <= max) return text;
        int end = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..end] + "\n\n[…truncated. See GitHub Releases for the full notes.]";
    }

    /// <summary>Never overwrites an install and never touches the shared configuration directory.</summary>
    public async Task<InstalledUpdate> StageAsync(ReleaseUpdate update, string installRoot, CancellationToken ct = default)
    {
        if (update.Platform != platform || update.Bytes <= 0 || update.Bytes > MaxArchive || !Regex.IsMatch(update.Sha256, @"^[a-fA-F0-9]{64}$")
            || !(ExpectedUrl(update.DownloadUrl, $"v{update.Version.ToString(3)}") || ExpectedUrl(update.DownloadUrl, update.Version.ToString(3))))
            throw new InvalidDataException("Untrusted update metadata.");
        Directory.CreateDirectory(installRoot);
        string unique = Guid.NewGuid().ToString("N");
        string staging = Path.Combine(installRoot, ".stage-" + unique);
        string target = Path.Combine(installRoot, update.Version.ToString(3) + "-" + unique);
        try
        {
            Directory.CreateDirectory(staging);
            string zip = Path.Combine(staging, "archive.zip");
            using (var response = await GetAssetAsync(update.DownloadUrl, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var src = await response.Content.ReadAsStreamAsync(ct);
                await using var dst = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                await CopyBounded(src, dst, update.Bytes, ct);
                if (dst.Length != update.Bytes) throw new InvalidDataException("Incorrect download size.");
            }
            await using (var file = File.OpenRead(zip))
            {
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
                if (!actual.Equals(update.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("SHA-256 mismatch.");
            }
            string extract = Path.Combine(staging, "app");
            Directory.CreateDirectory(extract);
            if (platform == ReleasePlatform.WindowsX64)
            {
                // Existing Windows release is a self-contained single-file executable.
                // Never execute during staging; no in-place replacement.
                var exe = Path.Combine(extract, WindowsAssetName);
                File.Move(zip,exe);
                ct.ThrowIfCancellationRequested();
                Directory.Move(extract,target);
                return new(update.Version,Path.Combine(target,WindowsAssetName));
            }
            using (var archive = ZipFile.OpenRead(zip))
            {
                if (archive.Entries.Count > 20000) throw new InvalidDataException("Too many archive entries.");
                long extracted = 0;
                foreach (var entry in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    string name = entry.FullName;
                    int kind = (entry.ExternalAttributes >> 16) & 0xF000;
                    if (kind != 0 && kind != 0x8000 && kind != 0x4000)
                        throw new InvalidDataException("Link or special file in update.");
                    if (name.Contains('\\') || name.StartsWith('/') || name.Contains(':') || name.Split('/').Any(s => s is "." or ".."))
                        throw new InvalidDataException("Unsafe archive path.");
                    string path = Path.GetFullPath(Path.Combine(extract, name));
                    if (!path.StartsWith(Path.GetFullPath(extract) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                        throw new InvalidDataException("Unsafe archive path.");
                    if (name.EndsWith('/')) { Directory.CreateDirectory(path); continue; }
                    if (entry.Length > MaxExtracted - extracted) throw new InvalidDataException("Expanded archive too large.");
                    extracted += entry.Length;
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await using var src = entry.Open();
                    await using var dst = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                    await CopyBounded(src, dst, entry.Length, ct);
                    if (dst.Length != entry.Length) throw new InvalidDataException("Incomplete archive entry.");
                }
            }
            string executable = Path.Combine(extract, "PlanMeter.Linux");
            if (!File.Exists(executable) || !File.Exists(Path.Combine(extract, "PlanMeter.Linux.dll")) ||
                !File.Exists(Path.Combine(extract, "PlanMeter.Linux.runtimeconfig.json")) ||
                !File.Exists(Path.Combine(extract, "planmeter-version.txt")) ||
                File.ReadAllText(Path.Combine(extract, "planmeter-version.txt")).Trim() != update.Version.ToString(3))
                throw new InvalidDataException("Linux package incomplete.");
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ct.ThrowIfCancellationRequested();
            Directory.Move(extract, target);
            return new(update.Version, Path.Combine(target, "PlanMeter.Linux"));
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
    }

    private async Task<HttpResponseMessage> GetAssetAsync(Uri url, CancellationToken ct)
    {
        for (int i = 0; i < 4; i++)
        {
            using var request = Request(url);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is < 300 or >= 400) return response;
            using (response)
            {
                var location = response.Headers.Location;
                if (location is null || !Uri.TryCreate(url, location, out var next) || !TrustedCdn(next))
                    throw new InvalidDataException("Untrusted release redirect.");
                url = next;
            }
        }
        throw new InvalidDataException("Too many release redirects.");
    }

    private static HttpRequestMessage Request(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("PlanMeter-ReleaseUpdater/1.0");
        return request;
    }
    private static bool Https(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo);
    private bool ExpectedUrl(Uri uri, string tag) => Https(uri) && uri.Host == "github.com" &&
        uri.AbsolutePath == $"/{Repo}/releases/download/{tag}/{PlatformAsset}" && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);
    private static bool TrustedCdn(Uri uri) => Https(uri) && uri.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com";
    private static async Task CopyBounded(Stream src, Stream dst, long max, CancellationToken ct)
    {
        var buffer = new byte[65536];
        long bytes = 0;
        int read;
        while ((read = await src.ReadAsync(buffer, ct)) != 0)
        {
            bytes += read;
            if (bytes > max) throw new InvalidDataException("Download exceeds declared size.");
            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }
}
