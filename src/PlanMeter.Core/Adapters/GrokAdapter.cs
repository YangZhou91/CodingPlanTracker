using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PlanMeter.Core.Credentials;
using PlanMeter.Core.Http;
using PlanMeter.Core.Models;

namespace PlanMeter.Core.Adapters;

/// <summary>
/// Grok Build subscription usage via the upstream CLI credits JSON service.
/// OAuth remains owned by PlanMeter. A billing 401 has one forced refresh + retry;
/// 403 is a usage-access failure (not a proof of invalid login).
/// </summary>
public sealed class GrokAdapter : IProviderAdapter
{
    private const string OriginValue = "https://grok.com";
    private const int MaxBillingBodyBytes = 1024 * 1024;

    /// <summary>
    /// Internal seam for blob-existence Detect tests. Production default is the
    /// per-provider DPAPI blob path.
    /// </summary>
    internal static Func<bool> BlobExistsPredicate { get; set; } =
        static () => OperatingSystem.IsWindows()
            ? DpapiKeyStore.ForProvider("grok").BlobPathExists()
            : CredentialStores.ForProvider("grok").Exists();

    private readonly IHttpClientFactory? _factory;
    private readonly IGrokTokenAccess? _tokens;

    /// <summary>Detect-only default ctor — fetch paths require the factory ctor.</summary>
    public GrokAdapter()
    {
    }

    /// <summary>Production ctor. The token manager is the sole credential owner.</summary>
    public GrokAdapter(IHttpClientFactory factory, GrokTokenManager tokens)
        : this(factory, (IGrokTokenAccess)tokens)
    {
    }

    /// <summary>Internal test ctor — injects a token-lifecycle stub.</summary>
    internal GrokAdapter(IHttpClientFactory factory, IGrokTokenAccess tokens)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
    }

    /// <summary>The machine identity — "grok".</summary>
    public ProviderId Id => "grok";

    /// <summary>Human-readable name for the row.</summary>
    public string DisplayName => "Grok";

    /// <summary>The row uses the CLI billing endpoint. Live acceptance is a separate gate.</summary>
    public bool SupportsUsageApi => true;

    /// <summary>Session family — no manual key card in settings.</summary>
    public bool RequiresManualKey => false;

    /// <summary>Grok is timer-polled by design.</summary>
    public bool ManualOnlyFetch => false;

    /// <summary>The settings login card ships with the live adapter.</summary>
    public bool SupportsOAuthLogin => true;

    /// <summary>Phase-4 groundwork — Grok authenticates with a PlanMeter-owned session.</summary>
    public AuthFamily AuthFamily => AuthFamily.Session;

    /// <summary>The post-Unsupported usage surface.</summary>
    public string? ConsoleUrl => OriginValue;

    /// <summary>
    /// UIR-03 — complete removal of the estimated qualifier from row, tooltip, and
    /// automation suffix. Malformed or incomplete snapshots still produce Error.
    /// </summary>
    public string? QualifierText => null;

    /// <summary>The row is live, not Unsupported.</summary>
    public string? UnsupportedReason => null;

    /// <summary>Grok is never a floor row — FloorReason is null.</summary>
    public string? FloorReason => null;

    /// <summary>D-06 — re-login points at PlanMeter's own settings.</summary>
    public string? ReLoginGuidance => "Log in to xAI in PlanMeter Settings";

    /// <summary>D-07 — Detect is DPAPI-blob existence only.</summary>
    public bool Detect() => BlobExistsPredicate();

    /// <summary>On-demand test-fetch — same core as the poller path.</summary>
    public async Task<UsageReading> TestFetchAsync(string? apiKey, CancellationToken ct = default)
        => (await FetchCoreAsync(apiKey, ct).ConfigureAwait(false)).Reading;

    /// <summary>The poller's fetch path (timer-polled Session family).</summary>
    public Task<AdapterFetchResult> FetchUsageAsync(string? apiKey, CancellationToken ct = default)
        => FetchCoreAsync(apiKey, ct);

    private async Task<AdapterFetchResult> FetchCoreAsync(string? apiKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new AdapterFetchResult(NotLoggedInReading(), null);
        }

        if (_factory is null || _tokens is null)
        {
            throw new InvalidOperationException("GrokAdapter requires IHttpClientFactory to fetch usage.");
        }

        string? token = await _tokens.GetValidTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(token))
        {
            return RenewalFailed();
        }

        return await AttemptAsync(token, allowRefresh: true, ct).ConfigureAwait(false);
    }

    private async Task<AdapterFetchResult> AttemptAsync(string token, bool allowRefresh, CancellationToken ct)
    {
        HttpClient http = _factory!.CreateClient(HttpExtensions.GrokBillingClientName);
        using var request = BuildBillingRequest(token);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return new AdapterFetchResult(ErrorReading("Couldn't reach Grok."), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new AdapterFetchResult(ErrorReading("Couldn't reach Grok."), null);
        }

        using (response)
        {
            // Only a 401 indicates the access token might need refreshing. A 403 can mean
            // entitlement/edge refusal; rotating a healthy refresh token will not fix it.
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return await HandleAuthFailureAsync(allowRefresh, ct).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Forbidden)
                return new AdapterFetchResult(ErrorReading(
                    "Grok usage access denied (403); login retained."), null);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta
                    ?? (response.Headers.RetryAfter?.Date is { } when ? when - DateTimeOffset.UtcNow : null);
                return new AdapterFetchResult(ErrorReading("Grok usage rate limited (429)."), retryAfter);
            }

            if (!response.IsSuccessStatusCode)
                return new AdapterFetchResult(
                    ErrorReading($"Grok is unavailable right now. ({(int)response.StatusCode})"), null);

            byte[]? body;
            // ResponseHeadersRead stops the HttpClient timeout at headers. Bound the body
            // separately, and distinguish caller cancellation from the read timeout.
            using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readDeadline.CancelAfter(HttpExtensions.GrokBillingTimeout);
            try
            {
                body = await ReadBoundedBodyAsync(response.Content, readDeadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when ((ex is HttpRequestException or IOException or OperationCanceledException)
                && !ct.IsCancellationRequested)
            {
                return new AdapterFetchResult(ErrorReading("Couldn't reach Grok."), null);
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            GrokBillingSnapshot? snapshot = body is null ? null : GrokBillingJsonParser.TryParse(body);
            if (snapshot is null)
                return new AdapterFetchResult(ErrorReading("Grok returned data PlanMeter couldn't read."), null);

            return new AdapterFetchResult(OkReading(snapshot, now), null);
        }
    }

    private async Task<AdapterFetchResult> HandleAuthFailureAsync(bool allowRefresh, CancellationToken ct)
    {
        if (!allowRefresh)
            return new AdapterFetchResult(ErrorReading(
                "Grok billing rejected the renewed token; retry later."), null);

        string? refreshed = await _tokens!.ForceRefreshAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(refreshed))
            return RenewalFailed();
        return await AttemptAsync(refreshed, allowRefresh: false, ct).ConfigureAwait(false);
    }

    private AdapterFetchResult RenewalFailed() =>
        _tokens!.ReAuthRequired
            ? new AdapterFetchResult(NotLoggedInReading(_tokens.RefreshFailure), null)
            : new AdapterFetchResult(ErrorReading(_tokens.RefreshFailure
                ?? "Grok renewal temporarily unavailable; retry later."), null);

    private static HttpRequestMessage BuildBillingRequest(string token)
    {
        // https://github.com/xai-org/grok-build/blob/main/crates/codegen/xai-grok-shell/src/extensions/billing.rs
        var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(new Uri(HttpExtensions.GrokBillingBaseUrl), HttpExtensions.GrokBillingPath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("X-XAI-Token-Auth", "xai-grok-cli");
        // JWT sub is only a routing hint, never an authentication decision. The service
        // validates the bearer. No browser/session cookies or CLI identity/version spoofing.
        if (TryGetSubject(token) is { } subject)
            request.Headers.TryAddWithoutValidation("x-userid", subject);
        return request;
    }

    private static string? TryGetSubject(string token)
    {
        if (token.Length > 32768) return null;
        string[] parts = token.Split('.');
        if (parts.Length != 3 || parts[1].Length > 16384) return null;
        try
        {
            string payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight((payload.Length + 3) / 4 * 4, '=');
            using JsonDocument doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("sub", out var claim) ||
                claim.ValueKind != JsonValueKind.String)
                return null;
            string? subject = claim.GetString();
            if (subject is null || subject.Length is 0 or > 256) return null;
            foreach (char c in subject)
                if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '|' or ':' or '.' or '@'))
                    return null;
            return subject;
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return null;
        }
    }

    private static async Task<byte[]?> ReadBoundedBodyAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength > MaxBillingBodyBytes) return null;
        using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(), ct).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + read > MaxBillingBodyBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static UsageReading OkReading(GrokBillingSnapshot snapshot, DateTimeOffset now)
    {
        double used = Math.Clamp(snapshot.UsedPercent, 0.0, 100.0);
        double remaining = 100.0 - used;
        DateTimeOffset? resetsAt = snapshot.ResetsAtUtc;
        WindowKind kind = snapshot.Kind;
        ReadingStatus status = remaining <= UsageReading.NearLimitRemainingThreshold
            ? ReadingStatus.NearLimit
            : ReadingStatus.Ok;
        var window = new WindowReading(kind, used, remaining, resetsAt);
        return new UsageReading(
            Provider: "Grok",
            FetchedAtUtc: now,
            Status: status,
            UsedPct: used,
            RemainingPct: remaining,
            MostBindingWindow: kind,
            AllWindows: new[] { window },
            ErrorMessage: null);
    }

    private static UsageReading NotLoggedInReading(string? reason = null) => new(
        Provider: "Grok",
        FetchedAtUtc: DateTimeOffset.UtcNow,
        Status: ReadingStatus.NotLoggedIn,
        UsedPct: null,
        RemainingPct: null,
        MostBindingWindow: default,
        AllWindows: null,
        ErrorMessage: reason);

    private static UsageReading ErrorReading(string message) => new(
        Provider: "Grok",
        FetchedAtUtc: DateTimeOffset.UtcNow,
        Status: ReadingStatus.Error,
        UsedPct: null,
        RemainingPct: null,
        MostBindingWindow: default,
        AllWindows: null,
        ErrorMessage: message);
}
