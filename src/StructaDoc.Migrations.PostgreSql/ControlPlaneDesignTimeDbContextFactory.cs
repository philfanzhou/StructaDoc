using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using StructaDoc.Adapters.ControlPlane;
using StructaDoc.Adapters.Persistence;

namespace StructaDoc.Migrations.PostgreSql;

public sealed class ControlPlaneDesignTimeDbContextFactory : IDesignTimeDbContextFactory<ControlPlaneDbContext>
{
    public ControlPlaneDbContext CreateDbContext(string[] args)
    {
        var builder = new DbContextOptionsBuilder<ControlPlaneDbContext>();
        Adapters.ControlPlane.ServiceCollectionExtensions.ConfigureControlPlane(builder, new ControlPlaneOptions
        {
            Provider = DatabaseProvider.PostgreSql,
            PostgreSqlConnectionString = "Host=localhost;Database=structadoc_design",
        });
        return new ControlPlaneDbContext(builder.Options);
    }
}
