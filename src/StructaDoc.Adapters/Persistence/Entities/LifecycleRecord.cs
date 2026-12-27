namespace StructaDoc.Adapters.Persistence.Entities;

// A durable upload reservation or a version-specific storage observation. No document bytes.
public sealed class LifecycleRecord
{
    public required string Id { get; set; }
    public required string State { get; set; }
    public Guid TargetId { get; set; }
    public required string Scope { get; set; }
    public string? Fingerprint { get; set; }
    public string? StorageRef { get; set; }
    public string? BackupRef { get; set; }
    public string? Digest { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public Guid Version { get; set; } = Guid.NewGuid();
}
