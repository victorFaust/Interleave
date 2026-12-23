using Microsoft.EntityFrameworkCore;

namespace GiftCardShop;

public class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
{
    public DbSet<GiftCard> GiftCards => Set<GiftCard>();
    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<GiftCard>().Property(c => c.Balance).HasPrecision(12, 2);
        model.Entity<Order>().Property(o => o.Total).HasPrecision(12, 2);
        model.Entity<Order>().HasOne<GiftCard>().WithMany().HasForeignKey(o => o.GiftCardId);
    }
}

public class GiftCard
{
    public Guid Id { get; set; }
    public decimal Balance { get; set; }
}

public class Order
{
    public Guid Id { get; set; }
    public Guid GiftCardId { get; set; }
    public decimal Total { get; set; }
}
