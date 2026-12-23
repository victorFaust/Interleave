using GiftCardShop;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<ShopDb>((services, options) => options
    .UseNpgsql(services.GetRequiredService<IConfiguration>().GetConnectionString("Shop"))
    .AddInterceptors(services.GetServices<IInterceptor>()));

// "Naive" contains the double-spend bug on purpose. "Safe" is the fixed version.
builder.Services.AddScoped<ICheckout>(services =>
{
    var db = services.GetRequiredService<ShopDb>();
    var mode = services.GetRequiredService<IConfiguration>()["Shop:Checkout"];
    return mode switch
    {
        "Naive" => new NaiveCheckout(db),
        "Safe" => new SafeCheckout(db),
        _ => throw new InvalidOperationException($"Unknown Shop:Checkout value '{mode}'.")
    };
});

var app = builder.Build();

using (var scope = app.Services.CreateScope())
    await scope.ServiceProvider.GetRequiredService<ShopDb>().Database.EnsureCreatedAsync();

app.MapPost("/gift-cards", async (CreateGiftCard request, ShopDb db) =>
{
    if (request.Amount <= 0) return Results.BadRequest("Amount must be positive.");

    var card = new GiftCard { Id = Guid.NewGuid(), Balance = request.Amount };
    db.GiftCards.Add(card);
    await db.SaveChangesAsync();
    return Results.Created($"/gift-cards/{card.Id}", new GiftCardView(card.Id, card.Balance, 0));
});

app.MapGet("/gift-cards/{id:guid}", async (Guid id, ShopDb db) =>
{
    var card = await db.GiftCards.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id);
    if (card is null) return Results.NotFound();

    var spent = await db.Orders.Where(o => o.GiftCardId == id).SumAsync(o => o.Total);
    return Results.Ok(new GiftCardView(card.Id, card.Balance, spent));
});

app.MapPost("/checkout", async (CheckoutRequest request, ICheckout checkout, CancellationToken ct) =>
{
    if (request.Total <= 0) return Results.BadRequest("Total must be positive.");

    return await checkout.PayAsync(request.GiftCardId, request.Total, ct) switch
    {
        CheckoutResult.Paid => Results.Ok(),
        CheckoutResult.CardNotFound => Results.NotFound(),
        _ => Results.Conflict("Insufficient balance.")
    };
});

app.Run();

public record CreateGiftCard(decimal Amount);
public record CheckoutRequest(Guid GiftCardId, decimal Total);
public record GiftCardView(Guid Id, decimal Balance, decimal Spent);

// Lets WebApplicationFactory find the app from the test project.
public partial class Program;
