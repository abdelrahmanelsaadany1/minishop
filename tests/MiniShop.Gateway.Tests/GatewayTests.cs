using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace MiniShop.Gateway.Tests;

public class RateLimitTests
{
    // Start the real gateway in memory, with a small limit so the test is fast.
    private static WebApplicationFactory<Program> MakeGateway(int permits) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RateLimit:PermitLimit"] = permits.ToString(),
                ["RateLimit:WindowSeconds"] = "60"
            })));

    [Fact]
    public async Task Requests_within_the_limit_get_200_then_the_next_ones_get_429()
    {
        await using var factory = MakeGateway(permits: 3);
        var client = factory.CreateClient();

        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
            codes.Add((await client.GetAsync("/ping")).StatusCode);

        Assert.Equal(
            new[] { HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests },
            codes);
    }

    [Fact]
    public async Task The_429_answer_is_a_clear_problem_json_message()
    {
        await using var factory = MakeGateway(permits: 1);
        var client = factory.CreateClient();

        await client.GetAsync("/ping");
        var blocked = await client.GetAsync("/ping");

        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.Equal("application/problem+json", blocked.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Too many requests", await blocked.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Health_endpoint_is_never_rate_limited()
    {
        await using var factory = MakeGateway(permits: 1);
        var client = factory.CreateClient();

        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
    }

    [Fact]
    public async Task Gateway_creates_a_TrackId_header_when_the_caller_sends_none()
    {
        await using var factory = MakeGateway(permits: 10);
        var client = factory.CreateClient();

        var response = await client.GetAsync("/ping");

        Assert.True(response.Headers.TryGetValues("X-Track-Id", out var values));
        Assert.False(string.IsNullOrWhiteSpace(values!.Single()));
    }
}
