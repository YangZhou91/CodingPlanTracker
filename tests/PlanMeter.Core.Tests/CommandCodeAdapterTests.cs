using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PlanMeter.Core.Adapters;
using PlanMeter.Core.Http;
using PlanMeter.Core.Models;
using Xunit;

namespace PlanMeter.Core.Tests;

public sealed class CommandCodeAdapterTests
{
    // Synthetic shape from community-reported issue #675; not a live account capture.
    private const string Fixture = """
        {"credits":{"monthlyCredits":30,"purchasedCredits":12},
         "windowLimits":{"fiveHour":{"used":7,"cap":14,"resetAt":"2026-12-24T01:00:00Z"},
                         "weekly":{"used":28,"cap":35,"resetAt":"2026-12-29T16:30:00+08:00"}}}
        """;

    [Fact]
    public async Task Fetches_exact_read_only_route_using_only_user_key()
    {
        var handler = new Handler(_ => Json(Fixture));
        var adapter = new CommandCodeAdapter(new Factory(handler));
        var result = await adapter.FetchUsageAsync("synthetic-key");
        handler.Calls.Should().Be(1);
        handler.Method.Should().Be(HttpMethod.Get);
        handler.Path.Should().Be("https://api.commandcode.ai/alpha/billing/credits");
        handler.Scheme.Should().Be("Bearer");
        handler.Key.Should().Be("synthetic-key");
        result.Reading.Status.Should().Be(ReadingStatus.NearLimit);
        result.Reading.MostBindingWindow.Should().Be(WindowKind.Weekly);
        result.Reading.RemainingPct.Should().BeApproximately(20, 0.001);
        result.Reading.AllWindows.Should().HaveCount(2);
        result.Reading.AllWindows![0].ResetsAtUtc.Should().Be(DateTimeOffset.Parse("2026-12-24T01:00:00Z"));
        result.Reading.AllWindows![1].ResetsAtUtc.Should().Be(DateTimeOffset.Parse("2026-12-29T08:30:00Z"));
    }

    [Fact]
    public async Task Empty_key_never_calls_http_and_cancellation_propagates()
    {
        var handler = new Handler(_ => Json(Fixture));
        var adapter = new CommandCodeAdapter(new Factory(handler));
        (await adapter.FetchUsageAsync(null)).Reading.Status.Should().Be(ReadingStatus.NotLoggedIn);
        (await adapter.FetchUsageAsync("  ")).Reading.Status.Should().Be(ReadingStatus.NotLoggedIn);
        handler.Calls.Should().Be(0);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Func<Task> cancel = () => adapter.FetchUsageAsync("synthetic", cts.Token);
        await cancel.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(401, ReadingStatus.NotLoggedIn)]
    [InlineData(403, ReadingStatus.Error)]
    [InlineData(404, ReadingStatus.Error)]
    [InlineData(500, ReadingStatus.Error)]
    [InlineData(302, ReadingStatus.Error)]
    public async Task Errors_are_distinct_and_do_not_render_or_leak_body(int status, ReadingStatus expected)
    {
        var handler = new Handler(_ => new HttpResponseMessage((HttpStatusCode)status)
            { Content = new StringContent("raw-secret-and-account") });
        var reading = await new CommandCodeAdapter(new Factory(handler)).TestFetchAsync("raw-secret");
        reading.Status.Should().Be(expected);
        reading.HasFigure.Should().BeFalse();
        reading.ErrorMessage.Should().NotContain("raw-secret");
        handler.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Rate_limit_carries_retry_after()
    {
        var handler = new Handler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(3));
            return response;
        });
        var result = await new CommandCodeAdapter(new Factory(handler)).FetchUsageAsync("synthetic");
        result.Reading.Status.Should().Be(ReadingStatus.Error);
        result.RetryAfter.Should().Be(TimeSpan.FromMinutes(3));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{\"windowLimits\":{\"fiveHour\":{\"used\":1,\"cap\":14}}}")]
    [InlineData("{\"windowLimits\":{\"fiveHour\":{\"used\":0,\"cap\":0},\"weekly\":{\"used\":1,\"cap\":35}}}")]
    [InlineData("{\"windowLimits\":{\"fiveHour\":{\"used\":-1,\"cap\":14},\"weekly\":{\"used\":1,\"cap\":35}}}")]
    [InlineData("{\"windowLimits\":{\"fiveHour\":{\"used\":\"0\",\"cap\":14},\"weekly\":{\"used\":1,\"cap\":35}}}")]
    [InlineData("{\"windowLimits\":{\"fiveHour\":{\"used\":1e999,\"cap\":14},\"weekly\":{\"used\":1,\"cap\":35}}}")]
    [InlineData("broken")]
    public async Task Invalid_or_incomplete_windows_fail_closed(string body)
    {
        var adapter = new CommandCodeAdapter(new Factory(new Handler(_ => Json(body))));
        var reading = await adapter.TestFetchAsync("synthetic");
        reading.Status.Should().Be(ReadingStatus.Error);
        reading.UsedPct.Should().BeNull();
        reading.RemainingPct.Should().BeNull();
    }

    [Fact]
    public async Task Html_and_network_fail_without_leaking_token()
    {
        var html = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("<html>Cloudflare</html>", Encoding.UTF8, "text/html") });
        var htmlResult = await new CommandCodeAdapter(new Factory(html)).FetchUsageAsync("synthetic");
        htmlResult.Reading.Status.Should().Be(ReadingStatus.Error);
        var network = new Handler(_ => throw new HttpRequestException("synthetic private value"));
        var networkResult = await new CommandCodeAdapter(new Factory(network)).FetchUsageAsync("synthetic");
        networkResult.Reading.Status.Should().Be(ReadingStatus.Error);
        networkResult.Reading.ErrorMessage.Should().NotContain("synthetic");
    }

    [Fact]
    public void Zero_usage_and_over_cap_and_optional_explicit_monthly_are_correct()
    {
        using var doc = JsonDocument.Parse("""
        {"windowLimits":{
          "fiveHour":{"used":0,"cap":14,"resetAt":"2026-12-24T01:00:00"},
          "weekly":{"used":100,"cap":35,"resetAt":"not-a-date"},
          "monthly":{"used":20,"cap":50,"resetAt":"2027-01-02T00:00:00Z"}}}
        """);
        var result = CommandCodeAdapter.Normalize(doc.RootElement, DateTimeOffset.UtcNow);
        result.AllWindows.Should().HaveCount(3);
        result.AllWindows![0].RemainingPct.Should().Be(100);
        result.AllWindows![0].ResetsAtUtc.Should().BeNull();
        result.AllWindows![1].RemainingPct.Should().Be(0);
        result.AllWindows![1].ResetsAtUtc.Should().BeNull();
        result.AllWindows![2].RemainingPct.Should().Be(60);
        result.MostBindingWindow.Should().Be(WindowKind.Weekly);
    }

    [Theory]
    [InlineData(0, 70, 0)]
    [InlineData(35, 70, 50)]
    [InlineData(70, 70, 100)]
    public void Explicit_grant_uses_only_included_balance(double remaining, double grant, double expectedPct)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            credits = new { monthlyCredits = remaining, monthlyCreditsGranted = grant, purchasedCredits = 1000, freeCredits = 30 },
            windowLimits = new { fiveHour = new { used = 0, cap = 14 }, weekly = new { used = 0, cap = 35 } },
        }));
        var result = CommandCodeAdapter.Normalize(doc.RootElement, DateTimeOffset.UtcNow);
        var monthly = result.AllWindows!.Single(w => w.Kind == WindowKind.Monthly);
        monthly.RemainingPct.Should().BeApproximately(expectedPct, 0.001);
        monthly.ResetsAtUtc.Should().BeNull();
    }

    [Fact]
    public void Explicit_grant_smaller_than_remaining_produces_no_monthly_meter()
    {
        using var doc = JsonDocument.Parse(Fixture.Replace(""" "monthlyCredits":30 """.Trim(), """ "monthlyCredits":30,"monthlyCreditsGranted":5 """.Trim()));
        CommandCodeAdapter.Normalize(doc.RootElement, DateTimeOffset.UtcNow).AllWindows.Should().HaveCount(2);
    }

    [Fact]
    public void Actual_DI_client_has_exact_host_timeout_size_bound_and_no_redirect()
    {
        var services = new ServiceCollection().AddPlanMeterCommandCodeClient();
        using var serviceProvider = services.BuildServiceProvider();
        using var client = serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpExtensions.CommandCodeClientName);
        client.BaseAddress.Should().Be(new Uri("https://api.commandcode.ai/"));
        client.Timeout.Should().Be(TimeSpan.FromSeconds(15));
        client.MaxResponseContentBufferSize.Should().Be(256 * 1024);
        var primary = serviceProvider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(HttpExtensions.CommandCodeClientName);
        while (primary is DelegatingHandler { InnerHandler: not null } d) primary = d.InnerHandler;
        var socket = primary.Should().BeOfType<SocketsHttpHandler>().Subject;
        socket.AllowAutoRedirect.Should().BeFalse();
        socket.UseCookies.Should().BeFalse();
        var adapter = new CommandCodeAdapter(serviceProvider.GetRequiredService<IHttpClientFactory>());
        adapter.RequiresManualKey.Should().BeTrue();
        adapter.QualifierText.Should().Be("BETA");
        adapter.AuthFamily.Should().Be(AuthFamily.Key);
        adapter.SupportsOAuthLogin.Should().BeFalse();
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage,HttpResponseMessage> response) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? Path { get; private set; }
        public HttpMethod? Method { get; private set; }
        public string? Scheme { get; private set; }
        public string? Key { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Path = request.RequestUri!.AbsoluteUri;
            Method = request.Method;
            Scheme = request.Headers.Authorization?.Scheme;
            Key = request.Headers.Authorization?.Parameter;
            return Task.FromResult(response(request));
        }
    }

    private sealed class Factory(Handler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            name.Should().Be(HttpExtensions.CommandCodeClientName);
            return new HttpClient(handler, disposeHandler: false) {BaseAddress = new Uri(HttpExtensions.CommandCodeBaseUrl)};
        }
    }
}
