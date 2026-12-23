using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace GiftCardShop.Tests;

public class ShopApp(string connectionString, string checkout) : WebApplicationFactory<Program>
{
    public ReadBarrier Barrier { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Shop", connectionString);
        builder.UseSetting("Shop:Checkout", checkout);
        builder.ConfigureServices(services => services.AddSingleton<IInterceptor>(Barrier));
    }

    public async Task<Guid> CreateCardAsync(decimal amount)
    {
        var response = await CreateClient().PostAsJsonAsync("/gift-cards", new CreateGiftCard(amount));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<GiftCardView>())!.Id;
    }

    public Task<HttpResponseMessage> CheckoutAsync(Guid cardId, decimal total) =>
        CreateClient().PostAsJsonAsync("/checkout", new CheckoutRequest(cardId, total));

    public async Task<GiftCardView> GetCardAsync(Guid id) =>
        (await CreateClient().GetFromJsonAsync<GiftCardView>($"/gift-cards/{id}"))!;

    public async Task DropDatabaseAsync()
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ShopDb>().Database.EnsureDeletedAsync();
    }
}
