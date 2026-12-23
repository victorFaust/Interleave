using Microsoft.EntityFrameworkCore;

namespace GiftCardShop;

public enum CheckoutResult { Paid, InsufficientBalance, CardNotFound }

public interface ICheckout
{
    Task<CheckoutResult> PayAsync(Guid giftCardId, decimal total, CancellationToken ct);
}

/// <summary>
/// Deliberately broken. Two requests can both read the old balance before either
/// one writes, so both pass the check and the same money is spent twice.
/// </summary>
public class NaiveCheckout(ShopDb db) : ICheckout
{
    public async Task<CheckoutResult> PayAsync(Guid giftCardId, decimal total, CancellationToken ct)
    {
        var card = await db.GiftCards.SingleOrDefaultAsync(c => c.Id == giftCardId, ct);
        if (card is null) return CheckoutResult.CardNotFound;
        if (card.Balance < total) return CheckoutResult.InsufficientBalance;

        card.Balance -= total;
        db.Orders.Add(new Order { Id = Guid.NewGuid(), GiftCardId = giftCardId, Total = total });
        await db.SaveChangesAsync(ct);
        return CheckoutResult.Paid;
    }
}

/// <summary>
/// The early read only gives a fast answer. The UPDATE re-checks the balance
/// atomically, so a stale read can no longer cause a double spend.
/// </summary>
public class SafeCheckout(ShopDb db) : ICheckout
{
    public async Task<CheckoutResult> PayAsync(Guid giftCardId, decimal total, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var card = await db.GiftCards.AsNoTracking().SingleOrDefaultAsync(c => c.Id == giftCardId, ct);
        if (card is null) return CheckoutResult.CardNotFound;
        if (card.Balance < total) return CheckoutResult.InsufficientBalance;

        var updated = await db.GiftCards
            .Where(c => c.Id == giftCardId && c.Balance >= total)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Balance, c => c.Balance - total), ct);
        if (updated == 0) return CheckoutResult.InsufficientBalance;

        db.Orders.Add(new Order { Id = Guid.NewGuid(), GiftCardId = giftCardId, Total = total });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return CheckoutResult.Paid;
    }
}
