using System;
using System.Globalization;
using System.Text.Json;
using PlanMeter.Core.Models;

namespace PlanMeter.Core.Adapters;

internal sealed record GrokBillingSnapshot(double UsedPercent, WindowKind Kind, DateTimeOffset? ResetsAtUtc);

/// <summary>
/// JSON contract from Grok Build's upstream billing.rs; no heuristic byte scan.
/// Only the aggregate included-credit percentage is reported, never per-product
/// share or prepaid/on-demand balances. All upstream data is untrusted.
/// </summary>
internal static class GrokBillingJsonParser
{
    public static GrokBillingSnapshot? TryParse(byte[] utf8)
    {
        try
        {
            using var document = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 32 });
            if (!Property(document.RootElement, "config", out var config) ||
                config.ValueKind != JsonValueKind.Object)
                return null;

            WindowKind kind = WindowKind.Credits;
            DateTimeOffset? reset = null;
            bool typedPeriod = false;
            if (Property(config, "currentPeriod", out var period))
            {
                if (period.ValueKind != JsonValueKind.Object ||
                    !Property(period, "type", out var type) || type.ValueKind != JsonValueKind.String)
                    return null;
                kind = type.GetString() switch
                {
                    "USAGE_PERIOD_TYPE_WEEKLY" => WindowKind.Weekly,
                    "USAGE_PERIOD_TYPE_MONTHLY" => WindowKind.Monthly,
                    _ => WindowKind.Credits,
                };
                if (kind == WindowKind.Credits ||
                    !TryDate(period, "start", out var start) ||
                    !TryDate(period, "end", out var end) || end <= start)
                    return null;
                reset = end;
                typedPeriod = true;
            }

            double percent;
            if (Property(config, "creditUsagePercent", out var explicitUsage))
            {
                if (explicitUsage.ValueKind != JsonValueKind.Number ||
                    !explicitUsage.TryGetDouble(out percent))
                    return null;
            }
            else if (Property(config, "monthlyLimit", out var limitEl) &&
                     Property(config, "used", out var usedEl))
            {
                // Legacy explicit monthly credit amounts (Cent.val is proto3 optional zero).
                if (!TryCents(limitEl, out long limit) || limit <= 0 ||
                    !TryCents(usedEl, out long used) || used < 0)
                    return null;
                percent = used * 100.0 / limit;
                if (!typedPeriod)
                {
                    kind = WindowKind.Monthly;
                    if (Property(config, "billingPeriodEnd", out _))
                    {
                        if (!TryDate(config, "billingPeriodEnd", out var legacyEnd)) return null;
                        reset = legacyEnd;
                    }
                }
            }
            else if (typedPeriod &&
                     Property(config, "isUnifiedBillingUser", out var unified) &&
                     unified.ValueKind == JsonValueKind.True &&
                     !Property(config, "monthlyLimit", out _) && !Property(config, "used", out _))
            {
                // Protobuf JSON omits default zero scalars. Only a typed/valid period with
                // affirmative unified credits metadata establishes the zero-usage shape.
                percent = 0;
            }
            else
            {
                return null;
            }

            if (!double.IsFinite(percent) || percent < 0 || percent > 100) return null;
            return new GrokBillingSnapshot(percent, kind, reset);
        }
        catch (JsonException) { return null; }
    }

    private static bool Property(JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out value);
    }

    private static bool TryCents(JsonElement element, out long cents)
    {
        cents = 0;
        if (element.ValueKind != JsonValueKind.Object) return false;
        if (!element.TryGetProperty("val", out var val)) return true;
        return val.ValueKind == JsonValueKind.Number
            ? val.TryGetInt64(out cents)
            : val.ValueKind == JsonValueKind.String &&
              long.TryParse(val.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out cents);
    }

    private static bool TryDate(JsonElement parent, string name, out DateTimeOffset value)
    {
        value = default;
        if (!Property(parent, name, out var item) || item.ValueKind != JsonValueKind.String)
            return false;
        string? date = item.GetString();
        // ISO/RFC3339 with an explicit timezone, never assume the host local timezone.
        if (date is null || date.Length < 20 || date[10] != 'T' ||
            !(date.EndsWith('Z') ||
              (date.Length >= 25 && (date[^6] is '+' or '-') && date[^3] == ':')))
            return false;
        if (!DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var parsed))
            return false;
        value = parsed.ToUniversalTime();
        return true;
    }
}
