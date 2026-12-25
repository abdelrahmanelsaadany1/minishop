using Microsoft.EntityFrameworkCore;

namespace MiniShop.Payment;

// ---- Payment's OWN models. It knows an orderId (just a number), an amount and a currency. Nothing more. ----
public enum PaymentStatus { Pending, Paid, Declined }

public class Payment
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "EGP";
    public PaymentStatus Status { get; set; }
    public string Provider { get; set; } = "";
    public string? ProviderRef { get; set; }
    public string? CheckoutUrl { get; set; }
    public string? FailureReason { get; set; }
    public string? TrackId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public record CreatePaymentRequest(int OrderId, decimal Amount, string? Currency);
public enum CreatePaymentOutcome { Created, InvalidRequest }
public record CreatePaymentResult(CreatePaymentOutcome Outcome, Payment? Payment, string? Error);

// What we send to / get from a payment provider (Fake or Paymob).
public record GatewayRequest(int OrderId, decimal Amount, string Currency, string Reference);
public record GatewayResult(PaymentStatus Status, string? ProviderRef, string? CheckoutUrl, string? Reason);

public interface IPaymentGateway
{
    string Name { get; }
    Task<GatewayResult> CreateAsync(GatewayRequest request, CancellationToken ct = default);
    Task<GatewayResult> GetStatusAsync(string providerRef, CancellationToken ct = default);
}

/// <summary>The provider is down, busy, or answered with an error. The global handler turns this into HTTP 503.</summary>
public class DependencyUnavailableException(string dependency, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public string Dependency { get; } = dependency;
}

// ---- Repository ----
public interface IPaymentRepository
{
    Task<Payment> AddAsync(Payment payment);
    Task UpdateAsync(Payment payment);
    Task<Payment?> GetAsync(int id);
}

public class PaymentDb(DbContextOptions<PaymentDb> options) : DbContext(options)
{
    public DbSet<Payment> Payments => Set<Payment>();

    protected override void OnModelCreating(ModelBuilder b) =>
        b.Entity<Payment>().Property(p => p.Status).HasConversion<string>();
}

public class EfPaymentRepository(PaymentDb db) : IPaymentRepository
{
    public async Task<Payment> AddAsync(Payment payment)
    {
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        return payment;
    }

    public async Task UpdateAsync(Payment payment)
    {
        db.Payments.Update(payment);
        await db.SaveChangesAsync();
    }

    public Task<Payment?> GetAsync(int id) => db.Payments.FirstOrDefaultAsync(p => p.Id == id);
}

// ---- Service ----
public class PaymentService(
    IPaymentRepository repo,
    IPaymentGateway gateway,
    ITrackIdAccessor track,
    ILogger<PaymentService> log)
{
    public async Task<CreatePaymentResult> CreateAsync(CreatePaymentRequest request, CancellationToken ct = default)
    {
        if (request.OrderId <= 0)
            return new(CreatePaymentOutcome.InvalidRequest, null, "OrderId must be greater than zero.");
        if (request.Amount <= 0)
            return new(CreatePaymentOutcome.InvalidRequest, null, "Amount must be greater than zero.");

        var currency = string.IsNullOrWhiteSpace(request.Currency) ? "EGP" : request.Currency.Trim().ToUpperInvariant();

        // Save first (status Pending), so even a crash leaves a trace.
        var payment = await repo.AddAsync(new Payment
        {
            OrderId = request.OrderId,
            Amount = request.Amount,
            Currency = currency,
            Status = PaymentStatus.Pending,
            Provider = gateway.Name,
            TrackId = track.TrackId
        });
        log.LogInformation("Payment {PaymentId} created for order {OrderId}: {Amount} {Currency} via {Provider}",
            payment.Id, payment.OrderId, payment.Amount, payment.Currency, payment.Provider);

        var result = await gateway.CreateAsync(
            new GatewayRequest(payment.OrderId, payment.Amount, currency, $"ORDER-{payment.OrderId}"), ct);

        Apply(payment, result);
        await repo.UpdateAsync(payment);

        // A declined card is a normal result, not an error.
        log.LogInformation("Payment {PaymentId} is now {Status} {Reason}", payment.Id, payment.Status, payment.FailureReason);
        return new(CreatePaymentOutcome.Created, payment, null);
    }

    public Task<Payment?> GetAsync(int id) => repo.GetAsync(id);

    /// <summary>Ask the provider for the latest status of a Pending payment.</summary>
    public async Task<Payment?> RefreshAsync(int id, CancellationToken ct = default)
    {
        var payment = await repo.GetAsync(id);
        if (payment is null) return null;

        if (payment.Status == PaymentStatus.Pending && payment.ProviderRef is not null)
        {
            var result = await gateway.GetStatusAsync(payment.ProviderRef, ct);
            Apply(payment, result);
            await repo.UpdateAsync(payment);
            log.LogInformation("Payment {PaymentId} refreshed: {Status}", payment.Id, payment.Status);
        }
        return payment;
    }

    private static void Apply(Payment payment, GatewayResult result)
    {
        payment.Status = result.Status;
        payment.ProviderRef = result.ProviderRef ?? payment.ProviderRef;
        payment.CheckoutUrl = result.CheckoutUrl ?? payment.CheckoutUrl;
        payment.FailureReason = result.Status == PaymentStatus.Declined ? result.Reason : null;
    }
}
