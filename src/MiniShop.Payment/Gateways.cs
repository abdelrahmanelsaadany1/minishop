using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace MiniShop.Payment;

/// <summary>
/// Pretend provider so the whole shop runs with NO Paymob account.
/// Rule: amount over 5000 = declined (so you can see a declined card), otherwise paid.
/// </summary>
public class FakeGateway : IPaymentGateway
{
    public string Name => "Fake";

    public Task<GatewayResult> CreateAsync(GatewayRequest request, CancellationToken ct = default)
    {
        var providerRef = "fake-" + Guid.NewGuid().ToString("N")[..10];
        var result = request.Amount > 5000m
            ? new GatewayResult(PaymentStatus.Declined, providerRef, null, "Insufficient funds (fake rule: amount over 5000)")
            : new GatewayResult(PaymentStatus.Paid, providerRef, null, null);
        return Task.FromResult(result);
    }

    public Task<GatewayResult> GetStatusAsync(string providerRef, CancellationToken ct = default) =>
        Task.FromResult(new GatewayResult(PaymentStatus.Paid, providerRef, null, null));
}

public class PaymobOptions
{
    public string BaseUrl { get; set; } = "https://accept.paymob.com/";
    public string CheckoutBaseUrl { get; set; } = "https://eg.checkout.paymob.com/";

    // SECRETS: never in appsettings.json. Set them with `dotnet user-secrets` (see README).
    public string SecretKey { get; set; } = "";
    public string PublicKey { get; set; } = "";
    public int IntegrationId { get; set; }

    // NOT VERIFIED: the docs page we could read did not show the exact path. Check the
    // "Create Intention" page of the Paymob docs and fix here (config only, no code change).
    public string IntentionPath { get; set; } = "v1/intention/";

    // Test billing data. Paymob's docs confirm only phone_number as required in the error example.
    public string BillingPhone { get; set; } = "01010101010";
    public string BillingName { get; set; } = "Test Customer";
    public string BillingEmail { get; set; } = "test@example.com";

    public int RateLimitPermits { get; set; } = 10;
    public int RateLimitWindowSeconds { get; set; } = 60;
}

/// <summary>
/// Paymob "Intention API" (docs read 2026-12-24): POST with header "Authorization: Token {secret key}",
/// amount in piasters (cents), answer has client_secret; customer then pays at
/// {checkout}/?publicKey=...&amp;clientSecret=...
/// NOT TESTED against real Paymob yet (no test keys were available when this was written).
/// </summary>
public class PaymobGateway(HttpClient http, IOptions<PaymobOptions> options, ILogger<PaymobGateway> log) : IPaymentGateway
{
    private readonly PaymobOptions _o = options.Value;
    public string Name => "Paymob";

    public async Task<GatewayResult> CreateAsync(GatewayRequest request, CancellationToken ct = default)
    {
        var piasters = (long)Math.Round(request.Amount * 100m, MidpointRounding.AwayFromZero);

        var body = new
        {
            amount = piasters,
            currency = request.Currency,
            payment_methods = new[] { _o.IntegrationId },   // integer, as the docs say
            items = new[] { new { name = request.Reference, amount = piasters, description = "MiniShop order", quantity = 1 } },
            billing_data = new
            {
                first_name = _o.BillingName,
                last_name = "Customer",
                email = _o.BillingEmail,
                phone_number = _o.BillingPhone
            },
            special_reference = request.Reference
        };

        using var message = new HttpRequestMessage(HttpMethod.Post, _o.IntentionPath) { Content = JsonContent.Create(body) };
        message.Headers.Authorization = new AuthenticationHeaderValue("Token", _o.SecretKey);   // "Token", not "Bearer"

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new DependencyUnavailableException("Paymob", "Paymob is not reachable.", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                // Log the status only. Never log the secret key.
                log.LogWarning("Paymob answered {StatusCode} to create-intention", (int)response.StatusCode);
                throw new DependencyUnavailableException("Paymob", $"Paymob answered {(int)response.StatusCode}.");
            }

            var data = await response.Content.ReadFromJsonAsync<IntentionResponse>(cancellationToken: ct)
                       ?? throw new DependencyUnavailableException("Paymob", "Paymob sent an empty answer.");

            var url = $"{_o.CheckoutBaseUrl.TrimEnd('/')}/?publicKey={Uri.EscapeDataString(_o.PublicKey)}&clientSecret={Uri.EscapeDataString(data.ClientSecret ?? "")}";
            return new GatewayResult(PaymentStatus.Pending, data.Id, url, null);
        }
    }

    public Task<GatewayResult> GetStatusAsync(string providerRef, CancellationToken ct = default)
    {
        // TODO (later lesson): call Paymob's "Transaction Inquiry" API. We could not read its page
        // in the docs, so we do not guess. Until then a Pending payment stays Pending.
        return Task.FromResult(new GatewayResult(PaymentStatus.Pending, providerRef, null, null));
    }

    private record IntentionResponse(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("client_secret")] string? ClientSecret);
}

/// <summary>
/// CLIENT-side rate limit: we protect Paymob (and ourselves) by never sending more than N calls per window.
/// Over the limit we do not even call Paymob: we fail fast with DependencyUnavailableException (503 to the caller).
/// </summary>
public class RateLimitingHandler(RateLimiter limiter, ILogger<RateLimitingHandler> log) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var lease = await limiter.AcquireAsync(1, ct);
        if (!lease.IsAcquired)
        {
            log.LogWarning("Client-side rate limit reached: not calling the payment provider");
            throw new DependencyUnavailableException("Payment provider", "Too many calls to the payment provider. Try again soon.");
        }
        return await base.SendAsync(request, ct);
    }
}
