using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using PlanMeter.Core.Credentials;
using PlanMeter.Core.Http;
using PlanMeter.Core.Models;

namespace PlanMeter.Core.Adapters;

/// <summary>
/// Optional Command Code personal-plan adapter. The read-only account credits route is
/// community-reported in CommandCodeAI/command-code#675, not a stable supported API.
/// No inference requests, automatic token import, alternate hosts, or guessed plan caps.
/// </summary>
public sealed class CommandCodeAdapter(IHttpClientFactory factory) : IProviderAdapter
{
    public static readonly ProviderId Provider = new("commandcode");
    public ProviderId Id => Provider;
    public string DisplayName => "Command Code";
    public bool SupportsUsageApi => true;
    public bool RequiresManualKey => true;
    public bool ManualOnlyFetch => false;
    public bool SupportsOAuthLogin => false;
    public AuthFamily AuthFamily => AuthFamily.Key;
    public string? ConsoleUrl => "https://commandcode.ai/settings/keys";
    public string? QualifierText => "BETA";
    public string? UnsupportedReason => null;
    public string? FloorReason => null;
    public string? ReLoginGuidance => null;

    public bool Detect() => OperatingSystem.IsWindows()
        ? File.Exists(DpapiKeyStore.ForProvider(Id).BlobPath)
        : CredentialStores.ForProvider(Id).Exists();

    public async Task<UsageReading> TestFetchAsync(string? apiKey, CancellationToken ct = default)
        => (await FetchUsageAsync(apiKey, ct).ConfigureAwait(false)).Reading;

    public async Task<AdapterFetchResult> FetchUsageAsync(string? apiKey, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(apiKey))
            return Result(ReadingStatus.NotLoggedIn, "Enter a Command Code API key (compatible personal plan).");

        try
        {
            using var client = factory.CreateClient(HttpExtensions.CommandCodeClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, HttpExtensions.CommandCodeCreditsPath);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            // ResponseContentRead makes the configured timeout and buffer bound cover the body.
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return Result(ReadingStatus.NotLoggedIn, "Command Code rejected the API key.");
            if (response.StatusCode == HttpStatusCode.Forbidden)
                return Result(ReadingStatus.Error, "Command Code denied access to the experimental quota endpoint; check plan access.");
            if (response.StatusCode == HttpStatusCode.NotFound)
                return Result(ReadingStatus.Error, "Command Code experimental quota endpoint is unavailable.");
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var delay = response.Headers.RetryAfter?.Delta ??
                    (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null);
                return new AdapterFetchResult(
                    Empty(ReadingStatus.Error, "Command Code quota lookup is rate limited."),
                    delay is { } positive && positive > TimeSpan.Zero ? positive : null);
            }
            if (!response.IsSuccessStatusCode)
                return Result(ReadingStatus.Error, "Command Code quota lookup failed.");

            if (response.Content.Headers.ContentType?.MediaType is not { } media ||
                !(media.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
                  media.EndsWith("+json", StringComparison.OrdinalIgnoreCase)))
                return Result(ReadingStatus.Error, "Command Code did not return quota JSON.");

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return new AdapterFetchResult(Normalize(doc.RootElement, DateTimeOffset.UtcNow), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException
            or JsonException or FormatException or InvalidOperationException or ArgumentException)
        {
            // Do not include raw exception, response, key, or user identity in a UI string or log.
            return Result(ReadingStatus.Error, "Command Code quota lookup failed or returned invalid data.");
        }
    }

    public static UsageReading Normalize(JsonElement root, DateTimeOffset fetchedAt)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("windowLimits", out var limits) || limits.ValueKind != JsonValueKind.Object ||
            !TryReadWindow(limits, "fiveHour", WindowKind.FiveHour, out var fiveHour) ||
            !TryReadWindow(limits, "weekly", WindowKind.Weekly, out var weekly))
        {
            return new("Command Code", fetchedAt, ReadingStatus.Error, null, null, default, null,
                "Command Code returned no usable five-hour and weekly limits (experimental personal-plan API).");
        }

        var windows = new List<WindowReading> { fiveHour!, weekly! };
        // Prefer a complete monthly window. Otherwise use only the server-reported
        // grant and included remaining balance in matching credit units. Purchased and
        // free credits never enter this calculation; no local plan table or guess.
        if (TryReadWindow(limits, "monthly", WindowKind.Monthly, out var monthly))
            windows.Add(monthly!);
        else if (root.TryGetProperty("credits", out var credits) && credits.ValueKind == JsonValueKind.Object &&
                 ReadNumber(credits, "monthlyCreditsGranted", out var granted) && granted > 0 &&
                 ReadNumber(credits, "monthlyCredits", out var remaining) && remaining >= 0 && remaining <= granted)
        {
            var remainingPct = remaining / granted * 100d;
            windows.Add(new(WindowKind.Monthly, 100d - remainingPct, remainingPct, null));
        }

        var binding = windows.OrderBy(w => w.RemainingPct).First();
        return new("Command Code", fetchedAt,
            binding.RemainingPct <= UsageReading.NearLimitRemainingThreshold ? ReadingStatus.NearLimit : ReadingStatus.Ok,
            binding.UsedPct, binding.RemainingPct, binding.Kind, windows, null);
    }

    private static bool TryReadWindow(JsonElement limits, string name, WindowKind kind, out WindowReading? reading)
    {
        reading = null;
        if (!limits.TryGetProperty(name, out var window) || window.ValueKind != JsonValueKind.Object ||
            !ReadNumber(window, "used", out var used) || !ReadNumber(window, "cap", out var cap) ||
            cap <= 0 || used < 0)
            return false;

        // Over-cap data means zero remaining, not negative percentages. Divide only
        // after bound check to avoid overflow for extreme finite values.
        var usedPct = used >= cap ? 100d : used / cap * 100d;
        DateTimeOffset? reset = null;
        if (window.TryGetProperty("resetAt", out var rawReset) && rawReset.ValueKind == JsonValueKind.String)
        {
            var value = rawReset.GetString();
            if (value is not null &&
                (value.EndsWith("Z", StringComparison.OrdinalIgnoreCase) ||
                 (value.Length >= 6 && (value[^6] == '+' || value[^6] == '-') && value[^3] == ':')) &&
                DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp))
                reset = stamp.ToUniversalTime();
        }
        reading = new(kind, usedPct, 100d - usedPct, reset);
        return true;
    }

    private static bool ReadNumber(JsonElement obj, string property, out double number)
    {
        number = default;
        return obj.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out number) && double.IsFinite(number);
    }

    private AdapterFetchResult Result(ReadingStatus status, string message) => new(Empty(status, message), null);
    private UsageReading Empty(ReadingStatus status, string message) =>
        new(DisplayName, DateTimeOffset.UtcNow, status, null, null, default, null, message);
}
