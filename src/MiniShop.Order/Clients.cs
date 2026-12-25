using System.Net;
using System.Net.Http.Json;

namespace MiniShop.Order;

/// <summary>Typed HttpClient for Catalog. The HttpClient is injected and configured in Program.cs.</summary>
public class CatalogClient(HttpClient http, ILogger<CatalogClient> log) : ICatalogClient
{
    public async Task<ProductDto?> GetProductAsync(int productId, CancellationToken ct = default)
    {
        try
        {
            using var response = await http.GetAsync($"products/{productId}", ct);

            if (response.StatusCode == HttpStatusCode.NotFound) return null;   // expected: product does not exist

            if (!response.IsSuccessStatusCode)
                throw new DependencyUnavailableException("Catalog", $"Catalog answered {(int)response.StatusCode}.");

            return await response.Content.ReadFromJsonAsync<ProductDto>(cancellationToken: ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            log.LogWarning("Catalog call failed: {Message}", ex.Message);
            throw new DependencyUnavailableException("Catalog", "Catalog is not reachable.", ex);
        }
    }
}

/// <summary>Typed HttpClient for Payment.</summary>
public class PaymentClient(HttpClient http, ILogger<PaymentClient> log) : IPaymentClient
{
    private record ChargeRequest(int OrderId, decimal Amount, string Currency);

    public async Task<PaymentDto> ChargeAsync(int orderId, decimal amount, string currency, CancellationToken ct = default)
    {
        try
        {
            using var response = await http.PostAsJsonAsync("payments", new ChargeRequest(orderId, amount, currency), ct);

            if (!response.IsSuccessStatusCode)
                throw new DependencyUnavailableException("Payment", $"Payment answered {(int)response.StatusCode}.");

            return (await response.Content.ReadFromJsonAsync<PaymentDto>(cancellationToken: ct))
                   ?? throw new DependencyUnavailableException("Payment", "Payment sent an empty answer.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            log.LogWarning("Payment call failed: {Message}", ex.Message);
            throw new DependencyUnavailableException("Payment", "Payment is not reachable.", ex);
        }
    }
}

/// <summary>Copies the current TrackId into every outgoing call, so the next service logs the same id.</summary>
public class TrackIdHandler(ITrackIdAccessor track) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(track.TrackId))
            request.Headers.TryAddWithoutValidation(TrackIdMiddleware.HeaderName, track.TrackId);
        return base.SendAsync(request, ct);
    }
}
