using System.Diagnostics;
using PlanMeter.Core.Models;

namespace PlanMeter.Core.Credentials;

/// <summary>Linux Secret Service via distro-provided libsecret-tools. Never places secrets on disk or a command line.</summary>
public sealed class LinuxSecretStore : ICredentialStore
{
    private readonly string _provider;
    private readonly Func<string[], string?, CancellationToken, Task<(int Code, string Output)>> _run;
    private readonly Func<bool> _available;
    private const string SecretTool = "/usr/bin/secret-tool";

    public LinuxSecretStore(ProviderId provider) : this(provider, RunSecretToolAsync,
        () => OperatingSystem.IsLinux() && File.Exists(SecretTool) &&
              !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"))) { }

    internal LinuxSecretStore(ProviderId provider,
        Func<string[], string?, CancellationToken, Task<(int Code, string Output)>> run,
        Func<bool> available)
    {
        _provider = provider.ToString();
        if (string.IsNullOrWhiteSpace(_provider) || _provider.Length > 64 ||
            !_provider.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'))
            throw new ArgumentException("Invalid credential provider.");
        _run = run;
        _available = available;
    }

    public bool IsAvailable => _available();
    public bool Exists() => ReadFresh() is not null;
    public string? ReadFresh() => ReadFreshAsync().GetAwaiter().GetResult();
    public async Task<string?> ReadFreshAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsAvailable) return null;
        try
        {
            var result = await _run(Args("lookup"), null, ct).ConfigureAwait(false);
            return result.Code == 0 && !string.IsNullOrEmpty(result.Output) ? result.Output : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            return null;
        }
    }

    public void Protect(string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        RequireAvailable();
        // libsecret reads the value from stdin. Only non-secret routing attributes in argv.
        var result = _run(Args("store", "--label=PlanMeter " + _provider), secret, CancellationToken.None)
            .GetAwaiter().GetResult();
        if (result.Code != 0) throw new IOException("Linux keyring could not store the credential. Unlock the keyring and retry.");
    }

    public void Clear()
    {
        RequireAvailable();
        var result = _run(Args("clear"), null, CancellationToken.None).GetAwaiter().GetResult();
        // A nonzero exit is ambiguous (missing entry or locked keyring). Never claim
        // logout/clear succeeded after an ambiguous result.
        if (result.Code != 0) throw new IOException("Linux keyring clear was not confirmed.");
    }

    private void RequireAvailable()
    {
        if (!IsAvailable) throw new IOException("Linux Secret Service unavailable. Install libsecret-tools and unlock your session keyring.");
    }

    private string[] Args(string command, params string[] options) =>
        [command, .. options, "application", "org.planmeter.desktop", "provider", _provider];

    private static async Task<(int Code, string Output)> RunSecretToolAsync(
        string[] args, string? secret, CancellationToken ct)
    {
        var info = new ProcessStartInfo(SecretTool)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Linux Secret Service helper could not start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            if (secret is not null) await process.StandardInput.WriteAsync(secret.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            string output = await stdout;
            _ = await stderr; // intentionally never logged
            if (args[0] != "lookup") output = string.Empty;
            else if (output.EndsWith('\n')) output = output[..^1];
            return (process.ExitCode, output);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Linux Secret Service request timed out.");
        }
        finally
        {
            if (!process.HasExited) { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
        }
    }
}
