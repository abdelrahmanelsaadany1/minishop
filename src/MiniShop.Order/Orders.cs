using Microsoft.EntityFrameworkCore;

namespace MiniShop.Order;

// ---- Order's OWN models. Note: no reference to Catalog or Payment classes. ----
public enum OrderStatus { Pending, AwaitingPayment, Paid, PaymentFailed }

public class Order
{
    public int Id { get; set; }
    public int ProductId { get; set; }

    // SNAPSHOT: copied from Catalog at order time. Later price changes do not touch old orders.
    public string ProductName { get; set; } = "";
    public decimal UnitPrice { get; set; }

    public int Quantity { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = "EGP";
    public OrderStatus Status { get; set; }
    public int? PaymentId { get; set; }
    public string? CheckoutUrl { get; set; }
    public string? TrackId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public record CreateOrderRequest(int ProductId, int Quantity);

public enum CreateOrderOutcome { Created, InvalidRequest, ProductNotFound }
public record CreateOrderResult(CreateOrderOutcome Outcome, Order? Order, string? Error);

// ---- What Order needs from other services (small interfaces = easy to fake in tests) ----
public record ProductDto(int Id, string Name, decimal Price);
public record PaymentDto(int Id, string Status, string? CheckoutUrl, string? Reason);

public interface ICatalogClient
{
    /// <summary>Returns null when Catalog says 404. Throws DependencyUnavailableException when Catalog is down.</summary>
    Task<ProductDto?> GetProductAsync(int productId, CancellationToken ct = default);
}

public interface IPaymentClient
{
    Task<PaymentDto> ChargeAsync(int orderId, decimal amount, string currency, CancellationToken ct = default);
}

/// <summary>Another service is down or answered with a server error. The global handler turns this into HTTP 503.</summary>
public class DependencyUnavailableException(string dependency, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public string Dependency { get; } = dependency;
}

// ---- Repository ----
public interface IOrderRepository
{
    Task<Order> AddAsync(Order order);
    Task UpdateAsync(Order order);
    Task<Order?> GetAsync(int id);
    Task<List<Order>> GetAllAsync();
}

public class OrderDb(DbContextOptions<OrderDb> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder b) =>
        b.Entity<Order>().Property(o => o.Status).HasConversion<string>();
}

public class EfOrderRepository(OrderDb db) : IOrderRepository
{
    public async Task<Order> AddAsync(Order order)
    {
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return order;
    }

    public async Task UpdateAsync(Order order)
    {
        db.Orders.Update(order);
        await db.SaveChangesAsync();
    }

    public Task<Order?> GetAsync(int id) => db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id);

    public Task<List<Order>> GetAllAsync() => db.Orders.AsNoTracking().OrderByDescending(o => o.Id).ToListAsync();
}

// ---- Service: the order flow ----
public class OrderService(
    IOrderRepository repo,
    ICatalogClient catalog,
    IPaymentClient payments,
    ITrackIdAccessor track,
    ILogger<OrderService> log)
{
    public async Task<CreateOrderResult> CreateAsync(CreateOrderRequest request, CancellationToken ct = default)
    {
        // 1. Expected problem: bad input -> plain `if`.
        if (request.ProductId <= 0)
            return new(CreateOrderOutcome.InvalidRequest, null, "ProductId must be greater than zero.");
        if (request.Quantity < 1 || request.Quantity > 100)
            return new(CreateOrderOutcome.InvalidRequest, null, "Quantity must be between 1 and 100.");

        // 2. Ask Catalog for the product. 404 -> null. Catalog down -> exception -> 503.
        var product = await catalog.GetProductAsync(request.ProductId, ct);
        if (product is null)
        {
            log.LogInformation("Order rejected: product {ProductId} not found", request.ProductId);
            return new(CreateOrderOutcome.ProductNotFound, null, $"Product {request.ProductId} does not exist.");
        }

        // 3. Save the order with a SNAPSHOT of name and price.
        var order = await repo.AddAsync(new Order
        {
            ProductId = product.Id,
            ProductName = product.Name,
            UnitPrice = product.Price,
            Quantity = request.Quantity,
            Total = product.Price * request.Quantity,
            Status = OrderStatus.Pending,
            TrackId = track.TrackId
        });
        log.LogInformation("Order {OrderId} saved: {Quantity} x {Product} at {UnitPrice} = {Total}",
            order.Id, order.Quantity, order.ProductName, order.UnitPrice, order.Total);

        // 4. Ask Payment to charge. If Payment is down, the exception goes up -> 503.
        PaymentDto payment;
        try
        {
            payment = await payments.ChargeAsync(order.Id, order.Total, order.Currency, ct);
        }
        catch (DependencyUnavailableException ex)
        {
            log.LogWarning("Order {OrderId} stays Pending: {Reason}", order.Id, ex.Message);
            throw;
        }

        // 5. Declined card is NOT an exception: it is a normal business result.
        order.PaymentId = payment.Id;
        order.CheckoutUrl = payment.CheckoutUrl;
        order.Status = payment.Status switch
        {
            "Paid" => OrderStatus.Paid,
            "Declined" => OrderStatus.PaymentFailed,
            _ => OrderStatus.AwaitingPayment
        };
        await repo.UpdateAsync(order);
        log.LogInformation("Order {OrderId} is now {Status}", order.Id, order.Status);

        return new(CreateOrderOutcome.Created, order, null);
    }

    public Task<Order?> GetAsync(int id) => repo.GetAsync(id);
    public Task<List<Order>> GetAllAsync() => repo.GetAllAsync();
}
