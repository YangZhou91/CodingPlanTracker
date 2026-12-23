using PlanMeter.Core.Boot;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PlanMeter.Core.Adapters;
using PlanMeter.Core.Auth;
using PlanMeter.Core.Config;
using PlanMeter.Core.Credentials;
using PlanMeter.Core.Http;
using PlanMeter.Core.Models;
using PlanMeter.Core.Polling;
using PlanMeter.Core.Refresh;
using PlanMeter.Core.Store;

namespace PlanMeter.Linux;

// Shared core, independent native shell. Mock mode explicitly avoids all real credentials,
// config and provider HTTP. It is never inferred from a transient production failure.
internal sealed class DesktopRuntime : IDisposable
{
    private readonly ServiceProvider? _services;
    private readonly CancellationTokenSource _stop = new();
    internal bool Mock { get; }
    private readonly XdgAutostartManager _autostart = new();
    private bool _mockAutostart;
    internal bool AutostartEnabled => Mock ? _mockAutostart : _autostart.IsEnabled;
    internal void SetAutostart(bool enabled)
    {
        if (Mock) { _mockAutostart = enabled; return; }
        if (enabled) _autostart.Enable(); else _autostart.Disable();
    }
    internal UsageStore Readings { get; } = new();
    internal ProviderRegistry Registry { get; }
    internal IReadOnlyDictionary<ProviderId, ProviderPoller> Pollers { get; }
    internal IReadOnlyDictionary<ProviderId, ICredentialStore> Secrets { get; }
    internal PollIntervalSource Interval { get; }
    internal ProxySource Proxy { get; }
    internal GlobalRefreshGate RefreshGate { get; } = new();
    internal ConfigStore Config { get; } = new();
    internal string ConfigPath { get; }
    internal ConfigData Settings { get; private set; }
    internal GrokTokenManager? GrokManager { get; }
    internal GrokOAuthFlow? GrokLogin { get; }

    internal DesktopRuntime(bool mock)
    {
        Mock = mock;
        ConfigPath = mock
            ? Path.Combine(Path.GetTempPath(), "planmeter-linux-fixture-" + Guid.NewGuid().ToString("N"), "config.json")
            : Config.DefaultConfigPath;
        Settings = Config.TryRead(ConfigPath) ?? new ConfigData(600, null, "dark", false, ProxySource.DefaultAddress);
        int intervalSeconds = mock ? 600 : PlanMeterConfigLoader.Load(configPath: ConfigPath).IntervalSeconds;
        Interval = new PollIntervalSource(TimeSpan.FromSeconds(intervalSeconds));
        Proxy = new ProxySource();
        // Linux does not assume a Windows Clash instance exists. Explicit setting remains supported.
        Proxy.Seed(Settings.UseProxy ?? false, Settings.ProxyAddress);

        ProviderId[] ids = ["zai", "grok", "opencode", "minimax", "codex", "commandcode"];
        Secrets = ids.ToDictionary(id => id, id => mock ? (ICredentialStore)new FixtureStore() : CredentialStores.ForProvider(id));
        IReadOnlyList<IProviderAdapter> providers;
        if (mock)
        {
            providers = new IProviderAdapter[]
            {
                new FixtureAdapter("zai", "Z.ai", 76, WindowKind.FiveHour, true),
                new FixtureAdapter("grok", "Grok", 62, WindowKind.Weekly, false, true),
                new FixtureAdapter("opencode", "OpenCode GO", 12, WindowKind.Weekly, true),
                new FixtureAdapter("minimax", "MiniMax", 95, WindowKind.Monthly, true),
                new FixtureAdapter("codex", "Codex", 50, WindowKind.Weekly, false),
                new FixtureAdapter("commandcode", "Command Code", 59, WindowKind.Weekly, true),
            };
        }
        else
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(Proxy);
            services.AddPlanMeterZaiClient().AddPlanMeterGrokAuthClient().AddPlanMeterGrokBillingClient()
                .AddPlanMeterOpenCodeClient().AddPlanMeterMinimaxClient().AddPlanMeterCodexClient().AddPlanMeterCommandCodeClient();
            _services = services.BuildServiceProvider();
            var factory = _services.GetRequiredService<IHttpClientFactory>();
            GrokManager = new GrokTokenManager(factory, Secrets["grok"]);
            GrokLogin = new GrokOAuthFlow(factory);
            providers = new IProviderAdapter[]
            {
                new ZaiAdapter(factory), new GrokAdapter(factory, GrokManager),
                new OpenCodeAdapter(factory), new MinimaxAdapter(factory), new CodexAdapter(factory), new CommandCodeAdapter(factory)
            };
        }
        Registry = new ProviderRegistry(providers, Settings.EnabledProviders ??
            providers.Where(p => p.Id != CommandCodeAdapter.Provider).Select(p => p.Id).ToArray());
        var pollers = new Dictionary<ProviderId, ProviderPoller>();
        foreach (var adapter in providers)
        {
            Readings.Register(adapter.Id);
            ICredentialSource source = mock ? new FixtureSource() :
                adapter.RequiresManualKey ? Secrets[adapter.Id] :
                adapter.Id == new ProviderId("grok") ? new GrokCredentialSource(GrokManager!) :
                adapter.Id == new ProviderId("codex") ? new CodexAuthJsonSource() : new FixtureSource(null);
            var poller = new ProviderPoller(adapter, source, Readings, Interval);
            poller.SetEnabled(Registry.IsEnabled(adapter.Id));
            pollers.Add(adapter.Id, poller);
        }
        Pollers = pollers;
    }

    internal async Task StartAsync()
    {
        foreach (var poller in Pollers.Values) await poller.StartAsync(_stop.Token).ConfigureAwait(false);
    }

    internal async Task StopAsync()
    {
        _stop.Cancel();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var poller in Pollers.Values)
        {
            try { await poller.StopAsync(timeout.Token).ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    internal async Task<bool> RefreshAsync()
    {
        if (!RefreshGate.TryAcquire()) return false;
        await Task.WhenAll(Registry.Enabled.Select(p => Pollers[p.Id].RefreshNowAsync(_stop.Token)));
        return true;
    }

    internal void SetProvider(ProviderId id, bool enabled)
    {
        var next = Registry.Enabled.Select(p => p.Id).ToHashSet();
        if (enabled) next.Add(id); else next.Remove(id);
        Save(Settings with {EnabledProviders = next.ToArray()});
        Registry.SetEnabled(id, enabled);
        Pollers[id].SetEnabled(enabled);
    }

    internal void SetGeneral(int seconds, bool proxy, string address, string theme)
    {
        if (seconds < 300 || seconds > 86400) throw new ArgumentOutOfRangeException(nameof(seconds), "Polling interval must be 300–86400 seconds.");
        if (!ProxySource.TryParse(address, out var display, out _)) throw new ArgumentException("Invalid proxy host:port.");
        Save(new ConfigData(seconds, Settings.EnabledProviders, theme, proxy, display));
        Interval.SetInterval(TimeSpan.FromSeconds(seconds));
        Proxy.Set(proxy, display);
    }

    private void Save(ConfigData next)
    {
        if (!Mock) Config.Write(ConfigPath, next);
        Settings = next;
    }

    internal async Task<string> SaveKeyAsync(IProviderAdapter adapter, string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "Enter a key.";
        var secret = Secrets[adapter.Id];
        if (!secret.IsAvailable) return "Linux keyring unavailable; nothing saved. Install libsecret-tools and unlock session keyring.";
        var reading = await adapter.TestFetchAsync(key, _stop.Token);
        if (!reading.HasFigure) return adapter.Id == CommandCodeAdapter.Provider && !string.IsNullOrEmpty(reading.ErrorMessage)
            ? $"{reading.ErrorMessage} Nothing saved." : "Key not verified; nothing saved.";
        await Task.Run(() => secret.Protect(key), _stop.Token);
        Pollers[adapter.Id].ClearSessionPark();
        await Pollers[adapter.Id].RefreshNowAsync(_stop.Token);
        return Mock ? "Mock key verified in memory." : "Key verified and saved to OS keyring.";
    }

    internal async Task ClearKeyAsync(ProviderId id)
    {
        await Task.Run(() => Secrets[id].Clear(), _stop.Token);
        Pollers[id].ClearSessionPark();
        Readings.Clear(id);
        if (Registry.IsEnabled(id)) await Pollers[id].RefreshNowAsync(_stop.Token);
    }

    internal async Task<string> SignInGrokAsync(Action<DeviceFlowStart> showCode, CancellationToken ct)
    {
        if (Mock) return "Mock mode — no real Grok sign-in.";
        if (!Secrets["grok"].IsAvailable) return "Linux keyring unavailable; sign-in not started.";
        var start = await GrokLogin!.StartDeviceFlowAsync(ct);
        if (!start.Success) return start.FailureMessage ?? "Grok login unavailable.";
        showCode(start);
        int interval = Math.Max(5,start.IntervalSeconds);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(start.ExpiresIn);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct);
            if (DateTimeOffset.UtcNow >= deadline) break;
            var step = await GrokLogin.PollTokenAsync(start,ct);
            switch (step)
            {
                case DeviceFlowStep.Complete complete:
                    await Task.Run(() => GrokManager!.SaveInitialTokensAsync(complete.Tokens,ct),ct);
                    if (!GrokManager!.LastPersistenceSucceeded)
                        return "Authenticated, but keyring persistence was not confirmed.";
                    Pollers["grok"].ClearSessionPark();
                    await Pollers["grok"].RefreshNowAsync(ct);
                    return "Grok login complete.";
                case DeviceFlowStep.SlowDown: interval = Math.Min(63, interval + 5); break;
                case DeviceFlowStep.Expired: return "Grok device code expired.";
                case DeviceFlowStep.Denied: return "Grok authorization denied.";
                case DeviceFlowStep.Failed failed: return failed.Message;
            }
        }
        return "Grok device code expired.";
    }

    internal async Task LogoutGrokAsync()
    {
        if (Mock) return;
        // Clear must succeed before resetting/parking the manager; no silent success on locked keyring.
        await Task.Run(() => Secrets["grok"].Clear());
        GrokManager!.Logout();
        Pollers["grok"].ParkSession();
        Readings.Clear("grok");
    }

    public void Dispose()
    {
        _services?.Dispose();
        _stop.Dispose();
    }

    private sealed class FixtureStore : ICredentialStore
    {
        private string? _secret;
        public bool IsAvailable => true;
        public bool Exists() => _secret != null;
        public string? ReadFresh() => _secret;
        public Task<string?> ReadFreshAsync(CancellationToken ct = default) => Task.FromResult(_secret);
        public void Protect(string secret) => _secret = secret;
        public void Clear() => _secret = null;
    }

    private sealed class FixtureSource(string? value = "mock-fixture") : ICredentialSource
    {
        public Task<string?> ReadFreshAsync(CancellationToken ct = default) => Task.FromResult(value);
    }

    private sealed class FixtureAdapter(ProviderId id, string title, double remain, WindowKind window, bool key, bool oauth = false) : IProviderAdapter
    {
        public ProviderId Id => id;
        public string DisplayName => title;
        public bool SupportsUsageApi => true;
        public bool RequiresManualKey => key;
        public bool ManualOnlyFetch => false;
        public bool SupportsOAuthLogin => oauth;
        public AuthFamily AuthFamily => key ? AuthFamily.Key : AuthFamily.Session;
        public string? ConsoleUrl => null;
        public string? QualifierText => "MOCK";
        public string? UnsupportedReason => null;
        public string? FloorReason => null;
        public string? ReLoginGuidance => null;
        public bool Detect() => true;
        public Task<UsageReading> TestFetchAsync(string? apiKey, CancellationToken ct = default) => Task.FromResult(Reading());
        public Task<AdapterFetchResult> FetchUsageAsync(string? apiKey, CancellationToken ct = default) => Task.FromResult(new AdapterFetchResult(Reading(),null));
        private UsageReading Reading()
        {
            var now = DateTimeOffset.UtcNow;
            var reset = now.AddHours(window == WindowKind.FiveHour ? 4 : window == WindowKind.Monthly ? 300 : 45);
            return new(title, now, remain <= 20 ? ReadingStatus.NearLimit : ReadingStatus.Ok,
                100-remain, remain, window, [new WindowReading(window,100-remain,remain,reset)], null);
        }
    }
}
