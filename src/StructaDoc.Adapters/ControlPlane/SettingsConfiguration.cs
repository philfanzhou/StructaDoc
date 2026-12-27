using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Npgsql;
using StructaDoc.Adapters.Persistence;
using StructaDoc.Application.Settings;

namespace StructaDoc.Adapters.ControlPlane;

/// <summary>
/// Configuration as the service actually sees it, once settings an administrator chose in the
/// browser are taken into account.
///
/// Precedence is decided here rather than by where a configuration source lands in a list. Host
/// builders do not agree on that order, and the test host appends sources after the application has
/// already configured itself, so an ordering-based rule would mean one thing in production and
/// another under test. Stored settings are layered on top of everything instead, and any key the
/// deployment pins through an environment variable or the command line is left out of that layer
/// entirely: it keeps winning because nothing was ever put above it.
///
/// Environment variables and the command line are read separately only to recognise which keys are
/// pinned. Their values reach the service through the application configuration as usual.
/// </summary>
public sealed class SettingsConfiguration
{
    private readonly IConfiguration deployment;
    private readonly HashSet<string> storedKeys;

    private SettingsConfiguration(
        IConfiguration effective,
        IConfiguration baseConfiguration,
        IConfiguration deployment,
        HashSet<string> storedKeys,
        bool needsRoleImport)
    {
        Effective = effective;
        Base = baseConfiguration;
        this.deployment = deployment;
        this.storedKeys = storedKeys;
        NeedsRoleImport = needsRoleImport;
    }

    /// <summary>
    /// Configuration including the stored settings that existed when this process started, which is
    /// what its options were bound from.
    /// </summary>
    public IConfiguration Effective { get; }

    internal bool NeedsRoleImport { get; }

    /// <summary>
    /// Configuration without any stored setting. Reporting what applies to a key with no stored row
    /// has to come from here: <see cref="Effective"/> still holds the value a row had at startup,
    /// so a row deleted since then would otherwise be reported as if it were still in force.
    /// </summary>
    public IConfiguration Base { get; }

    public static SettingsConfiguration Create(
        IConfiguration baseConfiguration,
        ControlPlaneOptions options,
        string[] commandLineArguments,
        ISettingSecretProtector secretProtector,
        StartupFault fault)
    {
        ArgumentNullException.ThrowIfNull(baseConfiguration);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(secretProtector);
        ArgumentNullException.ThrowIfNull(fault);

        var deployment = new ConfigurationBuilder()
            .AddEnvironmentVariables()
            .AddCommandLine(commandLineArguments ?? [])
            .Build();

        var loaded = Load(options, secretProtector, fault).ToDictionary(x => x.Key, x => x.Value);
        var adopted = loaded.Remove(OidcRoleMapping.Marker);
        if (adopted && OidcRoleMapping.Keys.Any(key => !loaded.ContainsKey(key)))
        {
            throw new InvalidOperationException("The stored OIDC role mapping is incomplete.");
        }

        var needsRoleImport = !adopted;
        var stored = loaded.Where(setting => deployment[setting.Key] is null
                || (adopted && OidcRoleMapping.Includes(setting.Key)))
            .ToArray();

        var storedKeys = stored
            .Select(setting => setting.Key)
            .ToHashSet(StringComparer.Ordinal);

        if (stored.Length == 0)
        {
            return new SettingsConfiguration(
                baseConfiguration,
                baseConfiguration,
                deployment,
                storedKeys,
                needsRoleImport);
        }

        var effective = new ConfigurationBuilder()
            .AddConfiguration(baseConfiguration)
            .AddInMemoryCollection(stored)
            .Build();

        return new SettingsConfiguration(
            effective,
            baseConfiguration,
            deployment,
            storedKeys,
            needsRoleImport);
    }

    /// <summary>
    /// True when the deployment pins this key, which is what makes a setting read-only in the web
    /// interface: writing it would store a value the service never reads.
    /// </summary>
    public bool IsManagedExternally(string key)
    {
        return !OidcRoleMapping.Includes(key) && deployment[key] is not null;
    }

    /// <summary>
    /// True when any value in this configuration section came from the store rather than from the
    /// deployment. It decides whether a section that fails validation can be dropped so the service
    /// still starts: a value written from the browser can be corrected from the browser, whereas a
    /// pinned one can only be corrected by whoever has the command line, who is better served by the
    /// service refusing to start.
    /// </summary>
    public bool IsStoredSection(string section)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(section);

        var prefix = section + ":";
        return storedKeys.Any(key => key.StartsWith(prefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// Configuration with every stored value from this section removed, which is what the service
    /// binds after rejecting one. Nothing from the section is kept: a client id without the authority
    /// that was refused alongside it is not a configuration anyone chose.
    /// </summary>
    public IConfiguration WithoutStoredSection(string section)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(section);

        if (!IsStoredSection(section))
        {
            return Effective;
        }

        var prefix = section + ":";
        var retained = storedKeys
            // A failure elsewhere in OIDC must not bring back an obsolete administrator role.
            .Where(key => OidcRoleMapping.Includes(key) || !key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(key => new KeyValuePair<string, string?>(key, Effective[key]))
            .ToArray();

        return new ConfigurationBuilder()
            .AddConfiguration(Base)
            .AddInMemoryCollection(retained)
            .Build();
    }

    /// <summary>
    /// True when the settings store holds a value in this section that the deployment has not
    /// pinned over, read without decrypting anything. The key ring's database form needs this
    /// before the key ring exists: a stored value in the <c>Database</c> section could itself be
    /// material the key ring decrypts, and a key ring located by a connection string that needs
    /// decrypting is a cycle rather than a configuration.
    /// </summary>
    public static bool HasStoredSection(
        ControlPlaneOptions options,
        string section,
        string[] commandLineArguments)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(section);

        using var connection = OpenSettingsStore(options);
        if (connection is null)
        {
            return false;
        }

        var deployment = new ConfigurationBuilder()
            .AddEnvironmentVariables()
            .AddCommandLine(commandLineArguments ?? [])
            .Build();

        var prefix = section + ":";
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT key FROM " + SettingsTable(options);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0);
            // The same two exclusions the loader applies: a key the catalog no longer publishes is
            // not steering the service, and a key the deployment pins over never reaches it.
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && SettingCatalog.Find(key) is not null && deployment[key] is null)
            {
                return true;
            }
        }

        return false;
    }

    private static string SettingsTable(ControlPlaneOptions options) =>
        options.Provider == DatabaseProvider.PostgreSql
            ? ControlPlaneDbContext.PostgreSqlSchema + ".settings"
            : "settings";

    // Before migrations the table may be absent. Connection and permission failures must
    // stop startup instead of silently switching to an unconfigured local control plane.
    private static DbConnection? OpenSettingsStore(ControlPlaneOptions options)
    {
        options.Validate();
        var postgres = options.Provider == DatabaseProvider.PostgreSql;
        if (!postgres && !File.Exists(options.DatabasePath))
        {
            return null;
        }

        DbConnection connection = postgres
            ? new NpgsqlConnection(options.ConnectionString)
            : new SqliteConnection(options.ConnectionString);
        try
        {
            connection.Open();
            using var probe = connection.CreateCommand();
            probe.CommandText = postgres
                ? $"SELECT 1 WHERE to_regclass('{SettingsTable(options)}') IS NOT NULL"
                : "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'settings'";
            if (probe.ExecuteScalar() is not null)
            {
                return connection;
            }
        }
        catch
        {
            connection.Dispose();
            throw;
        }

        connection.Dispose();
        return null;
    }

    private static IEnumerable<KeyValuePair<string, string?>> Load(
        ControlPlaneOptions options,
        ISettingSecretProtector secretProtector,
        StartupFault fault)
    {
        using var connection = OpenSettingsStore(options);
        if (connection is null)
        {
            yield break;
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM " + SettingsTable(options);
        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            var key = reader.GetString(0);
            if (key == OidcRoleMapping.Marker)
            {
                yield return new KeyValuePair<string, string?>(key, reader.GetString(1));
                continue;
            }

            // A key that is no longer settable must not keep steering the service after an upgrade
            // removed it from the catalog.
            var definition = SettingCatalog.Find(key);
            if (definition is null || reader.IsDBNull(1))
            {
                continue;
            }

            var value = reader.GetString(1);
            if (SettingCatalog.IsSecret(definition))
            {
                value = secretProtector.TryUnprotect(value)!;
                if (value is null)
                {
                    // The key ring that encrypted this is gone. Starting without the secret is the
                    // only option left, and saying so is what turns an unexplained sign-in failure
                    // into something an administrator can act on.
                    fault.Record(
                        SectionOf(key),
                        $"'{key}' could not be decrypted with the current Data Protection key ring and was ignored. Set it again.");
                    continue;
                }
            }

            yield return new KeyValuePair<string, string?>(key, value);
        }
    }

    private static string SectionOf(string key)
    {
        var separator = key.IndexOf(':', StringComparison.Ordinal);
        return separator > 0 ? key[..separator] : key;
    }
}
