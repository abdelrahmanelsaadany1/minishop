using Microsoft.EntityFrameworkCore;
using MiniShop.Catalog;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

// Logging: all settings come from appsettings.json ("Serilog" section).
builder.Services.AddSerilog(c => c.ReadFrom.Configuration(builder.Configuration));

builder.Services.AddDbContext<CatalogDb>(o =>
    o.UseSqlite(builder.Configuration.GetConnectionString("Catalog")));
builder.Services.AddScoped<IProductRepository, EfProductRepository>();
builder.Services.AddScoped<ProductService>();

builder.Services.AddSingleton<ITrackIdAccessor, TrackIdAccessor>();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

var app = builder.Build();

// Create the database file and add sample products (only if empty).
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<CatalogDb>();
    db.Database.EnsureCreated();
    if (!db.Products.Any())
    {
        db.Products.AddRange(
            new Product { Name = "Laptop", Price = 15000m },
            new Product { Name = "Phone", Price = 8000m },
            new Product { Name = "Headphones", Price = 1200m },
            new Product { Name = "Keyboard", Price = 450m },
            new Product { Name = "Mouse", Price = 250m });
        db.SaveChanges();
    }
}

var instance = app.Configuration["Instance:Name"] ?? "catalog";

app.UseMiddleware<TrackIdMiddleware>();
app.UseSerilogRequestLogging();
app.UseExceptionHandler();

// Tell the caller which copy answered (to SEE load balancing working).
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Instance"] = instance;
    await next();
});

app.MapGet("/health", () => Results.Ok(new { status = "ok", instance }));

app.MapGet("/products", async (ProductService svc) => Results.Ok(await svc.GetAllAsync()));

app.MapGet("/products/{id:int}", async (int id, ProductService svc) =>
{
    var product = await svc.GetAsync(id);
    return product is null
        ? Results.Problem(statusCode: 404, title: "Product not found", detail: $"No product with id {id}.")
        : Results.Ok(product);
});

app.MapPost("/products", async (CreateProductRequest request, ProductService svc) =>
{
    var result = await svc.CreateAsync(request);
    return result.Error is not null
        ? Results.Problem(statusCode: 400, title: "Invalid product", detail: result.Error)
        : Results.Created($"/products/{result.Product!.Id}", result.Product);
});

// Only in Development: a way to SEE the global error handler working.
if (app.Environment.IsDevelopment())
{
    app.MapGet("/boom", IResult () => throw new InvalidOperationException("Test explosion from /boom"));
}

app.Run();

public partial class Program { }
