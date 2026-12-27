using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using StructaDoc.Adapters.Persistence;
using StructaDoc.Adapters.Persistence.Entities;
using StructaDoc.Adapters.Resources;
using StructaDoc.Adapters.Storage;

namespace StructaDoc.Persistence.Tests;

public sealed class ResourceInventoryTests
{
    [Fact]
    public async Task Only_a_receipted_unchanged_key_can_be_retired_after_verified_backup()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = new InMemoryS3Client();
        var store = new S3FileStorage(client, new FileStorageOptions { Bucket = "test" });
        var options = new DbContextOptionsBuilder<StructaDocDbContext>().UseSqlite("Data Source=:memory:").Options;
        await using var db = new StructaDocDbContext(options);
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.EnsureCreatedAsync(ct);
        var now = DateTime.UtcNow;
        var id = Guid.NewGuid();
        var path = $"documents/{id:N}/original";
        var unknown = $"documents/{Guid.NewGuid():N}/original";
        var data = "%PDF-1.7\n%%EOF"u8.ToArray();
        foreach (var key in new[] { path, unknown })
        {
            using var bytes = new MemoryStream(data);
            await store.WriteAsync(key, bytes, 1024, ct);
        }
        db.CleanupJobs.Add(new CleanupJobEntity
        {
            Id = Guid.NewGuid(),
            TargetType = "document",
            TargetId = id,
            StorageRefsJson = System.Text.Json.JsonSerializer.Serialize(new[] { path }),
            StorageScope = LifecycleIdentity.Store(store),
            Status = "completed",
            CreatedAtUtc = now.AddDays(-9),
            UpdatedAtUtc = now,
            NextAttemptAtUtc = now
        });
        await db.SaveChangesAsync(ct);
        var inventory = new ResourceInventory(db, store, TimeProvider.System, NullLogger<ResourceInventory>.Instance);
        await inventory.RunAsync(true, ct);
        var row = await db.Lifecycle.SingleAsync(x => x.State == "waiting", ct);
        row.CreatedUtc = now.AddDays(-8);
        await db.SaveChangesAsync(ct);
        await inventory.RunAsync(false, ct);
        Assert.True(client.Contains("structadoc/" + path));
        client.Modified = client.Modified.AddHours(1);
        await inventory.RunAsync(true, ct);
        db.ChangeTracker.Clear();
        var reset = await db.Lifecycle.SingleAsync(x => x.State == "waiting", ct);
        Assert.True(reset.CreatedUtc >= now);
        reset.CreatedUtc = now.AddDays(-8);
        await db.SaveChangesAsync(ct);
        await inventory.RunAsync(true, ct);
        Assert.True(client.Contains("structadoc/" + unknown));
        Assert.False(client.Contains("structadoc/" + path));
        var saved = await db.Lifecycle.SingleAsync(x => x.State == "removed", ct);
        Assert.Equal(data, client.Read("structadoc/" + saved.BackupRef));
    }
}
