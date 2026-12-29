using Accounts.Infrastructure;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Database;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Database;

public class MigrationModelTests
{
    [Fact]
    public void Model_HasNoChangesMissingFromMigrations()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("Database:Host", "none")]).Build();
        using var services = new ServiceCollection().AddAccountsDatabase(configuration).BuildServiceProvider();
        using var scope = services.CreateScope();

        scope.ServiceProvider.GetRequiredService<AccountsDbContext>().Database.HasPendingModelChanges().Should().BeFalse(
            "the model changed without a migration; run backend/scripts/add-migration.sh <Name>");
    }
}

/// <summary>Applies the real migrations to a throwaway database. Needs <c>ACCOUNTS_TEST_POSTGRES</c>.</summary>
public class PostgresMigrationTests
{
    [PostgresFact]
    public async Task Migrate_CreatesTheDatabaseAndSchema_AndIsIdempotent()
    {
        await using var database = TemporaryDatabase.Create();

        await MigrateAsync(database.ConnectionString);
        await MigrateAsync(database.ConnectionString);

        (await database.ScalarAsync(
            "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name <> '__EFMigrationsHistory'"))
            .Should().Be(72);
        (await database.ScalarAsync("SELECT count(*) FROM \"__EFMigrationsHistory\"")).Should().Be(MigrationCount);
    }

    [PostgresFact]
    public async Task ConcurrentMigrators_ApplyEachMigrationOnce()
    {
        await using var database = TemporaryDatabase.Create();

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => MigrateAsync(database.ConnectionString)));

        (await database.ScalarAsync("SELECT count(*) FROM \"__EFMigrationsHistory\"")).Should().Be(MigrationCount);
    }

    /// <summary>Every migration of the context, as EF Core finds them in the infrastructure assembly.</summary>
    private static readonly long MigrationCount = typeof(AccountsDbContext).Assembly.GetTypes()
        .Count(type => type.GetCustomAttributes(typeof(MigrationAttribute), false).Length > 0
            && type.GetCustomAttributes(typeof(DbContextAttribute), false).OfType<DbContextAttribute>()
                .Any(attribute => attribute.ContextType == typeof(AccountsDbContext)));

    private static async Task MigrateAsync(string connectionString)
    {
        var builder = WebApplication.CreateBuilder(["--Database:Migrate=only", $"--ConnectionStrings:Database={connectionString}"]);
        builder.Services.AddAccountsDatabase(builder.Configuration);
        (await builder.MigrateOnlyAsync()).Should().BeTrue();
    }
}
