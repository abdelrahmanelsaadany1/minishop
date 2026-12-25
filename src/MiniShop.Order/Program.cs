using Microsoft.EntityFrameworkCore;
using MiniShop.Order;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSerilog(c => c.ReadFrom.Configuration(builder.Configuration));

builder.Services.AddDbContext<OrderDb>(o =>
    o.UseSqlite(builder.Configuration.GetConnectionString("Orders")));
builder.Services.AddScoped<IOrderRepository, EfOrderRepository>();
builder.Services.AddScoped<OrderService>();

builder.Services.AddSingleton<ITrackIdAccessor, TrackIdAccessor>();
builder.Services.AddTransient<TrackIdHandler>();

// Typed HttpClients: the URL lives in configuration, never in the code.
builder.Services.AddHttpClient<ICatalogClient, CatalogClient>(c =>
    {
        c.BaseAddress = new Uri(builder.Configuration["Services:Catalog"]!);
        c.Timeout = TimeSpan.FromSeconds(5);
    })
    .AddHttpMessageHandler<TrackIdHandler>();

builder.Services.AddHttpClient<IPaymentClient, PaymentClient>(c =>
    {
        c.BaseAddress = new Uri(builder.Configuration["Services:Payment"]!);
        c.Timeout = TimeSpan.FromSeconds(15);
    })
    .AddHttpMessageHandler<TrackIdHandler>();

// Show enums as words ("Paid"), not numbers (2).
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));

builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<OrderDb>().Database.EnsureCreated();

app.UseMiddleware<TrackIdMiddleware>();
app.UseSerilogRequestLogging();
app.UseExceptionHandler();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapPost("/orders", async (CreateOrderRequest request, OrderService svc, CancellationToken ct) =>
{
    var result = await svc.CreateAsync(request, ct);
    return result.Outcome switch
    {
        CreateOrderOutcome.InvalidRequest => Results.Problem(statusCode: 400, title: "Invalid order", detail: result.Error),
        CreateOrderOutcome.ProductNotFound => Results.Problem(statusCode: 404, title: "Product not found", detail: result.Error),
        _ => Results.Created($"/orders/{result.Order!.Id}", result.Order)
    };
});

app.MapGet("/orders/{id:int}", async (int id, OrderService svc) =>
{
    var order = await svc.GetAsync(id);
    return order is null
        ? Results.Problem(statusCode: 404, title: "Order not found", detail: $"No order with id {id}.")
        : Results.Ok(order);
});

app.MapGet("/orders", async (OrderService svc) => Results.Ok(await svc.GetAllAsync()));

app.Run();

public partial class Program { }
