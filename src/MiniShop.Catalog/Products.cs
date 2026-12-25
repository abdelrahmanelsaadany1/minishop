using Microsoft.EntityFrameworkCore;

namespace MiniShop.Catalog;

// ---- Model (Catalog's OWN model; no other service shares it) ----
public class Product
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public decimal Price { get; set; }
}

public record CreateProductRequest(string? Name, decimal Price);
public record CreateProductResult(Product? Product, string? Error);

// ---- Repository (talks to the database; easy to fake in tests) ----
public interface IProductRepository
{
    Task<List<Product>> GetAllAsync();
    Task<Product?> GetAsync(int id);
    Task<Product> AddAsync(Product product);
}

public class CatalogDb(DbContextOptions<CatalogDb> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();
}

public class EfProductRepository(CatalogDb db) : IProductRepository
{
    public Task<List<Product>> GetAllAsync() => db.Products.AsNoTracking().OrderBy(p => p.Id).ToListAsync();

    public Task<Product?> GetAsync(int id) => db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);

    public async Task<Product> AddAsync(Product product)
    {
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }
}

// ---- Service (the business rules; no HTTP, no database here) ----
public class ProductService(IProductRepository repo, ILogger<ProductService> log)
{
    public async Task<List<Product>> GetAllAsync()
    {
        var all = await repo.GetAllAsync();
        log.LogInformation("Listed {Count} products", all.Count);
        return all;
    }

    public async Task<Product?> GetAsync(int id)
    {
        var product = await repo.GetAsync(id);
        if (product is null) log.LogInformation("Product {ProductId} not found", id);
        return product;
    }

    public async Task<CreateProductResult> CreateAsync(CreateProductRequest request)
    {
        // Expected problems are handled with plain `if`, not exceptions.
        if (string.IsNullOrWhiteSpace(request.Name))
            return new CreateProductResult(null, "Name is required.");
        if (request.Price <= 0)
            return new CreateProductResult(null, "Price must be greater than zero.");

        var saved = await repo.AddAsync(new Product { Name = request.Name.Trim(), Price = request.Price });
        log.LogInformation("Created product {ProductId} {Name}", saved.Id, saved.Name);
        return new CreateProductResult(saved, null);
    }
}
