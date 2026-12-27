using Microsoft.EntityFrameworkCore;
using ServiceMantle.Persistence.Relational.DataProtection;
using StructaDoc.Adapters.Persistence.Entities;

namespace StructaDoc.Adapters.Persistence;

public sealed class StructaDocDbContext(DbContextOptions<StructaDocDbContext> options)
    : DbContext(options)
{
    public DbSet<ApiClientEntity> ApiClients => Set<ApiClientEntity>();

    public DbSet<DocumentEntity> Documents => Set<DocumentEntity>();

    public DbSet<DocumentAccessGrantEntity> DocumentAccessGrants => Set<DocumentAccessGrantEntity>();

    public DbSet<LifecycleRecord> Lifecycle => Set<LifecycleRecord>();

    public DbSet<CleanupJobEntity> CleanupJobs => Set<CleanupJobEntity>();

    public DbSet<ParseRunEntity> ParseRuns => Set<ParseRunEntity>();

    public DbSet<ParsePageEntity> ParsePages => Set<ParsePageEntity>();

    public DbSet<ParseBlockEntity> ParseBlocks => Set<ParseBlockEntity>();

    public DbSet<ParseAssetEntity> ParseAssets => Set<ParseAssetEntity>();

    public DbSet<ParseArtifactEntity> ParseArtifacts => Set<ParseArtifactEntity>();

    public DbSet<ParseSegmentEntity> ParseSegments => Set<ParseSegmentEntity>();

    public DbSet<ProviderConfigEntity> ProviderConfigs => Set<ProviderConfigEntity>();

    public DbSet<ProviderConfigVersionEntity> ProviderConfigVersions =>
        Set<ProviderConfigVersionEntity>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        IncrementConcurrencyVersions();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        IncrementConcurrencyVersions();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Control-plane entities use a separate context and migration history on both providers.
        modelBuilder.ApplyConfigurationsFromAssembly(
            typeof(StructaDocDbContext).Assembly,
            type => type.Namespace?.StartsWith(
                "StructaDoc.Adapters.ControlPlane",
                StringComparison.Ordinal) is not true);
        // The Data Protection key ring's database form persists under the service's own identity:
        // key and revocation XML in the `sm:v1:` envelope, one row per (service, key id). The table
        // is business-schema state like any other, so it migrates with the assembly's own history.
        modelBuilder.AddServiceMantleDataProtectionKeys();
        ConfigureParseRunIdempotencyCollation(modelBuilder);
        UtcDateTimeConventions.Apply(modelBuilder);
    }

    private void ConfigureParseRunIdempotencyCollation(ModelBuilder modelBuilder)
    {
        var idempotencyKey = modelBuilder.Entity<ParseRunEntity>()
            .Property(parseRun => parseRun.IdempotencyKey);
        var providerName = Database.ProviderName;

        if (string.Equals(providerName, "Microsoft.EntityFrameworkCore.Sqlite", StringComparison.Ordinal))
        {
            idempotencyKey.UseCollation("BINARY");
        }
        else if (string.Equals(providerName, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.Ordinal))
        {
            idempotencyKey.UseCollation("C");
        }
        else if (providerName?.EndsWith(
            ".EntityFrameworkCore.MySql",
            StringComparison.Ordinal) is true)
        {
            idempotencyKey.UseCollation("ascii_bin").HasCharSet("ascii");
        }
    }

    private void IncrementConcurrencyVersions()
    {
        foreach (var entry in ChangeTracker.Entries<ApiClientEntity>())
        {
            if (entry.State == EntityState.Modified)
            {
                entry.Entity.ConcurrencyVersion++;
            }
        }

        foreach (var entry in ChangeTracker.Entries<DocumentEntity>())
        {
            if (entry.State == EntityState.Modified)
            {
                entry.Entity.ConcurrencyVersion++;
            }
        }

        foreach (var entry in ChangeTracker.Entries<ParseRunEntity>())
        {
            if (entry.State == EntityState.Modified)
            {
                entry.Entity.ConcurrencyVersion++;
            }
        }

        foreach (var entry in ChangeTracker.Entries<ProviderConfigEntity>())
        {
            if (entry.State == EntityState.Modified)
            {
                entry.Entity.ConcurrencyVersion++;
            }
        }

        foreach (var entry in ChangeTracker.Entries<CleanupJobEntity>())
        {
            if (entry.State == EntityState.Modified)
            {
                entry.Entity.ConcurrencyVersion++;
            }
        }
    }

}
