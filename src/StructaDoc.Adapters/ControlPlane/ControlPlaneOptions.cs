using Microsoft.Data.Sqlite;
using Npgsql;
using StructaDoc.Adapters.Persistence;

namespace StructaDoc.Adapters.ControlPlane;

public sealed class ControlPlaneOptions
{
    public const string SectionName = "ControlPlane";

    public DatabaseProvider Provider { get; init; } = DatabaseProvider.Sqlite;

    // Deployment-only. Never resolve this through the settings stored in the control plane.
    public string? PostgreSqlConnectionString { get; init; }

    public string DatabasePath { get; init; } = "./data/control.db";

    public string ConnectionString => Provider == DatabaseProvider.PostgreSql
        ? PostgreSqlConnectionString ?? string.Empty
        : new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString();

    public void Validate()
    {
        if (Provider == DatabaseProvider.PostgreSql)
        {
            try
            {
                var target = new NpgsqlConnectionStringBuilder(ConnectionString);
                if (!string.IsNullOrWhiteSpace(target.Host) && !string.IsNullOrWhiteSpace(target.Database))
                {
                    return;
                }
            }
            catch (ArgumentException)
            {
                // A parser diagnostic can include the submitted connection string.
            }

            throw new InvalidOperationException(
                "ControlPlane:PostgreSqlConnectionString requires an explicit host and database.");
        }

        if (Provider != DatabaseProvider.Sqlite || !string.IsNullOrEmpty(PostgreSqlConnectionString))
        {
            throw new InvalidOperationException(
                "Select ControlPlane:Provider Sqlite or PostgreSql and configure only the matching connection.");
        }

        if (string.IsNullOrWhiteSpace(DatabasePath))
        {
            throw new InvalidOperationException("ControlPlane:DatabasePath must be configured.");
        }
    }
}
