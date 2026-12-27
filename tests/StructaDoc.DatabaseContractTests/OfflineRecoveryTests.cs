using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StructaDoc.Adapters.Authentication;
using StructaDoc.Adapters.ControlPlane;
using StructaDoc.Adapters.ControlPlane.Entities;
using StructaDoc.Adapters.Persistence;
using StructaDoc.Adapters.Persistence.Entities;
using StructaDoc.Application.Settings;
using StructaDoc.Domain.ParseRuns;
using StructaDoc.Host.Migrations;
using StructaDoc.Host.Settings;
using Testcontainers.PostgreSql;

namespace StructaDoc.DatabaseContractTests;

public sealed class OfflineRecoveryTests
{
    [DatabaseContractFact]
    public async Task Recover_a_restored_database_without_the_original_key()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await postgres.StartAsync(TestContext.Current.CancellationToken);
        await VerifyAsync(postgres.GetConnectionString());
    }

    internal static async Task VerifyAsync(string connection)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("structadoc-restore-").FullName;
        try
        {
            await PostgreSqlControlPlaneTests.VerifyAsync(connection);
            var services = new ServiceCollection();
            var options = new ControlPlaneOptions
            {
                Provider = DatabaseProvider.PostgreSql,
                PostgreSqlConnectionString = connection,
            };
            services.AddControlPlane(options);
            services.AddPersistenceMigrationServices(new DatabaseOptions
            {
                Provider = DatabaseProvider.PostgreSql,
                ConnectionString = connection,
            });
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<StructaDocDbContext>();
            var control = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var admin = await control.AdminUsers.AsNoTracking().SingleAsync(ct);
            var now = DateTime.UtcNow;
            var protector = new DataProtectionSettingSecretProtector(new EphemeralDataProtectionProvider());
            string[] legacy = ["--Oidc:AdministratorRole=admin", "--Oidc:RoleClaim=groups"];
            SettingsConfiguration Load(params string[] args) => SettingsConfiguration.Create(
                new ConfigurationBuilder().AddCommandLine(args).Build(), options, args, protector, new StartupFault());
            await OidcRoleMapping.AdoptAsync(provider, Load(legacy), ct);

            control.Settings.Add(new SettingEntity
            {
                Key = SettingCatalog.OidcClientSecret,
                Value = "unreadable",
                UpdatedAtUtc = now,
                UpdatedBy = "fixture",
            });
            await control.SaveChangesAsync(ct);
            var original = ApiKeyCredential.Create(Guid.NewGuid());
            var retired = ApiKeyCredential.Create(Guid.NewGuid());
            foreach (var client in new[] { original, retired })
            {
                db.ApiClients.Add(new ApiClientEntity
                {
                    Id = client.ClientId,
                    SecretHash = client.SecretHash,
                    Name = client.ClientId.ToString(),
                    Scopes = "documents:read",
                    CreatedAtUtc = now,
                    IsActive = client == original,
                    RevokedAtUtc = client == retired ? now : null,
                });
            }

            var config = new ProviderConfigEntity
            {
                Id = Guid.NewGuid(),
                Name = "fixture",
                ProviderType = "cloud",
                IsEnabled = true,
                DefaultMarker = "default",
                CurrentVersionId = Guid.NewGuid(),
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            };
            var versionId = config.CurrentVersionId;
            config.Versions.Add(new ProviderConfigVersionEntity
            {
                Id = versionId,
                VersionNumber = 1,
                BaseUrl = "https://fixture.invalid/",
                ProtectedCredential = "lost",
                CreatedAtUtc = now,
            });
            db.ProviderConfigs.Add(config);
            var document = new DocumentEntity
            {
                Id = Guid.NewGuid(),
                OriginalFileName = "fixture.pdf",
                MediaType = "application/pdf",
                Extension = ".pdf",
                StorageRef = "documents/fixture/original",
                Sha256 = new string('a', 64),
                SizeBytes = 1024,
                OwnerIssuer = "structadoc:api-client"u8.ToArray(),
                OwnerSubject = original.ClientId.ToByteArray(),
                CreatedAtUtc = now,
            };
            db.Documents.Add(document);
            db.DocumentAccessGrants.Add(new DocumentAccessGrantEntity
            {
                Id = Guid.NewGuid(),
                DocumentId = document.Id,
                PrincipalIssuer = "issuer"u8.ToArray(),
                PrincipalSubject = "subject"u8.ToArray(),
                CreatedByLegacy = "test"u8.ToArray(),
                Permissions = 1,
                CreatedAtUtc = now,
            });
            foreach (var status in new[] { ParseRunStatuses.Succeeded, ParseRunStatuses.Running, ParseRunStatuses.CancelRequested })
            {
                db.ParseRuns.Add(new ParseRunEntity
                {
                    Id = Guid.NewGuid(),
                    DocumentId = document.Id,
                    Status = status,
                    ProviderType = config.ProviderType,
                    ProviderConfigId = config.Id,
                    ProviderConfigVersion = versionId,
                    OptionsJson = "{}",
                    SourceMediaType = document.MediaType,
                    SubmittedMediaType = document.MediaType,
                    ExternalTaskId = status,
                    ProtectedSubmissionContinuation = status == ParseRunStatuses.Running ? "lost" : null,
                    CreatedAtUtc = now,
                    NextAttemptAtUtc = now,
                });
            }

            await db.SaveChangesAsync(ct);
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO service_data_protection_keys (service_id, key_id, encrypted_xml)
                VALUES ('structadoc','previous','lost'), ('other','retained','unrelated')
                """, ct);
            db.ChangeTracker.Clear();
            control.ChangeTracker.Clear();

            Task<string> RecoverAsync(string? plan) => KeyRecoveryCommand.RecoverAsync(connection, directory, plan);
            var preview = await RecoverAsync(null);
            Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
            await db.ApiClients.Where(c => c.Id == original.ClientId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Scopes, "documents:write"), ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => RecoverAsync(preview));
            Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
            Assert.Equal(original.SecretHash, (await db.ApiClients.AsNoTracking().SingleAsync(c => c.IsActive, ct)).SecretHash);
            Assert.True(await control.Settings.AnyAsync(s => s.Key == SettingCatalog.OidcClientSecret, ct));

            var plan = await RecoverAsync(null);
            await RecoverAsync(plan);
            await Assert.ThrowsAsync<InvalidOperationException>(() => RecoverAsync(plan));
            var restoredAdmin = await control.AdminUsers.SingleAsync(ct);
            Assert.Equal(admin.Id, restoredAdmin.Id);
            Assert.Equal(admin.PasswordHash, restoredAdmin.PasswordHash);
            Assert.NotEqual(admin.SecurityStamp, restoredAdmin.SecurityStamp);
            Assert.Equal(admin.Id, (await control.SetupClaims.SingleAsync(ct)).AdministratorId);
            Assert.False(await control.Settings.AnyAsync(s => s.Key == SettingCatalog.OidcClientSecret, ct));
            var settings = await control.Settings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value, ct);
            Assert.Equal("admin", settings[SettingCatalog.OidcAdministratorRole]);
            Assert.Equal("groups", settings[SettingCatalog.OidcRoleClaim]);
            Assert.Equal("6", settings[SettingCatalog.ParseMaxConcurrency]);
            Assert.Equal("admin", Load().Effective[SettingCatalog.OidcAdministratorRole]);
            Assert.Equal("groups", Load("--Oidc:RoleClaim=stale").Effective[SettingCatalog.OidcRoleClaim]);
            Assert.Equal("other", await db.Database.SqlQueryRaw<string>(
                "SELECT service_id AS \"Value\" FROM service_data_protection_keys").SingleAsync(ct));
            Assert.Equal(1, await control.Database.SqlQueryRaw<int>(
                "SELECT count(*)::int AS \"Value\" FROM structadoc_control.service_audit_logs WHERE action='structadoc.keys_recovered'")
                .SingleAsync(ct));
            var restored = await db.Documents.SingleAsync(ct);
            Assert.Equal(document.OwnerSubject, restored.OwnerSubject);
            Assert.Equal(document.StorageRef, restored.StorageRef);
            Assert.Equal(1, (await db.DocumentAccessGrants.SingleAsync(ct)).Permissions);
            Assert.Equal(retired.SecretHash, (await db.ApiClients.SingleAsync(c => !c.IsActive, ct)).SecretHash);
            var active = await db.ApiClients.SingleAsync(c => c.IsActive, ct);
            Assert.Equal("documents:write", active.Scopes);
            Assert.False(original.SecretHash.SequenceEqual(active.SecretHash));
            using var handoff = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(directory, "clients.json"), ct));
            var issued = Assert.Single(handoff.RootElement.EnumerateArray());
            Assert.True(ApiKeyCredential.TryParse(issued.GetProperty("Credential").GetString()!, out var id, out var hash));
            Assert.Equal(original.ClientId, id);
            Assert.True(active.SecretHash.SequenceEqual(hash));
            Assert.Equal(32, Convert.FromBase64String(await File.ReadAllTextAsync(Path.Combine(directory, "root-key"), ct)).Length);
            var current = await db.ProviderConfigs.SingleAsync(ct);
            Assert.False(current.IsEnabled);
            Assert.Null(current.DefaultMarker);
            Assert.Null((await db.ProviderConfigVersions.SingleAsync(v => v.Id == current.CurrentVersionId, ct)).ProtectedCredential);
            Assert.Equal("lost", (await db.ProviderConfigVersions.SingleAsync(v => v.Id == versionId, ct)).ProtectedCredential);
            Assert.Equal(versionId, (await db.ParseRuns.SingleAsync(r => r.Status == ParseRunStatuses.Succeeded, ct)).ProviderConfigVersion);
            Assert.Equal("recovery.key_lost", (await db.ParseRuns.SingleAsync(r => r.Status == ParseRunStatuses.Failed, ct)).ErrorCode);
            Assert.Equal(ParseRunStatuses.CancelRequested,
                (await db.ParseRuns.SingleAsync(r => r.Status == ParseRunStatuses.Cancelled, ct)).ExternalTaskId);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
