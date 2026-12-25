using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using MiniShop.Order;
using OrderModel = MiniShop.Order.Order;

namespace MiniShop.Order.Tests;

// ---------- fakes ----------
class FakeOrderRepository : IOrderRepository
{
    public List<OrderModel> Items { get; } = new();
    public Task<OrderModel> AddAsync(OrderModel order) { order.Id = Items.Count + 1; Items.Add(order); return Task.FromResult(order); }
    public Task UpdateAsync(OrderModel order) => Task.CompletedTask;   // same object in memory
    public Task<OrderModel?> GetAsync(int id) => Task.FromResult(Items.FirstOrDefault(o => o.Id == id));
    public Task<List<OrderModel>> GetAllAsync() => Task.FromResult(Items.ToList());
}

class FakeCatalog : ICatalogClient
{
    public ProductDto? Product { get; set; }
    public bool Down { get; set; }
    public Task<ProductDto?> GetProductAsync(int productId, CancellationToken ct = default) =>
        Down ? throw new DependencyUnavailableException("Catalog", "down") : Task.FromResult(Product);
}

class FakePayments : IPaymentClient
{
    public string Status { get; set; } = "Paid";
    public bool Down { get; set; }
    public int Calls { get; private set; }
    public Task<PaymentDto> ChargeAsync(int orderId, decimal amount, string currency, CancellationToken ct = default)
    {
        Calls++;
        if (Down) throw new DependencyUnavailableException("Payment", "down");
        return Task.FromResult(new PaymentDto(7, Status, Status == "Pending" ? "https://pay.example/x" : null, null));
    }
}

class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public HttpRequestMessage? LastRequest { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        LastRequest = request;
        return Task.FromResult(respond(request));
    }
}

class ThrowingHandler(Exception ex) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw ex;
}

// ---------- OrderService ----------
public class OrderServiceTests
{
    private readonly FakeOrderRepository _repo = new();
    private readonly FakeCatalog _catalog = new() { Product = new ProductDto(1, "Keyboard", 450m) };
    private readonly FakePayments _payments = new();

    private OrderService Make() =>
        new(_repo, _catalog, _payments, new TrackIdAccessor { TrackId = "t1" }, NullLogger<OrderService>.Instance);

    [Fact]
    public async Task Happy_path_saves_a_snapshot_and_marks_the_order_paid()
    {
        var result = await Make().CreateAsync(new CreateOrderRequest(1, 3));

        Assert.Equal(CreateOrderOutcome.Created, result.Outcome);
        var order = result.Order!;
        Assert.Equal("Keyboard", order.ProductName);
        Assert.Equal(450m, order.UnitPrice);
        Assert.Equal(1350m, order.Total);
        Assert.Equal(OrderStatus.Paid, order.Status);
        Assert.Equal(7, order.PaymentId);
        Assert.Equal("t1", order.TrackId);
    }

    [Fact]
    public async Task Snapshot_keeps_the_old_price_even_if_catalog_changes_later()
    {
        var svc = Make();
        await svc.CreateAsync(new CreateOrderRequest(1, 1));

        _catalog.Product = new ProductDto(1, "Keyboard", 999m);   // price changed in Catalog

        Assert.Equal(450m, (await svc.GetAsync(1))!.UnitPrice);   // old order unchanged
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-1, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    public async Task Invalid_input_is_rejected_before_calling_anyone(int productId, int quantity)
    {
        var result = await Make().CreateAsync(new CreateOrderRequest(productId, quantity));

        Assert.Equal(CreateOrderOutcome.InvalidRequest, result.Outcome);
        Assert.Empty(_repo.Items);
        Assert.Equal(0, _payments.Calls);
    }

    [Fact]
    public async Task Unknown_product_gives_ProductNotFound_and_saves_nothing()
    {
        _catalog.Product = null;

        var result = await Make().CreateAsync(new CreateOrderRequest(42, 1));

        Assert.Equal(CreateOrderOutcome.ProductNotFound, result.Outcome);
        Assert.Empty(_repo.Items);
        Assert.Equal(0, _payments.Calls);
    }

    [Fact]
    public async Task Declined_card_is_a_normal_result_not_an_exception()
    {
        _payments.Status = "Declined";

        var result = await Make().CreateAsync(new CreateOrderRequest(1, 1));

        Assert.Equal(CreateOrderOutcome.Created, result.Outcome);
        Assert.Equal(OrderStatus.PaymentFailed, result.Order!.Status);
    }

    [Fact]
    public async Task Pending_payment_means_awaiting_payment_and_keeps_the_checkout_url()
    {
        _payments.Status = "Pending";

        var result = await Make().CreateAsync(new CreateOrderRequest(1, 1));

        Assert.Equal(OrderStatus.AwaitingPayment, result.Order!.Status);
        Assert.Equal("https://pay.example/x", result.Order.CheckoutUrl);
    }

    [Fact]
    public async Task Catalog_down_throws_DependencyUnavailable()
    {
        _catalog.Down = true;

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(
            () => Make().CreateAsync(new CreateOrderRequest(1, 1)));

        Assert.Equal("Catalog", ex.Dependency);
        Assert.Empty(_repo.Items);   // nothing saved
    }

    [Fact]
    public async Task Payment_down_throws_and_the_order_stays_Pending()
    {
        _payments.Down = true;

        await Assert.ThrowsAsync<DependencyUnavailableException>(
            () => Make().CreateAsync(new CreateOrderRequest(1, 1)));

        Assert.Equal(OrderStatus.Pending, Assert.Single(_repo.Items).Status);
    }
}

// ---------- CatalogClient (typed HttpClient) with a fake HttpMessageHandler ----------
public class CatalogClientTests
{
    private static CatalogClient Make(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://catalog.test/") }, NullLogger<CatalogClient>.Instance);

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Returns_the_product_on_200_and_calls_the_right_url()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"id":1,"name":"Mouse","price":250}"""));

        var product = await Make(handler).GetProductAsync(1);

        Assert.Equal("Mouse", product!.Name);
        Assert.Equal(250m, product.Price);
        Assert.Equal("http://catalog.test/products/1", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task Returns_null_on_404()
    {
        var client = Make(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));

        Assert.Null(await client.GetProductAsync(5));
    }

    [Fact]
    public async Task Server_error_becomes_DependencyUnavailable()
    {
        var client = Make(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));

        await Assert.ThrowsAsync<DependencyUnavailableException>(() => client.GetProductAsync(1));
    }

    [Fact]
    public async Task Network_failure_becomes_DependencyUnavailable()
    {
        var client = Make(new ThrowingHandler(new HttpRequestException("connection refused")));

        await Assert.ThrowsAsync<DependencyUnavailableException>(() => client.GetProductAsync(1));
    }

    [Fact]
    public async Task Timeout_becomes_DependencyUnavailable()
    {
        var client = Make(new ThrowingHandler(new TaskCanceledException("timeout")));

        await Assert.ThrowsAsync<DependencyUnavailableException>(() => client.GetProductAsync(1));
    }
}

// ---------- TrackIdHandler ----------
public class TrackIdHandlerTests
{
    [Fact]
    public async Task Copies_the_current_TrackId_into_the_outgoing_request()
    {
        var stub = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var handler = new TrackIdHandler(new TrackIdAccessor { TrackId = "trk-9" }) { InnerHandler = stub };

        await new HttpClient(handler).GetAsync("http://x.test/");

        Assert.Equal("trk-9", stub.LastRequest!.Headers.GetValues("X-Track-Id").Single());
    }
}

// ---------- Global exception handler ----------
public class GlobalExceptionHandlerTests
{
    private static async Task<(int status, string body)> Run(Exception ex)
    {
        var handler = new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance, new TrackIdAccessor { TrackId = "trk-1" });
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        await handler.TryHandleAsync(context, ex, default);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync());
    }

    [Fact]
    public async Task Service_down_becomes_503()
    {
        var (status, body) = await Run(new DependencyUnavailableException("Catalog", "boom"));

        Assert.Equal(503, status);
        Assert.Contains("Catalog", body);
        Assert.Contains("trk-1", body);
    }

    [Fact]
    public async Task Any_other_exception_becomes_500_without_details()
    {
        var (status, body) = await Run(new InvalidOperationException("internal secret"));

        Assert.Equal(500, status);
        Assert.DoesNotContain("internal secret", body);
    }
}
