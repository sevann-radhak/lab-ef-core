using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace LabEfCore.Api.Data;

public sealed class Customer
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public List<Order> Orders { get; set; } = [];
}

public sealed class Order
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public Customer Customer { get; set; } = null!;
    public string Number { get; set; } = "";
    public string? Note { get; set; }

    // SQLite has no rowversion. This int is the optimistic concurrency token:
    // every UPDATE carries "WHERE Version = @original" and SalesDbContext bumps it on save.
    public int Version { get; set; }

    public List<OrderLine> Lines { get; set; } = [];
}

public sealed class OrderLine
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public Order Order { get; set; } = null!;
    public string Sku { get; set; } = "";
    public int Quantity { get; set; }
}

public sealed class SalesDbContext(DbContextOptions<SalesDbContext> options) : DbContext(options)
{
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderLine> OrderLines => Set<OrderLine>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        BumpOrderVersions();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        BumpOrderVersions();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    // One place for the rule, so no handler can forget it. The new value is computed from the
    // ORIGINAL value, which is also what goes into the WHERE clause. A handler that sets the
    // original value to the version the client sent gets a conflict when that version is stale.
    // ExecuteUpdate does not pass through here: it must set Version itself.
    private void BumpOrderVersions()
    {
        foreach (EntityEntry<Order> entry in ChangeTracker.Entries<Order>().Where(item => item.State == EntityState.Modified))
        {
            PropertyEntry<Order, int> version = entry.Property(item => item.Version);
            version.CurrentValue = version.OriginalValue + 1;
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        _ = modelBuilder.Entity<Customer>(customer =>
        {
            _ = customer.Property(item => item.Name).HasMaxLength(120).IsRequired();
        });

        _ = modelBuilder.Entity<Order>(order =>
        {
            _ = order.Property(item => item.Number).HasMaxLength(32).IsRequired();
            _ = order.HasIndex(item => item.Number).IsUnique();
            _ = order.Property(item => item.Version).IsConcurrencyToken();
            _ = order.HasOne(item => item.Customer)
                .WithMany(customer => customer.Orders)
                .HasForeignKey(item => item.CustomerId);
            _ = order.HasMany(item => item.Lines)
                .WithOne(line => line.Order)
                .HasForeignKey(line => line.OrderId);
        });

        _ = modelBuilder.Entity<OrderLine>(line =>
        {
            _ = line.Property(item => item.Sku).HasMaxLength(40).IsRequired();
        });
    }
}
