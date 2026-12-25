using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Serilog;
using Serilog.Context;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSerilog(c => c.ReadFrom.Configuration(builder.Configuration));

// Rate limiting: each client IP gets N requests per window. Over it = HTTP 429.
// Settings are read lazily (when the options are built) so tests can change them.
builder.Services.AddRateLimiter(_ => { });
builder.Services.AddOptions<RateLimiterOptions>().Configure<IConfiguration>((options, config) =>
{
    var permits = config.GetValue("RateLimit:PermitLimit", 20);
    var window = TimeSpan.FromSeconds(config.GetValue("RateLimit:WindowSeconds", 10));

    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("perIp", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits,
                Window = window,
                QueueLimit = 0
            }));

    options.OnRejected = async (context, ct) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry))
            context.HttpContext.Response.Headers.RetryAfter = ((int)retry.TotalSeconds).ToString();

        context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>()
            .LogWarning("Rate limit hit by {Ip} on {Path}",
                context.HttpContext.Connection.RemoteIpAddress, context.HttpContext.Request.Path);

        await context.HttpContext.Response.WriteAsJsonAsync(new
        {
            status = 429,
            title = "Too many requests",
            detail = "Slow down and try again after a few seconds."
        }, options: null, contentType: "application/problem+json", ct);
    };
});

// CORS: lets the Angular app (another port) call the gateway from the browser.
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins(builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? new[] { "http://localhost:4200" })
    .AllowAnyHeader()
    .AllowAnyMethod()
    .WithExposedHeaders("X-Track-Id", "X-Instance", "Retry-After")));

// Reverse proxy + load balancing + health checks: everything is in appsettings.json ("ReverseProxy").
builder.Services.AddReverseProxy().LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

var app = builder.Build();

// TrackId: create it at the front door, send it to every service.
app.Use(async (context, next) =>
{
    const string header = "X-Track-Id";
    var id = context.Request.Headers[header].FirstOrDefault();
    if (string.IsNullOrWhiteSpace(id)) id = Guid.NewGuid().ToString("N")[..12];

    context.Request.Headers[header] = id;     // YARP forwards request headers to the service
    // OnStarting runs when the answer starts: it replaces the copy that the service already added
    // (without this, the header would appear twice).
    context.Response.OnStarting(() =>
    {
        context.Response.Headers[header] = id;
        return Task.CompletedTask;
    });

    using (LogContext.PushProperty("TrackId", id))
    {
        await next();
    }
});

app.UseSerilogRequestLogging();
app.UseCors();            // before the rate limiter, so even a 429 carries CORS headers
app.UseRateLimiter();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));                       // not limited
app.MapGet("/ping", () => Results.Ok(new { pong = true })).RequireRateLimiting("perIp"); // limited: easy to test
app.MapReverseProxy();

app.Run();

public partial class Program { }
