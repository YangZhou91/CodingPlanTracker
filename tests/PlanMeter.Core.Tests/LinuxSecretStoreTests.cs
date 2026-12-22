using FluentAssertions;
using PlanMeter.Core.Credentials;
using Xunit;

namespace PlanMeter.Core.Tests;
public sealed class LinuxSecretStoreTests
{
    [Fact]
    public void Secret_is_sent_only_via_stdin_and_provider_isolation_works()
    {
        var values = new Dictionary<string,string>();
        Task<(int Code,string Output)> Run(string[] args, string? input, CancellationToken ct)
        {
            args.Should().NotContain("synthetic-only");
            var provider = args.Last();
            if (args[0] == "store") { values[provider] = input!; return Task.FromResult((0,"")); }
            if (args[0] == "lookup") return Task.FromResult(values.TryGetValue(provider,out var v) ? (0,v) : (1,""));
            if (args[0] == "clear") {values.Remove(provider);return Task.FromResult((0,""));}
            throw new InvalidOperationException();
        }
        var a = new LinuxSecretStore("grok", Run, () => true);
        var b = new LinuxSecretStore("zai", Run, () => true);
        a.Protect("synthetic-only");
        a.ReadFresh().Should().Be("synthetic-only");
        b.ReadFresh().Should().BeNull();
        b.Protect("other-synthetic");
        a.Clear();
        a.Exists().Should().BeFalse();
        b.ReadFresh().Should().Be("other-synthetic");
    }

    [Fact]
    public void No_keyring_fails_closed_without_secret_fallback()
    {
        var a = new LinuxSecretStore("grok", (_,_,_) => throw new Exception("must not call"), () => false);
        a.IsAvailable.Should().BeFalse();
        a.ReadFresh().Should().BeNull();
        Action save = () => a.Protect("synthetic-only");
        save.Should().Throw<IOException>();
    }

    [Fact]
    public void Failed_storage_does_not_report_success_or_expose_raw_error()
    {
        var a = new LinuxSecretStore("grok", (_,_,_) => Task.FromResult((1,"raw secret output")), () => true);
        Action save = () => a.Protect("synthetic-only");
        save.Should().Throw<IOException>().Which.Message.Should().NotContain("raw secret output");
        Action clear = () => a.Clear();
        clear.Should().Throw<IOException>().Which.Message.Should().NotContain("raw secret output");
    }
}
