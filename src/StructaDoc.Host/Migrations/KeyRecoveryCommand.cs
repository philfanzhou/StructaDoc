using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using ServiceMantle.Audit;
using ServiceMantle.Persistence.Relational.Stores;
using StructaDoc.Adapters.Authentication;
using StructaDoc.Adapters.ControlPlane;
using StructaDoc.Adapters.Persistence;
using StructaDoc.Adapters.Persistence.Entities;
using StructaDoc.Application.Settings;
using StructaDoc.Domain.ParseRuns;

namespace StructaDoc.Host.Migrations;

/// <summary>Offline only. Both contexts must share the restored PostgreSQL database.</summary>
public static class KeyRecoveryCommand
{
    public const string Flag = "--recover-keys";

    public static async Task<int> RunAsync(string[] args)
    {
        if (args is not [Flag] and not [Flag, "--apply", _])
        {
            Console.Error.WriteLine("Usage: --recover-keys [--apply PLAN]");
            return 2;
        }

        try
        {
            var connection = Environment.GetEnvironmentVariable("STRUCTADOC_RECOVERY_CONNECTION");
            var directory = Environment.GetEnvironmentVariable("STRUCTADOC_RECOVERY_DIRECTORY");
            if (string.IsNullOrWhiteSpace(connection) || string.IsNullOrWhiteSpace(directory))
            {
                Console.Error.WriteLine("Supply a dedicated recovery connection and a private output directory.");
                return 2;
            }

            var confirmation = args.Length == 3 ? args[2] : null;
            var plan = await RecoverAsync(connection, directory, confirmation);
            Console.WriteLine(confirmation is null
                ? $"Preview only. Review the isolated target before using {Flag} --apply {plan}"
                : "Recovery committed. Secure the output and verify the restore with workers paused.");
            return 0;
        }
        catch (Exception)
        {
            // Driver, parser and filesystem diagnostics may contain credentials.
            Console.Error.WriteLine("Recovery stopped. Check target, schema, output permissions and plan. " +
                "After any uncertain commit quarantine the output and start from a fresh restore.");
            return 1;
        }
    }

    public static async Task<string> RecoverAsync(string connectionString, string directory, string? confirmation)
    {
        if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory)
            || Directory.EnumerateFileSystemEntries(directory).Any()
            || new DirectoryInfo(directory).LinkTarget is not null
            || (!OperatingSystem.IsWindows() && File.GetUnixFileMode(directory) !=
                (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)))
        {
            throw new InvalidOperationException("An empty private directory is required.");
        }

        var options = new ControlPlaneOptions
        {
            Provider = DatabaseProvider.PostgreSql,
            PostgreSqlConnectionString = connectionString,
        };
        var controlBuilder = new DbContextOptionsBuilder<ControlPlaneDbContext>();
        Adapters.ControlPlane.ServiceCollectionExtensions.ConfigureControlPlane(controlBuilder, options);
        await using var control = new ControlPlaneDbContext(controlBuilder.Options);
        await using var tx = await control.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var connection = (NpgsqlConnection)control.Database.GetDbConnection();
        await using var db = new StructaDocDbContext(new DbContextOptionsBuilder<StructaDocDbContext>()
            .UseNpgsql(connection, pg => pg.MigrationsAssembly(DatabaseMigrationAssemblies.PostgreSql)).Options);
        await db.Database.UseTransactionAsync(tx.GetDbTransaction());
        if (confirmation is null)
        {
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
        }

        await db.Database.ExecuteSqlRawAsync("SET LOCAL search_path TO public");
        if (confirmation is not null)
        {
            await db.Database.ExecuteSqlRawAsync("""
                LOCK TABLE structadoc_control.admin_users, structadoc_control.settings,
                    structadoc_control.setup_claims, service_data_protection_keys, api_clients,
                    provider_configs, provider_config_versions, parse_runs, parse_segments
                IN ACCESS EXCLUSIVE MODE NOWAIT
                """);
        }

        foreach (var context in new DbContext[] { control, db })
        {
            var expected = context.Database.GetMigrations().Order().ToArray();
            if (expected.Length == 0 || !expected.SequenceEqual((await context.Database.GetAppliedMigrationsAsync()).Order()))
            {
                throw new InvalidOperationException("Restore matching schemas first.");
            }
        }

        var admins = await control.AdminUsers.OrderBy(a => a.Id).ToListAsync();
        // Deployment bootstrap creates an administrator without an interactive setup claim.
        var claims = await control.SetupClaims.OrderBy(c => c.Id).ToListAsync();
        if (!admins.Any(a => a.IsActive))
        {
            throw new InvalidOperationException("An initialized control plane with an active administrator is required.");
        }

        var settings = await control.Settings.OrderBy(s => s.Key).ToListAsync();
        var secrets = settings.Where(s => SettingCatalog.Find(s.Key) is { } definition
            && SettingCatalog.IsSecret(definition)).ToList();
        var clients = await db.ApiClients.Where(c => c.IsActive && c.RevokedAtUtc == null)
            .OrderBy(c => c.Id).ToListAsync();
        var providers = await db.ProviderConfigs.Include(p => p.Versions).OrderBy(p => p.Id).ToListAsync();
        var affected = providers.Select(p => (Config: p, Version: p.Versions.Single(v => v.Id == p.CurrentVersionId)))
            .Where(pair => pair.Version.ProtectedCredential is not null).ToArray();
        var runs = await db.ParseRuns
            .Where(r => !ParseRunStatuses.Final.Contains(r.Status)
                && (r.ProtectedSubmissionContinuation != null
                    || r.Segments.Any(s => s.ProtectedSubmissionContinuation != null)
                    || db.ProviderConfigVersions.Any(v => v.Id == r.ProviderConfigVersion && v.ProtectedCredential != null)))
            .OrderBy(r => r.Id).ToListAsync();
        var keyIds = await db.Database.SqlQueryRaw<string>("""
            SELECT key_id AS "Value" FROM service_data_protection_keys
            WHERE service_id = 'structadoc' ORDER BY key_id
            """).ToListAsync();
        var documents = await db.Documents.CountAsync();
        var grants = await db.DocumentAccessGrants.CountAsync();
        var plan = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            connection.DataSource,
            connection.Database,
            admins,
            claims,
            settings,
            clients,
            providers = providers.Select(p => new { p.Id, p.CurrentVersionId, p.ConcurrencyVersion }),
            runs = runs.Select(r => new { r.Id, r.Status, r.ConcurrencyVersion }),
            keyIds,
            documents,
            grants,
        })))[..24];

        Console.WriteLine($"Administrators={admins.Count}, active clients={clients.Count}, documents={documents}, " +
            $"grants={grants}, ring entries={keyIds.Count}, secret settings={secrets.Count}, " +
            $"providers to disable={affected.Length}, interrupted runs={runs.Count}.");
        if (confirmation is null)
        {
            return plan;
        }

        if (!string.Equals(confirmation, plan, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Preview is stale.");
        }

        var now = DateTime.UtcNow;
        foreach (var admin in admins)
        {
            admin.SecurityStamp = Guid.NewGuid();
        }

        control.Settings.RemoveRange(secrets);
        foreach (var row in settings.Where(s => s.Key == SettingCatalog.OidcEnabled
            || s.Key == SettingCatalog.LayoutRuntimeBaseUrl || s.Key == SettingCatalog.RecognitionEnabled))
        {
            row.Value = row.Key == SettingCatalog.LayoutRuntimeBaseUrl ? "" : "false";
            row.UpdatedAtUtc = now;
            row.UpdatedBy = "offline-recovery";
        }

        var issued = new List<object>();
        foreach (var client in clients)
        {
            var replacement = ApiKeyCredential.Create(client.Id);
            client.SecretHash = replacement.SecretHash;
            issued.Add(new { client.Id, client.Scopes, replacement.Credential });
        }

        // Retain old version IDs and ciphertext as historical evidence. An ordinary edit of
        // the current version would otherwise inherit an unreadable credential when omitted.
        foreach (var (config, version) in affected)
        {
            config.IsEnabled = false;
            config.DefaultMarker = null;
            config.CurrentVersionId = Guid.NewGuid();
            config.UpdatedAtUtc = now;
            db.ProviderConfigVersions.Add(new ProviderConfigVersionEntity
            {
                Id = config.CurrentVersionId,
                ProviderConfigId = config.Id,
                VersionNumber = checked(config.Versions.Max(v => v.VersionNumber) + 1),
                BaseUrl = version.BaseUrl,
                Backend = version.Backend,
                Model = version.Model,
                CreatedAtUtc = now,
            });
        }

        // A lost submission checkpoint cannot prove whether an upstream charge occurred.
        // Keep external IDs and the old immutable snapshot, and never resubmit this run.
        foreach (var run in runs)
        {
            var cancelled = run.Status == ParseRunStatuses.CancelRequested;
            run.Status = cancelled ? ParseRunStatuses.Cancelled : ParseRunStatuses.Failed;
            run.ErrorCode = cancelled ? null : "recovery.key_lost";
            run.ErrorMessage = cancelled ? null : "Check the upstream task before creating a new Parse Run.";
            run.Stage = null;
            run.ClaimedBy = null;
            run.LeaseExpiresAtUtc = null;
            run.ProtectedSubmissionContinuation = null;
            run.CompletedAtUtc = now;
            run.NextAttemptAtUtc = now;
        }

        await db.Database.ExecuteSqlRawAsync("""
            DELETE FROM service_data_protection_keys WHERE service_id = 'structadoc'
            """);
        await db.SaveChangesAsync();
        await new EfCoreManagementAuditWriter<ControlPlaneDbContext>(control).RecordAsync(
            ManagementAuditEvent.Create(
                ManagementAuditOperator.Create(WellKnownManagementAuditOperatorSources.System, "offline-recovery"),
                ManagementAuditCatalog.Actions.KeysRecovered,
                ManagementAuditTarget.Create(ManagementAuditCatalog.TargetTypes.Installation, "structadoc"),
                ManagementAuditOutcome.Success,
                occurredAtUtc: now,
                securityDescription: "Replaced the key ring and client credentials on an isolated restore."),
            CancellationToken.None);
        await control.SaveChangesAsync();

        WriteNew(directory, "clients.json", JsonSerializer.SerializeToUtf8Bytes(issued));
        WriteNew(directory, "reconciliation.json", JsonSerializer.SerializeToUtf8Bytes(new
        {
            Providers = affected.Select(p => p.Config.Id),
            InterruptedRuns = runs.Select(r => r.Id),
        }));
        WriteNew(directory, "root-key", System.Text.Encoding.UTF8.GetBytes(
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
        await tx.CommitAsync();
        return plan;
    }

    private static void WriteNew(string directory, string name, byte[] content)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(Path.Combine(directory, name), options);
        stream.Write(content);
        stream.Flush(flushToDisk: true);
    }
}
