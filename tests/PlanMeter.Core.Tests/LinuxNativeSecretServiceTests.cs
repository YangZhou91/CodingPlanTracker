using FluentAssertions;
using PlanMeter.Core.Credentials;
using Xunit;

namespace PlanMeter.Core.Tests;

/// <summary>Runs only in the isolated CI D-Bus and synthetic keyring fixture.</summary>
public sealed class LinuxNativeFactAttribute : FactAttribute
{
    public LinuxNativeFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("PLANMETER_ISOLATED_KEYRING_TEST") != "1")
            Skip = "Requires explicitly prepared private Linux D-Bus/keyring fixture.";
    }
}

public sealed class LinuxNativeSecretServiceTests
{
    [LinuxNativeFact]
    [Trait("Category", "LinuxNative")]
    public void Synthetic_keyring_roundtrip()
    {
        // The caller must create a private D-Bus session and isolated keyring first.
        var store = new LinuxSecretStore("native-test-" + Guid.NewGuid().ToString("N"));
        store.IsAvailable.Should().BeTrue();
        try
        {
            store.Protect("synthetic-test-value");
            store.ReadFresh().Should().Be("synthetic-test-value");
        }
        finally { store.Clear(); }
        store.ReadFresh().Should().BeNull();
    }
}
