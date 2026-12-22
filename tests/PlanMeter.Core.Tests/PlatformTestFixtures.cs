using PlanMeter.Core.Credentials;
using Xunit;

namespace PlanMeter.Core.Tests;

internal class MemoryCredentialStore : ICredentialStore, IDisposable
{
    private string? _secret;
    public bool IsAvailable => true;
    public bool Exists() => Volatile.Read(ref _secret) is not null;
    public bool BlobPathExists() => Exists();
    public void Protect(string secret) { ArgumentException.ThrowIfNullOrEmpty(secret); Volatile.Write(ref _secret, secret); }
    public string? ReadFresh() => Volatile.Read(ref _secret);
    public Task<string?> ReadFreshAsync(CancellationToken ct = default) { ct.ThrowIfCancellationRequested();return Task.FromResult(ReadFresh()); }
    public void Clear() => Volatile.Write(ref _secret, null);
    public void Dispose() => Clear();
}

public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Requires native Windows DPAPI or Windows Shell COM; covered in Windows test lane.";
    }
}

[CollectionDefinition("ProcessEnvironment", DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection { }
