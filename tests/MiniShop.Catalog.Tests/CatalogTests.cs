using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using MiniShop.Catalog;

namespace MiniShop.Catalog.Tests;

// A fake repository: a plain list in memory. No database needed.
class FakeProductRepository : IProductRepository
{
    public List<Product> Items { get; } = new();

    public Task<List<Product>> GetAllAsync() => Task.FromResult(Items.ToList());
    public Task<Product?> GetAsync(int id) => Task.FromResult(Items.FirstOrDefault(p => p.Id == id));
    public Task<Product> AddAsync(Product product)
    {
        product.Id = Items.Count + 1;
        Items.Add(product);
        return Task.FromResult(product);
    }
}

public class ProductServiceTests
{
    private static (ProductService svc, FakeProductRepository repo) Make()
    {
        var repo = new FakeProductRepository();
        return (new ProductService(repo, NullLogger<ProductService>.Instance), repo);
    }

    [Fact]
    public async Task GetAll_returns_all_products()
    {
        var (svc, repo) = Make();
        repo.Items.Add(new Product { Id = 1, Name = "A", Price = 1 });
        repo.Items.Add(new Product { Id = 2, Name = "B", Price = 2 });

        var all = await svc.GetAllAsync();

        Assert.Equal(2, all.Count);
    }

    [Fact]
    public async Task Get_returns_null_when_product_does_not_exist()
    {
        var (svc, _) = Make();

        Assert.Null(await svc.GetAsync(99));
    }

    [Fact]
    public async Task Create_saves_a_valid_product()
    {
        var (svc, repo) = Make();

        var result = await svc.CreateAsync(new CreateProductRequest("  Monitor ", 3000m));

        Assert.Null(result.Error);
        Assert.Equal("Monitor", result.Product!.Name);   // name was trimmed
        Assert.Single(repo.Items);
    }

    [Theory]
    [InlineData(null, 10)]
    [InlineData("", 10)]
    [InlineData("   ", 10)]
    [InlineData("Monitor", 0)]
    [InlineData("Monitor", -5)]
    public async Task Create_rejects_bad_input_without_saving(string? name, decimal price)
    {
        var (svc, repo) = Make();

        var result = await svc.CreateAsync(new CreateProductRequest(name, price));

        Assert.NotNull(result.Error);
        Assert.Null(result.Product);
        Assert.Empty(repo.Items);
    }
}

public class GlobalExceptionHandlerTests
{
    [Fact]
    public async Task Unexpected_exception_becomes_500_with_trackId_and_no_internal_details()
    {
        var track = new TrackIdAccessor { TrackId = "abc123" };
        var handler = new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance, track);
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        var handled = await handler.TryHandleAsync(context, new Exception("secret db password in message"), default);

        Assert.True(handled);
        Assert.Equal(500, context.Response.StatusCode);

        context.Response.Body.Position = 0;
        var json = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Contains("abc123", json);
        Assert.DoesNotContain("secret db password", json);   // never leak ex.Message to the customer
        Assert.Equal("application/problem+json", context.Response.ContentType);
        JsonDocument.Parse(json).Dispose();                   // it is valid JSON
    }
}

public class TrackIdMiddlewareTests
{
    [Fact]
    public async Task Creates_a_TrackId_when_the_caller_sends_none()
    {
        var accessor = new TrackIdAccessor();
        var middleware = new TrackIdMiddleware(_ => Task.CompletedTask, accessor);
        var context = new DefaultHttpContext();

        await middleware.InvokeAsync(context);

        Assert.False(string.IsNullOrWhiteSpace(context.Response.Headers["X-Track-Id"]));
    }

    [Fact]
    public async Task Reuses_the_TrackId_sent_by_the_caller()
    {
        var accessor = new TrackIdAccessor();
        string? seenInside = null;
        var middleware = new TrackIdMiddleware(_ => { seenInside = accessor.TrackId; return Task.CompletedTask; }, accessor);
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Track-Id"] = "from-caller";

        await middleware.InvokeAsync(context);

        Assert.Equal("from-caller", context.Response.Headers["X-Track-Id"].ToString());
        Assert.Equal("from-caller", seenInside);
    }
}
