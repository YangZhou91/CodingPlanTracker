using System;
using System.Text;
using FluentAssertions;
using PlanMeter.Core.Adapters;
using PlanMeter.Core.Models;
using Xunit;

namespace PlanMeter.Core.Tests;

public sealed class GrokBillingJsonParserTests
{
    private static GrokBillingSnapshot? Parse(string json) =>
        GrokBillingJsonParser.TryParse(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void Typed_monthly_period_near_reset_is_not_misclassified_as_weekly()
    {
        var result = Parse("""{"config":{"creditUsagePercent":96.25,"currentPeriod":{"type":"USAGE_PERIOD_TYPE_MONTHLY","start":"2026-12-01T00:00:00+08:00","end":"2027-01-01T00:00:00+08:00"},"productUsage":[{"usagePercent":12.3}]}}""");
        result.Should().NotBeNull();
        result!.UsedPercent.Should().Be(96.25);
        result.Kind.Should().Be(WindowKind.Monthly);
        result.ResetsAtUtc.Should().Be(new DateTimeOffset(2026,12,31,16,0,0,TimeSpan.Zero));
    }

    [Fact]
    public void Zero_elided_by_proto3_is_accepted_only_with_unified_valid_period()
    {
        var result = Parse("""{"config":{"currentPeriod":{"type":"USAGE_PERIOD_TYPE_WEEKLY","start":"2026-12-21T00:00:00Z","end":"2026-12-28T00:00:00Z"},"isUnifiedBillingUser":true}}""");
        result.Should().NotBeNull();
        result!.UsedPercent.Should().Be(0);
        result.Kind.Should().Be(WindowKind.Weekly);
    }

    [Fact]
    public void Explicit_zero_is_not_missing()
    {
        Parse("""{"config":{"creditUsagePercent":0}}""")!.UsedPercent.Should().Be(0);
    }

    [Fact]
    public void Legacy_monthly_explicit_amounts_are_supported()
    {
        var result = Parse("""{"config":{"monthlyLimit":{"val":"2000"},"used":{"val":500},"billingPeriodEnd":"2027-01-01T00:00:00Z"}}""");
        result.Should().NotBeNull();
        result!.UsedPercent.Should().Be(25);
        result.Kind.Should().Be(WindowKind.Monthly);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>blocked</html>")]
    [InlineData("{}")]
    [InlineData("""{"config":null}""")]
    [InlineData("""{"config":{}}""")]
    [InlineData("""{"config":{"isUnifiedBillingUser":true}}""")]
    [InlineData("""{"config":{"creditUsagePercent":-1}}""")]
    [InlineData("""{"config":{"creditUsagePercent":101}}""")]
    [InlineData("""{"config":{"creditUsagePercent":null}}""")]
    [InlineData("""{"config":{"creditUsagePercent":"45"}}""")]
    [InlineData("""{"config":{"productUsage":[{"usagePercent":20}]}}""")]
    [InlineData("""{"config":{"currentPeriod":{"type":"USAGE_PERIOD_TYPE_WEEKLY","start":"2026-12-21T00:00:00Z","end":"2026-12-28T00:00:00Z"}}}""")]
    [InlineData("""{"config":{"creditUsagePercent":20,"currentPeriod":{"type":"USAGE_PERIOD_TYPE_WEEKLY","start":"2026-12-21T00:00:00Z","end":"2026-12-20T00:00:00Z"}}}""")]
    [InlineData("""{"config":{"creditUsagePercent":20,"currentPeriod":{"type":"USAGE_PERIOD_TYPE_WEEKLY","start":"2026-12-21T00:00:00Z","end":"2026-12-28T00:00:00"}}}""")]
    [InlineData("""{"config":{"creditUsagePercent":20,"currentPeriod":{"type":"UNKNOWN","start":"2026-12-21T00:00:00Z","end":"2026-12-28T00:00:00Z"}}}""")]
    [InlineData("""{"config":{"monthlyLimit":{"val":0},"used":{}}}""")]
    [InlineData("""{"config":{"monthlyLimit":{"val":2000}}}""")]
    public void Invalid_or_missing_data_never_invents_a_quota(string json)
    {
        Parse(json).Should().BeNull();
    }
}
