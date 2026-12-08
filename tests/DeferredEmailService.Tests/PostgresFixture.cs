using DeferredEmailService.Shared.Data;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using Xunit;

namespace DeferredEmailService.Tests;

/// <summary>
/// Один PostgreSQL-контейнер на весь тестовый прогон.
/// Testcontainers сам поднимет, дождётся готовности и удалит после.
/// </summary>
public class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:16-alpine")
        .WithDatabase("emails_test")
        .WithUsername("test")
        .WithPassword("test")
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        await using var db = CreateContext();
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        await _container.DisposeAsync();
    }

    public EmailDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<EmailDbContext>()
            .UseNpgsql(ConnectionString)
            .Options;
        return new EmailDbContext(options);
    }
}

[CollectionDefinition(Name)]
public class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "Postgres";
}