using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace MiniShop.Payment;

public class StripeOptions
{
    public string BaseUrl { get; set; } = "https://api.stripe.com/";

    // SECRET: set with `dotnet user-secrets`, never in appsettings.json.
    public string SecretKey { get; set; } = "";

    public string Currency { get; set; } = "egp";

    // TEST ONLY. Stripe has built-in test payment methods, so no card number is typed anywhere:
    //   pm_card_visa           -> payment succeeds
    //   pm_card_chargeDeclined -> card is declined
    // Same rule as the Fake provider: amount over this value uses the declined test card.
    public decimal DeclineAbove { get; set; } = 5000m;

    public int RateLimitPermits { get; set; } = 20;
    public int RateLimitWindowSeconds { get; set; } = 60;
}

/// <summary>
/// Stripe PaymentIntents API in TEST mode (sandbox key). Creates and confirms a payment in one call.
/// Amounts are in the smallest unit (piasters for EGP), like Paymob.
/// </summary>
public class StripeGateway(HttpClient http, IOptions<StripeOptions> options, ILogger<StripeGateway> log) : IPaymentGateway
{
    private readonly StripeOptions _o = options.Value;
    public string Name => "Stripe";

    public async Task<GatewayResult> CreateAsync(GatewayRequest request, CancellationToken ct = default)
    {
        var minorUnits = (long)Math.Round(request.Amount * 100m, MidpointRounding.AwayFromZero);
        var testMethod = request.Amount > _o.DeclineAbove ? "pm_card_chargeDeclined" : "pm_card_visa";

        var form = new Dictionary<string, string>
        {
            ["amount"] = minorUnits.ToString(),
            ["currency"] = request.Currency.ToLowerInvariant(),
            ["payment_method"] = testMethod,
            ["confirm"] = "true",
            ["automatic_payment_methods[enabled]"] = "true",
            ["automatic_payment_methods[allow_redirects]"] = "never",
            ["description"] = request.Reference,
            ["metadata[order_id]"] = request.OrderId.ToString()
        };

        using var message = new HttpRequestMessage(HttpMethod.Post, "v1/payment_intents") { Content = new FormUrlEncodedContent(form) };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _o.SecretKey);

        return await SendAsync(message, ct);
    }

    public async Task<GatewayResult> GetStatusAsync(string providerRef, CancellationToken ct = default)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, $"v1/payment_intents/{Uri.EscapeDataString(providerRef)}");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _o.SecretKey);
        return await SendAsync(message, ct);
    }

    private async Task<GatewayResult> SendAsync(HttpRequestMessage message, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new DependencyUnavailableException("Stripe", "Stripe is not reachable.", ex);
        }

        using (response)
        {
            var json = await response.Content.ReadAsStringAsync(ct);
            JsonElement root;
            try { root = JsonDocument.Parse(json).RootElement; }
            catch (JsonException) { throw new DependencyUnavailableException("Stripe", $"Stripe answered {(int)response.StatusCode} with a non-JSON body."); }

            // 402 + card_error = the card was declined. This is a normal business result, not a failure.
            if (root.TryGetProperty("error", out var error))
            {
                var type = error.TryGetProperty("type", out var t) ? t.GetString() : null;
                var reason = error.TryGetProperty("message", out var m) ? m.GetString() : "Card declined";
                var intentId = error.TryGetProperty("payment_intent", out var pi) && pi.TryGetProperty("id", out var pid) ? pid.GetString() : null;

                if (type == "card_error")
                    return new GatewayResult(PaymentStatus.Declined, intentId, null, reason);

                // Wrong key, bad parameter, Stripe down... Log Stripe's message (never the key), tell the caller "unavailable".
                log.LogWarning("Stripe answered {StatusCode} {ErrorType}: {Reason}", (int)response.StatusCode, type, reason);
                throw new DependencyUnavailableException("Stripe", $"Stripe answered {(int)response.StatusCode}.");
            }

            if (!response.IsSuccessStatusCode)
                throw new DependencyUnavailableException("Stripe", $"Stripe answered {(int)response.StatusCode}.");

            var id = root.GetProperty("id").GetString();
            var status = root.TryGetProperty("status", out var s) ? s.GetString() : null;

            return status switch
            {
                "succeeded" => new GatewayResult(PaymentStatus.Paid, id, null, null),
                "canceled" => new GatewayResult(PaymentStatus.Declined, id, null, "Payment was canceled"),
                "requires_payment_method" => new GatewayResult(PaymentStatus.Declined, id, null, "Payment method failed"),
                _ => new GatewayResult(PaymentStatus.Pending, id, null, null)   // processing, requires_action...
            };
        }
    }
}
