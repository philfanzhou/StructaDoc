using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using StructaDoc.Adapters.ControlPlane;

namespace StructaDoc.Migrations.Sqlite;

/// <summary>
/// SQLite control migrations live beside the SQLite business migrations.
/// </summary>
public sealed class ControlPlaneDesignTimeDbContextFactory
    : IDesignTimeDbContextFactory<ControlPlaneDbContext>
{
    public ControlPlaneDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<ControlPlaneDbContext>();
        optionsBuilder.UseSqlite(
            "Data Source=structadoc-control-design.db",
            sqlite => sqlite.MigrationsAssembly(
                typeof(ControlPlaneDesignTimeDbContextFactory).Assembly));

        return new ControlPlaneDbContext(optionsBuilder.Options);
    }
}
