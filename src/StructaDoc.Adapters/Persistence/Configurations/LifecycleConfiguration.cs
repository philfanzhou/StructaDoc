using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using StructaDoc.Adapters.Persistence.Entities;

namespace StructaDoc.Adapters.Persistence.Configurations;

internal sealed class LifecycleConfiguration : IEntityTypeConfiguration<LifecycleRecord>
{
    public void Configure(EntityTypeBuilder<LifecycleRecord> row)
    {
        row.ToTable("resource_lifecycle");
        row.HasKey(x => x.Id);
        row.Property(x => x.Id).HasColumnName("id").HasMaxLength(65).IsUnicode(false);
        row.Property(x => x.State).HasColumnName("state").HasMaxLength(32);
        row.Property(x => x.TargetId).HasColumnName("target_id");
        row.Property(x => x.Scope).HasColumnName("scope").HasMaxLength(64);
        row.Property(x => x.Fingerprint).HasColumnName("fingerprint").HasMaxLength(64);
        row.Property(x => x.StorageRef).HasColumnName("storage_ref");
        row.Property(x => x.BackupRef).HasColumnName("backup_ref");
        row.Property(x => x.Digest).HasColumnName("digest").HasMaxLength(64);
        row.Property(x => x.CreatedUtc).HasColumnName("created_utc");
        row.Property(x => x.UpdatedUtc).HasColumnName("updated_utc");
        row.Property(x => x.Version).HasColumnName("version").IsConcurrencyToken();
        row.HasIndex(x => new { x.State, x.UpdatedUtc });
        row.HasIndex(x => x.TargetId);
    }
}
