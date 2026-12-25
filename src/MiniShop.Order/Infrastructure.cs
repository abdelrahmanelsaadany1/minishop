using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Serilog.Context;

namespace MiniShop.Order;

public interface ITrackIdAccessor { string? TrackId { get; set; } }

public class TrackIdAccessor : ITrackIdAccessor
{
    private static readonly AsyncLocal<string?> Current = new();
    public string? TrackId { get => Current.Value; set => Current.Value = value; }
}

public class TrackIdMiddleware(RequestDelegate next, ITrackIdAccessor accessor)
{
    public const string HeaderName = "X-Track-Id";

    public async Task InvokeAsync(HttpContext context)
    {
        var id = context.Request.Headers[HeaderName].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(id)) id = Guid.NewGuid().ToString("N")[..12];

        accessor.TrackId = id;
        context.Response.Headers[HeaderName] = id;

        using (LogContext.PushProperty("TrackId", id))
        {
            await next(context);
        }
    }
}

/// <summary>One handler for everything unexpected. Another service down = 503, anything else = 500.</summary>
public class GlobalExceptionHandler(ILogger<GlobalExceptionHandler> log, ITrackIdAccessor track) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        ProblemDetails problem;

        if (exception is DependencyUnavailableException down)
        {
            log.LogWarning("{Dependency} is unavailable: {Message}", down.Dependency, down.Message);
            problem = new ProblemDetails
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = $"{down.Dependency} is not available right now",
                Detail = "Please try again in a moment."
            };
        }
        else
        {
            log.LogError(exception, "Unhandled exception");
            problem = new ProblemDetails
            {
                Status = StatusCodes.Status500InternalServerError,
                Title = "Something went wrong",
                Detail = "An unexpected error happened. Send us the trackId so we can find it in the logs."
            };
        }

        problem.Extensions["trackId"] = track.TrackId;
        context.Response.StatusCode = problem.Status!.Value;
        await context.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json", ct);
        return true;
    }
}
