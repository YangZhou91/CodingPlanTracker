using System;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PlanMeter.Core.Adapters;
using PlanMeter.Core.Credentials;
using PlanMeter.Core.Http;
using PlanMeter.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace PlanMeter.Core.Tests;

/// <summary>
/// Explicit operator-only live acceptance for Grok billing. Unlike the retired
/// web tracer, it uses the production adapter and the existing PlanMeter store.
/// Run only with the desktop app stopped, to avoid concurrent refresh rotation.
/// CI excludes Dogfood. Never logs raw account/billing payload or credentials.
/// </summary>
public sealed class GrokLiveTracerTests
{
    private readonly ITestOutputHelper _output;
    public GrokLiveTracerTests(ITestOutputHelper output) => _output = output;

    [Fact]
    [Trait("Category", "Dogfood")]
    public async Task Live_cli_credits_via_existing_planmeter_authorization()
    {
        Environment.GetEnvironmentVariable("PLANMETER_GROK_LIVE_BILLING")
            .Should().Be("1", "explicit live test opt-in and stop the desktop app first");

        var services = new ServiceCollection();
        services.AddPlanMeterGrokAuthClient();
        services.AddPlanMeterGrokBillingClient();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<System.Net.Http.IHttpClientFactory>();
        var tokens = new GrokTokenManager(factory);
        tokens.HasStoredToken.Should().BeTrue("authenticate in PlanMeter before starting the live test");
        var source = new GrokCredentialSource(tokens);
        var adapter = new GrokAdapter(factory, tokens);
        var reading = (await adapter.FetchUsageAsync(await source.ReadFreshAsync())).Reading;
        _output.WriteLine("Grok billing status={0}; window={1}", reading.Status, reading.MostBindingWindow);
        reading.Status.Should().BeOneOf(ReadingStatus.Ok, ReadingStatus.NearLimit);
        reading.HasFigure.Should().BeTrue();
    }
}
