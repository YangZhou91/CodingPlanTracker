using PlanMeter.Core.Models;

namespace PlanMeter.Core.Credentials;

/// <summary>Owns only PlanMeter's secrets, never a provider CLI's refresh token.</summary>
public interface ICredentialStore : ICredentialSource
{
    bool IsAvailable { get; }
    bool Exists();
    string? ReadFresh();
    void Protect(string secret);
    void Clear();
}

public static class CredentialStores
{
    public static ICredentialStore ForProvider(ProviderId provider)
    {
        if (OperatingSystem.IsWindows())
            return DpapiKeyStore.ForProvider(provider);
        if (OperatingSystem.IsLinux())
            return new LinuxSecretStore(provider);
        throw new PlatformNotSupportedException("PlanMeter credential storage is available on Windows and Linux only.");
    }
}
