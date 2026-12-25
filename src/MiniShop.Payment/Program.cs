using System.Threading.RateLimiting;
using Microsoft.EntityFrameworkCore;
using MiniShop.Payment;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSerilog(c => c.ReadFrom.Configuration(builder.Configuration));

builder.Services.AddDbContext<PaymentDb>(o =>
    o.UseSqlite(builder.Configuration.GetConnectionString("Payments")));
builder.Services.AddScoped<IPaymentRepository, EfPaymentRepository>();
builder.Services.AddScoped<PaymentService>();
builder.Services.AddSingleton<ITrackIdAccessor, TrackIdAccessor>();

// Which provider? "Fake" (default, no account needed) or "Paymob" (needs keys in user-secrets).
var provider = builder.Configuration["Payment:Provider"] ?? "Fake";

if (provider.Equals("Paymob", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.Configure<PaymobOptions>(builder.Configuration.GetSection("Paymob"));
    var paymob = builder.Configuration.GetSection("Paymob").Get<PaymobOptions>() ?? new PaymobOptions();

    if (string.IsNullOrWhiteSpace(paymob.SecretKey) || paymob.IntegrationId == 0)
        throw new InvalidOperationException(
            "Provider is Paymob but Paymob:SecretKey / Paymob:IntegrationId are not set. Use `dotnet user-secrets` (see README).");

    // One shared limiter for all calls to Paymob (client-side rate limit).
    builder.Services.AddSingleton<RateLimiter>(_ => new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
    {
        PermitLimit = paymob.RateLimitPermits,
        Window = TimeSpan.FromSeconds(paymob.RateLimitWindowSeconds),
        QueueLimit = 0
    }));
    builder.Services.AddTransient<RateLimitingHandler>();

    builder.Services.AddHttpClient<IPaymentGateway, PaymobGateway>(c =>
        {
            c.BaseAddress = new Uri(paymob.BaseUrl);
            c.Timeout = TimeSpan.FromSeconds(15);
        })
        .AddHttpMessageHandler<RateLimitingHandler>();
}
else if (provider.Equals("Stripe", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.Configure<StripeOptions>(builder.Configuration.GetSection("Stripe"));
    var stripe = builder.Configuration.GetSection("Stripe").Get<StripeOptions>() ?? new StripeOptions();

    if (string.IsNullOrWhiteSpace(stripe.SecretKey))
        throw new InvalidOperationException("Provider is Stripe but Stripe:SecretKey is not set. Use `dotnet user-secrets`.");

    builder.Services.AddSingleton<RateLimiter>(_ => new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
    {
        PermitLimit = stripe.RateLimitPermits,
        Window = TimeSpan.FromSeconds(stripe.RateLimitWindowSeconds),
        QueueLimit = 0
    }));
    builder.Services.AddTransient<RateLimitingHandler>();

    builder.Services.AddHttpClient<IPaymentGateway, StripeGateway>(c =>
        {
            c.BaseAddress = new Uri(stripe.BaseUrl);
            c.Timeout = TimeSpan.FromSeconds(20);
        })
        .AddHttpMessageHandler<RateLimitingHandler>();
}
else
{
    builder.Services.AddSingleton<IPaymentGateway, FakeGateway>();
}

builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<PaymentDb>().Database.EnsureCreated();

app.Logger.LogInformation("Payment provider: {Provider}", provider);

app.UseMiddleware<TrackIdMiddleware>();
app.UseSerilogRequestLogging();
app.UseExceptionHandler();

app.MapGet("/health", () => Results.Ok(new { status = "ok", provider }));

app.MapPost("/payments", async (CreatePaymentRequest request, PaymentService svc, CancellationToken ct) =>
{
    var result = await svc.CreateAsync(request, ct);
    return result.Outcome == CreatePaymentOutcome.InvalidRequest
        ? Results.Problem(statusCode: 400, title: "Invalid payment", detail: result.Error)
        : Results.Created($"/payments/{result.Payment!.Id}", ToDto(result.Payment));
});

app.MapGet("/payments/{id:int}", async (int id, PaymentService svc) =>
{
    var payment = await svc.GetAsync(id);
    return payment is null
        ? Results.Problem(statusCode: 404, title: "Payment not found", detail: $"No payment with id {id}.")
        : Results.Ok(ToDto(payment));
});

app.MapPost("/payments/{id:int}/refresh", async (int id, PaymentService svc, CancellationToken ct) =>
{
    var payment = await svc.RefreshAsync(id, ct);
    return payment is null
        ? Results.Problem(statusCode: 404, title: "Payment not found", detail: $"No payment with id {id}.")
        : Results.Ok(ToDto(payment));
});

app.Run();

// The answer Order sees: "Status" is a plain word (Paid / Declined / Pending).
static object ToDto(Payment p) => new
{
    p.Id,
    p.OrderId,
    p.Amount,
    p.Currency,
    Status = p.Status.ToString(),
    p.CheckoutUrl,
    Reason = p.FailureReason
};

public partial class Program { }
