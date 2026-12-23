using Npgsql;
using Testcontainers.PostgreSql;

namespace GiftCardShop.Tests;

/// <summary>
/// Uses the server in INTERLEAVE_POSTGRES if set, otherwise starts one in Docker.
/// Each shop gets its own uniquely named database.
/// </summary>
public class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    private string _server = "";

    public async Task InitializeAsync()
    {
        var external = Environment.GetEnvironmentVariable("INTERLEAVE_POSTGRES");
        if (!string.IsNullOrWhiteSpace(external))
        {
            _server = external;
            return;
        }

        _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await _container.StartAsync();
        _server = _container.GetConnectionString();
    }

    public string NewDatabase() =>
        new NpgsqlConnectionStringBuilder(_server) { Database = $"interleave_{Guid.NewGuid():N}" }.ConnectionString;

    public async Task DisposeAsync()
    {
        if (_container is not null) await _container.DisposeAsync();
    }
}
