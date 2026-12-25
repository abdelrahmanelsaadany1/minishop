using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MiniShop.Payment;

namespace MiniShop.Payment.Tests;

public class StripeGatewayTests
{
    private static StripeGateway Make(StubHandler handler) => new(
        new HttpClient(handler) { BaseAddress = new Uri("https://stripe.test/") },
        Options.Create(new StripeOptions { SecretKey = "sk_test_secret123", Currency = "egp" }),
        NullLogger<StripeGateway>.Instance);

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Succeeded_intent_is_Paid_and_request_is_form_encoded_with_Bearer_key()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"id":"pi_1","status":"succeeded"}"""));

        var result = await Make(handler).CreateAsync(new GatewayRequest(7, 250.50m, "EGP", "ORDER-7"));

        Assert.Equal(PaymentStatus.Paid, result.Status);
        Assert.Equal("pi_1", result.ProviderRef);
        Assert.Equal("Bearer", handler.LastRequest!.Headers.Authorization!.Scheme);
        Assert.Equal("https://stripe.test/v1/payment_intents", handler.LastRequest.RequestUri!.ToString());
        Assert.Contains("amount=25050", handler.LastBody);          // piasters
        Assert.Contains("currency=egp", handler.LastBody);
        Assert.Contains("payment_method=pm_card_visa", handler.LastBody);
        Assert.Contains("confirm=true", handler.LastBody);
    }

    [Fact]
    public async Task Amount_over_the_limit_uses_the_declined_test_card()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"id":"pi_2","status":"succeeded"}"""));

        await Make(handler).CreateAsync(new GatewayRequest(8, 15000m, "EGP", "ORDER-8"));

        Assert.Contains("payment_method=pm_card_chargeDeclined", handler.LastBody);
    }

    [Fact]
    public async Task Card_error_402_is_Declined_with_the_reason_not_an_exception()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.PaymentRequired,
            """{"error":{"type":"card_error","code":"card_declined","message":"Your card was declined.","payment_intent":{"id":"pi_3"}}}"""));

        var result = await Make(handler).CreateAsync(new GatewayRequest(9, 100m, "EGP", "ORDER-9"));

        Assert.Equal(PaymentStatus.Declined, result.Status);
        Assert.Equal("Your card was declined.", result.Reason);
        Assert.Equal("pi_3", result.ProviderRef);
    }

    [Fact]
    public async Task Wrong_key_401_becomes_DependencyUnavailable_without_leaking_the_key()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.Unauthorized,
            """{"error":{"type":"invalid_request_error","message":"Invalid API Key provided"}}"""));

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(
            () => Make(handler).CreateAsync(new GatewayRequest(1, 10m, "EGP", "ORDER-1")));

        Assert.DoesNotContain("sk_test_secret123", ex.Message);
    }

    [Fact]
    public async Task Processing_intent_is_Pending()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"id":"pi_4","status":"processing"}"""));

        var result = await Make(handler).CreateAsync(new GatewayRequest(1, 10m, "EGP", "ORDER-1"));

        Assert.Equal(PaymentStatus.Pending, result.Status);
    }

    [Fact]
    public async Task GetStatus_asks_Stripe_for_the_intent()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"id":"pi_5","status":"succeeded"}"""));

        var result = await Make(handler).GetStatusAsync("pi_5");

        Assert.Equal(PaymentStatus.Paid, result.Status);
        Assert.Equal(HttpMethod.Get, handler.LastRequest!.Method);
        Assert.EndsWith("/v1/payment_intents/pi_5", handler.LastRequest.RequestUri!.ToString());
    }
}
