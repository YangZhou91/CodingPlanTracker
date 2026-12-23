using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using PlanMeter.Core.Adapters;
using PlanMeter.Core.Credentials;
using PlanMeter.Core.Http;
using PlanMeter.Core.Models;
using PlanMeter.Core.Auth;
using PlanMeter.Core.Polling;
using PlanMeter.Core.Store;
using Xunit;

namespace PlanMeter.Core.Tests;

/// <summary>
/// GROK-02/GROK-04 — the live Grok adapter suite (Unsupported pins replaced).
/// Covers: manifest flip, blob-only Detect (D-07 teardown), the CLI
/// billing request shape, HTTP classification, the exactly-one
/// refresh+retry budget, and the DI wiring gates (sessionSources slot + named
/// clients) via source-text assertions.
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class GrokAdapterTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private readonly Func<bool> _originalBlobExists;
    private readonly string? _originalXaiApiKey;

    public GrokAdapterTests()
    {
        _originalBlobExists = GrokAdapter.BlobExistsPredicate;
        _originalXaiApiKey = Environment.GetEnvironmentVariable("XAI_API_KEY");
        Environment.SetEnvironmentVariable("XAI_API_KEY", null);
    }

    public void Dispose()
    {
        GrokAdapter.BlobExistsPredicate = _originalBlobExists;
        Environment.SetEnvironmentVariable("XAI_API_KEY", _originalXaiApiKey);
    }

    // ---- stub infrastructure ----

    private sealed record RecordedRequest(
        HttpMethod Method,
        Uri Uri,
        IReadOnlyDictionary<string, string> Headers,
        string? ContentType,
        byte[] Body);

    private sealed class QueuedBillingHandler : HttpMessageHandler
    {
        public sealed record StubResponse(
            HttpStatusCode Status,
            byte[]? Body,
            string ContentType,
            IReadOnlyDictionary<string, string>? Headers = null);

        private readonly Queue<StubResponse> _responses;
        private StubResponse _last = new(HttpStatusCode.OK, Array.Empty<byte>(), "application/json");

        public List<RecordedRequest> Recorded { get; } = new();

        public QueuedBillingHandler(params StubResponse[] responses)
        {
            _responses = new Queue<StubResponse>(responses);
        }

        public int RequestCount => Recorded.Count;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }

            byte[] body = request.Content is null
                ? Array.Empty<byte>()
                : await request.Content.ReadAsByteArrayAsync(ct);
            string? contentType = request.Content?.Headers.ContentType?.MediaType;
            Recorded.Add(new RecordedRequest(request.Method, request.RequestUri!, headers, contentType, body));

            if (_responses.Count > 0)
            {
                _last = _responses.Dequeue();
            }

            var response = new HttpResponseMessage(_last.Status)
            {
                Content = new ByteArrayContent(_last.Body ?? Array.Empty<byte>()),
            };
            response.Content.Headers.TryAddWithoutValidation("Content-Type", _last.ContentType);
            foreach (var (name, value) in _last.Headers ?? new Dictionary<string, string>())
            {
                response.Headers.TryAddWithoutValidation(name, value);
            }

            if (Recorded.Count == 1 && _throwOnFirst)
            {
                throw _firstException!;
            }

            return response;
        }

        private bool _throwOnFirst;
        private Exception? _firstException;

        public void ThrowOnFirstRequest(Exception exception)
        {
            _throwOnFirst = true;
            _firstException = exception;
        }
    }

    private sealed class StubFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public StubFactory(HttpMessageHandler handler) => _handler = handler;

        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private sealed class StubTokens : IGrokTokenAccess
    {
        private readonly string? _valid;
        private readonly string? _forced;

        public StubTokens(string? valid = "valid-token", string? forced = "refreshed-token", bool terminal = false)
        {
            _valid = valid;
            _forced = forced;
            ReAuthRequired = terminal;
        }

        public int ForceRefreshCalls { get; private set; }
        public bool ReAuthRequired { get; }
        public string? RefreshFailure => null;

        public Task<string?> GetValidTokenAsync(CancellationToken ct = default) => Task.FromResult(_valid);

        public Task<string?> ForceRefreshAsync(CancellationToken ct = default)
        {
            ForceRefreshCalls++;
            return Task.FromResult(_forced);
        }
    }

    private static GrokAdapter CreateAdapter(QueuedBillingHandler handler, StubTokens? tokens = null)
        => new(new StubFactory(handler), tokens ?? new StubTokens());

    private static byte[] HappyBody(float percent, long? resetUnix = null)
    {
        var config = new Dictionary<string, object> { ["creditUsagePercent"] = percent };
        if (resetUnix is { } reset)
            config["currentPeriod"] = new
            {
                type = "USAGE_PERIOD_TYPE_MONTHLY",
                start = DateTimeOffset.FromUnixTimeSeconds(reset).AddMonths(-1),
                end = DateTimeOffset.FromUnixTimeSeconds(reset)
            };
        return JsonSerializer.SerializeToUtf8Bytes(new { config });
    }

    private static QueuedBillingHandler.StubResponse Ok(byte[] body, IReadOnlyDictionary<string, string>? headers = null)
        => new(HttpStatusCode.OK, body, "application/json", headers);

    // ---- manifest (D-06/D-14 flip) ----

    [Fact]
    public void Port_conformance_manifest_values()
    {
        var adapter = new GrokAdapter();

        adapter.Id.Should().Be(new ProviderId("grok"));
        adapter.DisplayName.Should().Be("Grok");
        adapter.SupportsUsageApi.Should().BeTrue("the adapter exposes the billing query");
        adapter.SupportsOAuthLogin.Should().BeTrue("the settings login card ships with the live adapter");
        adapter.ManualOnlyFetch.Should().BeFalse("Grok is timer-polled by design");
        adapter.RequiresManualKey.Should().BeFalse("session family — no key card");
        adapter.AuthFamily.Should().Be(AuthFamily.Session);
        adapter.ConsoleUrl.Should().Be("https://grok.com");
        adapter.QualifierText.Should().BeNull("UIR-03 — complete removal of the estimated qualifier from row, tooltip, and automation suffix");
        adapter.UnsupportedReason.Should().BeNull("the row is live, not Unsupported");
        adapter.FloorReason.Should().BeNull();
        adapter.ReLoginGuidance.Should().Contain("Settings",
            "D-06 — re-login points at PlanMeter's own settings, not the CLI");
    }

    // ---- Detect: blob existence only (D-07) ----

    [Fact]
    public void Detect_is_blob_existence_only()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"grok-detect-{Guid.NewGuid():N}");
        try
        {
            // A real file on disk at the legacy CLI path and a set env var must
            // change NOTHING — Detect is DPAPI-blob existence ONLY.
            Directory.CreateDirectory(Path.Combine(tempDir, ".grok"));
            File.WriteAllText(Path.Combine(tempDir, ".grok", "auth.json"), "{}");
            Environment.SetEnvironmentVariable("XAI_API_KEY", "some-env-key");

            GrokAdapter.BlobExistsPredicate = () => true;
            new GrokAdapter().Detect().Should().BeTrue("blob exists -> detected");

            GrokAdapter.BlobExistsPredicate = () => false;
            new GrokAdapter().Detect().Should().BeFalse(
                "no blob -> not detected, regardless of the CLI file or env var");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
            Environment.SetEnvironmentVariable("XAI_API_KEY", null);
        }
    }

    // ---- fetch: pre-login + request shape ----

    [Fact]
    public async Task Null_or_whitespace_key_returns_NotLoggedIn_without_HTTP()
    {
        var handler = new QueuedBillingHandler();
        var adapter = CreateAdapter(handler);

        foreach (string? key in new string?[] { null, "", "   " })
        {
            var result = await adapter.FetchUsageAsync(key, CancellationToken.None);
            result.Reading.Status.Should().Be(ReadingStatus.NotLoggedIn);
        }

        handler.RequestCount.Should().Be(0, "pre-login rows never touch the network");
    }

    [Fact]
    public async Task GetValidToken_null_short_circuits_to_NotLoggedIn_without_HTTP()
    {
        var handler = new QueuedBillingHandler();
        var adapter = CreateAdapter(handler, new StubTokens(valid: null, terminal: true));

        var result = await adapter.FetchUsageAsync("stale-peeked-token", CancellationToken.None);

        result.Reading.Status.Should().Be(ReadingStatus.NotLoggedIn,
            "a ReAuthRequired manager parks the fetch before any HTTP");
        handler.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task Temporary_refresh_error_with_present_credential_is_not_parked()
    {
        var handler = new QueuedBillingHandler();
        var adapter = CreateAdapter(handler, new StubTokens(valid: null));
        var result = await adapter.FetchUsageAsync("previous-token");
        result.Reading.Status.Should().Be(ReadingStatus.Error);
        handler.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task Billing_401_then_transient_refresh_error_is_not_parked()
    {
        var handler = new QueuedBillingHandler(
            new QueuedBillingHandler.StubResponse(HttpStatusCode.Unauthorized, Array.Empty<byte>(), "text/html"));
        var tokens = new StubTokens(forced: null);
        var result = await CreateAdapter(handler, tokens).FetchUsageAsync("peeked-token");
        result.Reading.Status.Should().Be(ReadingStatus.Error);
        tokens.ForceRefreshCalls.Should().Be(1);
        handler.RequestCount.Should().Be(1);
    }

    private sealed class RenewalHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var status = ++Calls == 1 ? HttpStatusCode.Forbidden : HttpStatusCode.OK;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(status == HttpStatusCode.OK
                    ? """{"access_token":"new-access","refresh_token":"new-refresh","expires_in":3600}"""
                    : "{}", Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public async Task Real_manager_adapter_and_poller_recover_without_interactive_login()
    {
        var auth = new RenewalHandler();
        var billing = new QueuedBillingHandler(Ok(HappyBody(20f)));
        string dir = Path.Combine(Path.GetTempPath(), $"pm-grok-mock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var manager = new GrokTokenManager(
            new RenewalFactory(auth), new MemoryCredentialStore(), () => Now);
        await manager.SaveInitialTokensAsync(new TokenSet
        {
            AccessToken = "old-access", RefreshToken = "old-refresh", ExpiresInSeconds = 1
        });
        var adapter = new GrokAdapter(new StubFactory(billing), manager);
        var store = new UsageStore();
        store.Register(adapter.Id);
        var first = new TaskCompletionSource<UsageReading>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ok = new TaskCompletionSource<UsageReading>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Changed += (_, e) =>
        {
            var reading = store.Current(adapter.Id);
            if (reading is null) return;
            first.TrySetResult(reading);
            if (reading.Status == ReadingStatus.Ok) ok.TrySetResult(reading);
        };
        using var cts = new CancellationTokenSource();
        var poller = new ProviderPoller(adapter, new GrokCredentialSource(manager), store,
            new PollIntervalSource(TimeSpan.FromMilliseconds(200)));
        try
        {
            await poller.StartAsync(cts.Token);
            var initial = await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            initial.Status.Should().Be(ReadingStatus.Error);
            initial.ErrorMessage.Should().Contain("403");
            (await ok.Task.WaitAsync(TimeSpan.FromSeconds(5))).RemainingPct.Should().Be(80);
            poller.SessionParked.Should().BeFalse();
            manager.ReAuthRequired.Should().BeFalse();
            auth.Calls.Should().Be(2);
            billing.Recorded[0].Headers["Authorization"].Should().Be("Bearer new-access");
        }
        finally
        {
            await poller.StopAsync(CancellationToken.None);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Real_manager_poller_recovers_from_billing_403_without_renewal_or_login()
    {
        var auth = new RenewalHandler();
        var billing = new QueuedBillingHandler(
            new QueuedBillingHandler.StubResponse(HttpStatusCode.Forbidden, null, "text/html"),
            Ok(HappyBody(35f)));
        var manager = new GrokTokenManager(new RenewalFactory(auth), new MemoryCredentialStore(), () => Now);
        await manager.SaveInitialTokensAsync(new TokenSet
        {
            AccessToken = "mock-live-access", RefreshToken = "mock-live-refresh", ExpiresInSeconds = 3600
        });
        var adapter = new GrokAdapter(new StubFactory(billing), manager);
        var store = new UsageStore();
        store.Register(adapter.Id);
        var first = new TaskCompletionSource<UsageReading>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ok = new TaskCompletionSource<UsageReading>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Changed += (_, _) =>
        {
            var reading = store.Current(adapter.Id);
            if (reading is null) return;
            first.TrySetResult(reading);
            if (reading.Status == ReadingStatus.Ok) ok.TrySetResult(reading);
        };
        using var cts = new CancellationTokenSource();
        var poller = new ProviderPoller(adapter, new GrokCredentialSource(manager), store,
            new PollIntervalSource(TimeSpan.FromMilliseconds(250)));
        try
        {
            await poller.StartAsync(cts.Token);
            (await first.Task.WaitAsync(TimeSpan.FromSeconds(5))).Status.Should().Be(ReadingStatus.Error);
            (await ok.Task.WaitAsync(TimeSpan.FromSeconds(5))).RemainingPct.Should().Be(65);
            auth.Calls.Should().Be(0);
            manager.HasStoredToken.Should().BeTrue();
            manager.ReAuthRequired.Should().BeFalse();
            poller.SessionParked.Should().BeFalse();
            billing.Recorded[0].Headers["Authorization"].Should().Be("Bearer mock-live-access");
            billing.Recorded[1].Headers["Authorization"].Should().Be("Bearer mock-live-access");
        }
        finally { await poller.StopAsync(CancellationToken.None); }
    }

    private sealed class RenewalFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public RenewalFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false)
        {
            BaseAddress = new Uri(HttpExtensions.GrokAuthBaseUrl)
        };
    }

    [Fact]
    public async Task Billing_request_uses_cli_credits_get_with_no_body_or_browser_headers()
    {
        var handler = new QueuedBillingHandler(Ok(HappyBody(47f, Now.AddDays(30).ToUnixTimeSeconds())));
        var adapter = CreateAdapter(handler);

        await adapter.FetchUsageAsync("peeked-token", CancellationToken.None);

        handler.RequestCount.Should().Be(1);
        RecordedRequest request = handler.Recorded[0];
        request.Method.Should().Be(HttpMethod.Get);
        request.Uri.AbsoluteUri.Should().Be("https://cli-chat-proxy.grok.com/v1/billing?format=credits");
        request.Headers["Authorization"].Should().Be("Bearer valid-token");
        request.Headers["X-XAI-Token-Auth"].Should().Be("xai-grok-cli");
        request.Headers["Accept"].Should().Be("application/json");
        request.Headers.Should().NotContainKeys("Origin", "Referer", "Cookie", "x-grpc-web", "x-userid");
        request.ContentType.Should().BeNull();
        request.Body.Should().BeEmpty();
    }

    [Fact]
    public async Task Phase6_real_world_regression_uses_cli_credits_instead_of_web_403()
    {
        var handler = new QueuedBillingHandler(new QueuedBillingHandler.StubResponse(
            HttpStatusCode.OK,
            Encoding.UTF8.GetBytes("""{"config":{"creditUsagePercent":37.5,"currentPeriod":{"type":"USAGE_PERIOD_TYPE_WEEKLY","start":"2026-12-21T00:00:00Z","end":"2026-12-28T00:00:00Z"}}}"""),
            "application/json"));
        var reading = (await CreateAdapter(handler).FetchUsageAsync("peeked-token")).Reading;
        handler.Recorded[0].Method.Should().Be(HttpMethod.Get);
        handler.Recorded[0].Uri.AbsoluteUri.Should().Be("https://cli-chat-proxy.grok.com/v1/billing?format=credits");
        reading.Status.Should().Be(ReadingStatus.Ok);
        reading.RemainingPct.Should().Be(62.5);
        reading.MostBindingWindow.Should().Be(WindowKind.Weekly);
    }

    [Fact]
    public async Task Phase6_billing_403_is_not_a_signal_to_rotate_a_fresh_token()
    {
        var handler = new QueuedBillingHandler(new QueuedBillingHandler.StubResponse(
            HttpStatusCode.Forbidden, Encoding.UTF8.GetBytes("not allowed"), "text/html"));
        var tokens = new StubTokens();
        var reading = (await CreateAdapter(handler, tokens).FetchUsageAsync("peeked-token")).Reading;
        reading.Status.Should().Be(ReadingStatus.Error);
        tokens.ForceRefreshCalls.Should().Be(0);
        handler.RequestCount.Should().Be(1);
        reading.ErrorMessage.Should().Contain("403");
    }

    // ---- fetch: happy path ----

    [Fact]
    public async Task Happy_path_200_json_returns_Ok_with_figure_and_typed_window()
    {
        long reset = Now.AddDays(30).ToUnixTimeSeconds();
        var handler = new QueuedBillingHandler(Ok(HappyBody(47f, reset)));
        var adapter = CreateAdapter(handler);

        var result = await adapter.FetchUsageAsync("peeked-token", CancellationToken.None);

        result.Reading.Status.Should().Be(ReadingStatus.Ok);
        result.Reading.UsedPct.Should().Be(47f);
        result.Reading.RemainingPct.Should().Be(53f);
        result.Reading.MostBindingWindow.Should().Be(WindowKind.Monthly, "explicit upstream monthly type wins");
        result.Reading.AllWindows.Should().ContainSingle()
            .Which.ResetsAtUtc.Should().NotBeNull();
        result.RetryAfter.Should().BeNull();
    }

    [Fact]
    public async Task Happy_path_without_reset_maps_to_Credits_window()
    {
        var handler = new QueuedBillingHandler(Ok(HappyBody(47f)));
        var adapter = CreateAdapter(handler);

        var result = await adapter.FetchUsageAsync("peeked-token", CancellationToken.None);

        result.Reading.Status.Should().Be(ReadingStatus.Ok);
        result.Reading.MostBindingWindow.Should().Be(WindowKind.Credits,
            "no reset reported -> the credits bucket (CRED chip)");
    }

    // ---- fetch: auth failures and the one-refresh-one-retry budget ----

    [Fact]
    public async Task HTTP_401_refreshes_once_then_retries_once_then_recovers_next_poll()
    {
        var handler = new QueuedBillingHandler(
            new QueuedBillingHandler.StubResponse(HttpStatusCode.Unauthorized, Array.Empty<byte>(), "text/html"),
            new QueuedBillingHandler.StubResponse(HttpStatusCode.Unauthorized, Array.Empty<byte>(), "text/html"),
            Ok(HappyBody(20f)));
        var tokens = new StubTokens();
        var adapter = CreateAdapter(handler, tokens);

        var result = await adapter.FetchUsageAsync("peeked-token", CancellationToken.None);

        result.Reading.Status.Should().Be(ReadingStatus.Error, "billing auth alone must not park a valid OAuth session");
        handler.RequestCount.Should().Be(2, "exactly one original GET + one retry");
        tokens.ForceRefreshCalls.Should().Be(1, "the refresh budget is exactly one");
        (await adapter.FetchUsageAsync("peeked-token")).Reading.Status.Should().Be(ReadingStatus.Ok);
        handler.RequestCount.Should().Be(3);
    }

    [Fact]
    public async Task HTTP_401_then_successful_retry_returns_the_retry_reading()
    {
        var handler = new QueuedBillingHandler(
            new QueuedBillingHandler.StubResponse(HttpStatusCode.Unauthorized, Array.Empty<byte>(), "text/html"),
            Ok(HappyBody(12.5f)));
        var tokens = new StubTokens();
        var adapter = CreateAdapter(handler, tokens);

        var result = await adapter.FetchUsageAsync("peeked-token", CancellationToken.None);

        result.Reading.Status.Should().Be(ReadingStatus.Ok);
        result.Reading.UsedPct.Should().Be(12.5f);
        tokens.ForceRefreshCalls.Should().Be(1);
        handler.Recorded[1].Headers["Authorization"].Should().Be("Bearer refreshed-token",
            "the retry uses the refreshed token");
    }

    [Fact]
    public async Task Refresh_dead_invalid_grant_short_circuits_to_NotLoggedIn()
    {
        var handler = new QueuedBillingHandler(
            new QueuedBillingHandler.StubResponse(HttpStatusCode.Unauthorized, Array.Empty<byte>(), "text/html"));
        var tokens = new StubTokens(forced: null, terminal: true); // ReAuthRequired — refresh is dead
        var adapter = CreateAdapter(handler, tokens);

        var result = await adapter.FetchUsageAsync("peeked-token", CancellationToken.None);

        result.Reading.Status.Should().Be(ReadingStatus.NotLoggedIn);
        handler.RequestCount.Should().Be(1, "no retry when the refresh itself failed");
        tokens.ForceRefreshCalls.Should().Be(1);
    }

    // ---- JSON contract, privacy and recoverable errors ----
    [Fact]
    public async Task Billing_403_then_success_recovers_without_rotation()
    {
        var handler = new QueuedBillingHandler(
            new QueuedBillingHandler.StubResponse(HttpStatusCode.Forbidden, Encoding.UTF8.GetBytes("do-not-log"), "text/html"),
            Ok(HappyBody(20f)));
        var tokens = new StubTokens();
        var adapter = CreateAdapter(handler, tokens);
        var first = await adapter.FetchUsageAsync("t");
        first.Reading.Status.Should().Be(ReadingStatus.Error);
        first.Reading.ErrorMessage.Should().Contain("403").And.NotContain("do-not-log");
        var second = await adapter.FetchUsageAsync("t");
        second.Reading.RemainingPct.Should().Be(80);
        tokens.ForceRefreshCalls.Should().Be(0);
        handler.RequestCount.Should().Be(2);
    }

    [Fact]
    public async Task Billing_429_preserves_login_and_retry_after()
    {
        var handler = new QueuedBillingHandler(new QueuedBillingHandler.StubResponse(
            HttpStatusCode.TooManyRequests, null, "application/json",
            new Dictionary<string,string> { ["Retry-After"] = "120" }));
        var tokens = new StubTokens();
        var result = await CreateAdapter(handler, tokens).FetchUsageAsync("t");
        result.Reading.Status.Should().Be(ReadingStatus.Error);
        result.RetryAfter.Should().Be(TimeSpan.FromMinutes(2));
        tokens.ForceRefreshCalls.Should().Be(0);
        handler.RequestCount.Should().Be(1);
    }

    [Fact]
    public async Task Jwt_subject_is_routed_only_to_cli_and_redacted()
    {
        string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"sub":"auth0|synthetic-user"}"""))
            .TrimEnd('=').Replace('+','-').Replace('/','_');
        var handler = new QueuedBillingHandler(Ok(HappyBody(12.5f)));
        var tokens = new StubTokens(valid: "eyJhbGciOiJSUzI1NiJ9." + payload + ".fake");
        var result = await CreateAdapter(handler, tokens).FetchUsageAsync("t");
        result.Reading.Status.Should().Be(ReadingStatus.Ok);
        handler.Recorded[0].Uri.Host.Should().Be("cli-chat-proxy.grok.com");
        handler.Recorded[0].Headers["x-userid"].Should().Be("auth0|synthetic-user");
        using var request = new HttpRequestMessage(HttpMethod.Get, handler.Recorded[0].Uri);
        request.Headers.TryAddWithoutValidation("x-userid", "auth0|synthetic-user");
        RedactingHandler.DescribeRequest(request).Should().Contain("x-userid: [REDACTED]").And.NotContain("synthetic-user");
    }

    [Fact]
    public async Task Oversized_json_response_is_error_without_credential_rotation()
    {
        var handler = new QueuedBillingHandler(Ok(new byte[1024 * 1024 + 1]));
        var tokens = new StubTokens();
        var result = await CreateAdapter(handler, tokens).FetchUsageAsync("t");
        result.Reading.Status.Should().Be(ReadingStatus.Error);
        tokens.ForceRefreshCalls.Should().Be(0);
    }

    [Fact]
    public async Task Nothing_plausible_yields_Error_fixed_string()
    {
        byte[] unreadable = Encoding.UTF8.GetBytes("qrst");
        var handler = new QueuedBillingHandler(Ok(unreadable));
        var adapter = CreateAdapter(handler);

        var result = await adapter.FetchUsageAsync("peeked-token", CancellationToken.None);

        result.Reading.Status.Should().Be(ReadingStatus.Error);
        result.Reading.ErrorMessage.Should().Be("Grok returned data PlanMeter couldn't read.");
        result.Reading.ErrorMessage.Should().NotContainAny("qrst", "0x71",
            "the message is a fixed string — response body text is never embedded");
    }

    // ---- fetch: network + non-success HTTP ----

    [Fact]
    public async Task Network_and_timeout_return_Error()
    {
        var networkHandler = new QueuedBillingHandler();
        networkHandler.ThrowOnFirstRequest(new HttpRequestException("socket exploded"));
        var networkResult = await CreateAdapter(networkHandler).FetchUsageAsync("t", CancellationToken.None);
        networkResult.Reading.Status.Should().Be(ReadingStatus.Error);
        networkResult.Reading.ErrorMessage.Should().Be("Couldn't reach Grok.");

        var timeoutHandler = new QueuedBillingHandler();
        timeoutHandler.ThrowOnFirstRequest(new TaskCanceledException("timed out"));
        var timeoutResult = await CreateAdapter(timeoutHandler).FetchUsageAsync("t", CancellationToken.None);
        timeoutResult.Reading.Status.Should().Be(ReadingStatus.Error);
        timeoutResult.Reading.ErrorMessage.Should().Be("Couldn't reach Grok.");
    }

    [Fact]
    public async Task Other_non_success_HTTP_is_Error()
    {
        var handler = new QueuedBillingHandler(
            new QueuedBillingHandler.StubResponse(HttpStatusCode.InternalServerError, Array.Empty<byte>(), "text/html"));
        var adapter = CreateAdapter(handler);

        var result = await adapter.FetchUsageAsync("peeked-token", CancellationToken.None);

        result.Reading.Status.Should().Be(ReadingStatus.Error);
        result.Reading.ErrorMessage.Should().NotContain("<", "no HTML body text in the message");
    }

    // ---- D-07 teardown + DI wiring gates ----

    [Fact]
    public void GrokAuthJsonSource_is_gone()
    {
        string projectRoot = FindRepoRoot();
        File.Exists(Path.Combine(projectRoot, "src", "PlanMeter.Core", "Credentials", "GrokAuthJsonSource.cs"))
            .Should().BeFalse("D-07: the CLI-file source is deleted, not supplemented");
        File.Exists(Path.Combine(projectRoot, "tests", "PlanMeter.Core.Tests", "GrokAuthJsonSourceTests.cs"))
            .Should().BeFalse("its test file is deleted with it");
    }

    [Fact]
    public void SessionSources_slot_binds_GrokCredentialSource()
    {
        string projectRoot = FindRepoRoot();
        string appSource = File.ReadAllText(Path.Combine(projectRoot, "src", "PlanMeter.App", "App.xaml.cs"));

        appSource.Should().Contain("GrokCredentialSource",
            "the sessionSources[\"grok\"] slot survives with the new blob-backed source (park discriminator)");
        appSource.Should().Contain("AddPlanMeterGrokAuthClient");
        appSource.Should().Contain("AddPlanMeterGrokBillingClient");
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, ".git")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? throw new InvalidOperationException("Repo root not found.");
    }
}
