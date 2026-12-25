using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MiniShop.Payment;
using PaymentModel = MiniShop.Payment.Payment;

namespace MiniShop.Payment.Tests;

// ---------- fakes ----------
class FakePaymentRepository : IPaymentRepository
{
    public List<PaymentModel> Items { get; } = new();
    public Task<PaymentModel> AddAsync(PaymentModel p) { p.Id = Items.Count + 1; Items.Add(p); return Task.FromResult(p); }
    public Task UpdateAsync(PaymentModel p) => Task.CompletedTask;
    public Task<PaymentModel?> GetAsync(int id) => Task.FromResult(Items.FirstOrDefault(p => p.Id == id));
}

class FakeProvider : IPaymentGateway
{
    public string Name => "FakeProvider";
    public GatewayResult Result { get; set; } = new(PaymentStatus.Paid, "ref-1", null, null);
    public GatewayResult StatusResult { get; set; } = new(PaymentStatus.Paid, "ref-1", null, null);
    public bool Down { get; set; }
    public GatewayRequest? LastRequest { get; private set; }

    public Task<GatewayResult> CreateAsync(GatewayRequest request, CancellationToken ct = default)
    {
        LastRequest = request;
        return Down ? throw new DependencyUnavailableException("Paymob", "down") : Task.FromResult(Result);
    }

    public Task<GatewayResult> GetStatusAsync(string providerRef, CancellationToken ct = default) => Task.FromResult(StatusResult);
}

class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public HttpRequestMessage? LastRequest { get; private set; }
    public string? LastBody { get; private set; }
    public int Calls { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls++;
        LastRequest = request;
        LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        return respond(request);
    }
}

// ---------- PaymentService ----------
public class PaymentServiceTests
{
    private readonly FakePaymentRepository _repo = new();
    private readonly FakeProvider _provider = new();

    private PaymentService Make() =>
        new(_repo, _provider, new TrackIdAccessor { TrackId = "t1" }, NullLogger<PaymentService>.Instance);

    [Fact]
    public async Task Paid_result_is_saved_as_Paid()
    {
        var result = await Make().CreateAsync(new CreatePaymentRequest(5, 100m, "egp"));

        Assert.Equal(CreatePaymentOutcome.Created, result.Outcome);
        Assert.Equal(PaymentStatus.Paid, result.Payment!.Status);
        Assert.Equal("EGP", result.Payment.Currency);          // upper-cased
        Assert.Equal("ORDER-5", _provider.LastRequest!.Reference);
        Assert.Equal("FakeProvider", result.Payment.Provider);
    }

    [Fact]
    public async Task Declined_result_keeps_the_reason_and_is_not_an_exception()
    {
        _provider.Result = new(PaymentStatus.Declined, "ref-2", null, "Insufficient funds");

        var result = await Make().CreateAsync(new CreatePaymentRequest(5, 100m, "EGP"));

        Assert.Equal(PaymentStatus.Declined, result.Payment!.Status);
        Assert.Equal("Insufficient funds", result.Payment.FailureReason);
    }

    [Fact]
    public async Task Pending_result_keeps_the_checkout_url()
    {
        _provider.Result = new(PaymentStatus.Pending, "intent-9", "https://checkout.example/?x=1", null);

        var result = await Make().CreateAsync(new CreatePaymentRequest(5, 100m, null));

        Assert.Equal(PaymentStatus.Pending, result.Payment!.Status);
        Assert.Equal("https://checkout.example/?x=1", result.Payment.CheckoutUrl);
        Assert.Equal("EGP", result.Payment.Currency);          // default currency
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(5, 0)]
    [InlineData(5, -1)]
    public async Task Invalid_input_is_rejected_and_nothing_is_saved(int orderId, decimal amount)
    {
        var result = await Make().CreateAsync(new CreatePaymentRequest(orderId, amount, "EGP"));

        Assert.Equal(CreatePaymentOutcome.InvalidRequest, result.Outcome);
        Assert.Empty(_repo.Items);
        Assert.Null(_provider.LastRequest);
    }

    [Fact]
    public async Task Provider_down_throws_and_payment_stays_Pending()
    {
        _provider.Down = true;

        await Assert.ThrowsAsync<DependencyUnavailableException>(
            () => Make().CreateAsync(new CreatePaymentRequest(5, 100m, "EGP")));

        Assert.Equal(PaymentStatus.Pending, Assert.Single(_repo.Items).Status);
    }

    [Fact]
    public async Task Refresh_updates_a_pending_payment()
    {
        _provider.Result = new(PaymentStatus.Pending, "intent-9", "https://checkout.example/", null);
        var svc = Make();
        await svc.CreateAsync(new CreatePaymentRequest(5, 100m, "EGP"));

        var refreshed = await svc.RefreshAsync(1);

        Assert.Equal(PaymentStatus.Paid, refreshed!.Status);
    }

    [Fact]
    public async Task Refresh_of_unknown_payment_returns_null()
    {
        Assert.Null(await Make().RefreshAsync(404));
    }
}

// ---------- FakeGateway rule ----------
public class FakeGatewayTests
{
    [Theory]
    [InlineData(100, PaymentStatus.Paid)]
    [InlineData(5000, PaymentStatus.Paid)]
    [InlineData(5000.01, PaymentStatus.Declined)]
    [InlineData(15000, PaymentStatus.Declined)]
    public async Task Amount_over_5000_is_declined(double amount, PaymentStatus expected)
    {
        var result = await new FakeGateway().CreateAsync(new GatewayRequest(1, (decimal)amount, "EGP", "ORDER-1"));

        Assert.Equal(expected, result.Status);
    }
}

// ---------- PaymobGateway with a fake HttpMessageHandler (no real Paymob call) ----------
public class PaymobGatewayTests
{
    private static PaymobGateway Make(StubHandler handler) => new(
        new HttpClient(handler) { BaseAddress = new Uri("https://paymob.test/") },
        Options.Create(new PaymobOptions
        {
            SecretKey = "test-secret",
            PublicKey = "test-public",
            IntegrationId = 4321,
            CheckoutBaseUrl = "https://checkout.test/"
        }),
        NullLogger<PaymobGateway>.Instance);

    [Fact]
    public async Task Sends_Token_header_amount_in_piasters_and_integration_id_as_a_number()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent("""{"id":"int_1","client_secret":"cs_abc"}""", Encoding.UTF8, "application/json")
        });

        var result = await Make(handler).CreateAsync(new GatewayRequest(7, 250.50m, "EGP", "ORDER-7"));

        // header: "Token test-secret" (not Bearer)
        Assert.Equal("Token", handler.LastRequest!.Headers.Authorization!.Scheme);
        Assert.Equal("test-secret", handler.LastRequest.Headers.Authorization.Parameter);

        using var doc = JsonDocument.Parse(handler.LastBody!);
        var root = doc.RootElement;
        Assert.Equal(25050, root.GetProperty("amount").GetInt64());               // piasters
        Assert.Equal("EGP", root.GetProperty("currency").GetString());
        Assert.Equal(JsonValueKind.Number, root.GetProperty("payment_methods")[0].ValueKind);   // integer, not string
        Assert.Equal(4321, root.GetProperty("payment_methods")[0].GetInt32());
        Assert.Equal("ORDER-7", root.GetProperty("special_reference").GetString());

        Assert.Equal(PaymentStatus.Pending, result.Status);
        Assert.Equal("int_1", result.ProviderRef);
        Assert.Equal("https://checkout.test/?publicKey=test-public&clientSecret=cs_abc", result.CheckoutUrl);
    }

    [Fact]
    public async Task Provider_error_becomes_DependencyUnavailable_and_does_not_leak_the_secret()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(
            () => Make(handler).CreateAsync(new GatewayRequest(1, 10m, "EGP", "ORDER-1")));

        Assert.DoesNotContain("test-secret", ex.Message);
    }
}

// ---------- Client-side rate limit ----------
public class RateLimitingHandlerTests
{
    [Fact]
    public async Task Calls_over_the_limit_are_blocked_before_reaching_the_provider()
    {
        var inner = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var limiter = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit = 2,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
        var handler = new RateLimitingHandler(limiter, NullLogger<RateLimitingHandler>.Instance) { InnerHandler = inner };
        var client = new HttpClient(handler);

        await client.GetAsync("http://x.test/");
        await client.GetAsync("http://x.test/");
        await Assert.ThrowsAsync<DependencyUnavailableException>(() => client.GetAsync("http://x.test/"));

        Assert.Equal(2, inner.Calls);   // the third call never reached the provider
    }
}

// ---------- Global exception handler ----------
public class GlobalExceptionHandlerTests
{
    [Fact]
    public async Task Provider_down_becomes_503()
    {
        var handler = new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance, new TrackIdAccessor { TrackId = "trk-2" });
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await handler.TryHandleAsync(context, new DependencyUnavailableException("Paymob", "x"), default);

        Assert.Equal(503, context.Response.StatusCode);
    }

    [Fact]
    public async Task Unknown_exception_becomes_500()
    {
        var handler = new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance, new TrackIdAccessor());
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await handler.TryHandleAsync(context, new Exception("x"), default);

        Assert.Equal(500, context.Response.StatusCode);
    }
}
