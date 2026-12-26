using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StructaDoc.Adapters.ControlPlane;
using StructaDoc.Adapters.ControlPlane.Entities;
using StructaDoc.Adapters.Persistence;
using StructaDoc.Application.Settings;
using StructaDoc.Host.Settings;
using Testcontainers.PostgreSql;

namespace StructaDoc.DatabaseContractTests;

public sealed class PostgreSqlControlPlaneTests
{
    [Theory]
    [InlineData(DatabaseProvider.PostgreSql, null)]
    [InlineData(DatabaseProvider.PostgreSql, "Host=localhost")]
    [InlineData(DatabaseProvider.PostgreSql, "Data Source=control.db")]
    [InlineData(DatabaseProvider.Sqlite, "Host=localhost;Database=test")]
    [InlineData(DatabaseProvider.MySql, null)]
    public void Incomplete_or_mismatched_configuration_cannot_fall_back_to_sqlite(
        DatabaseProvider provider,
        string? connection)
    {
        var options = new ControlPlaneOptions { Provider = provider, PostgreSqlConnectionString = connection };
        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [DatabaseContractFact]
    public async Task PostgreSql_control_plane_survives_restart_beside_business_tables()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await postgres.StartAsync(TestContext.Current.CancellationToken);
        await VerifyAsync(postgres.GetConnectionString());
    }

    internal static async Task VerifyAsync(string connection)
    {
        var token = TestContext.Current.CancellationToken;
        var options = new ControlPlaneOptions
        {
            Provider = DatabaseProvider.PostgreSql,
            PostgreSqlConnectionString = connection,
            DatabasePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "control.db"),
        };
        var business = new DatabaseOptions { Provider = DatabaseProvider.PostgreSql, ConnectionString = connection };
        var protector = new DataProtectionSettingSecretProtector(new EphemeralDataProtectionProvider());
        var key = SettingCatalog.ParseMaxConcurrency;
        var configuration = new ConfigurationBuilder().Build();
        Assert.Null(SettingsConfiguration.Create(configuration, options, [], protector, new StartupFault()).Effective[key]);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControlPlane(options);
        services.AddPersistenceMigrationServices(business);
        var administrator = Guid.NewGuid();

        await using (var first = services.BuildServiceProvider())
        {
            await first.ApplyControlPlaneMigrationsAsync(token);
            await first.ApplyMigrationsAsync(business, token);
            await using var scope = first.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Settings.Add(new SettingEntity
            {
                Key = key,
                Value = "6",
                UpdatedAtUtc = DateTime.UtcNow,
                UpdatedBy = "test",
            });
            db.AdminUsers.Add(new AdminUserEntity
            {
                Id = administrator,
                Username = "operator",
                NormalizedUsername = "OPERATOR",
                DisplayName = "Operator",
                PasswordHash = "synthetic",
                SecurityStamp = Guid.NewGuid(),
                CreatedAtUtc = DateTime.UtcNow,
                IsActive = true,
            });
            db.SetupClaims.Add(new SetupClaimEntity
            {
                Id = SetupClaim.SingletonId,
                AdministratorId = administrator,
                ClaimedAtUtc = DateTime.UtcNow,
                ClaimedFromAddress = "127.0.0.1",
            });
            await db.SaveChangesAsync(token);
        }

        await using var second = services.BuildServiceProvider();
        await second.ApplyControlPlaneMigrationsAsync(token);
        await using var restored = second.CreateAsyncScope();
        var control = restored.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var documents = restored.ServiceProvider.GetRequiredService<StructaDocDbContext>();
        Assert.Equal(administrator, (await control.AdminUsers.SingleAsync(token)).Id);
        Assert.Equal(administrator, (await control.SetupClaims.SingleAsync(token)).AdministratorId);
        Assert.Equal(control.Database.GetMigrations(), await control.Database.GetAppliedMigrationsAsync(token));
        Assert.Equal(documents.Database.GetMigrations(), await documents.Database.GetAppliedMigrationsAsync(token));
        Assert.True(SettingsConfiguration.HasStoredSection(options, key.Split(':')[0], []));
        Assert.False(SettingsConfiguration.HasStoredSection(options, key.Split(':')[0], [$"--{key}=3"]));
        Assert.Equal("6", SettingsConfiguration.Create(configuration, options, [], protector, new StartupFault()).Effective[key]);
        Assert.False(Directory.Exists(Path.GetDirectoryName(options.DatabasePath)));
    }
}
