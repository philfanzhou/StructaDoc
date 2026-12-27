using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StructaDoc.Adapters.Persistence;
using StructaDoc.Adapters.Persistence.Entities;
using StructaDoc.Adapters.Storage;
using StructaDoc.Application.Storage;

namespace StructaDoc.Adapters.Resources;

public sealed class ResourceInventory(StructaDocDbContext db, IFileStorage storage,
    TimeProvider clock, ILogger<ResourceInventory> log)
{
    private readonly string? scope = LifecycleIdentity.Store(storage);
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task RunAsync(bool automatic, CancellationToken ct)
    {
        if (scope == null) return;
        var now = Now;
        var cutoff = now.AddDays(-1);
        // Expiring a reservation changes its token. A delayed publisher cannot commit
        // its document after this point, even if its upload resumes after a crash.
        var stale = await db.Lifecycle.Where(x => x.Scope == scope && x.State == "writing"
            && x.CreatedUtc < cutoff && !db.Documents.Any(d => d.Id == x.TargetId)).Take(200).ToListAsync(ct);
        foreach (var row in stale)
        {
            row.State = "abandoned";
            row.Version = Guid.NewGuid();
            row.UpdatedUtc = now;
        }
        await db.SaveChangesAsync(ct);

        if (storage is not S3FileStorage s3) return;
        var bucket = s3.Inventory;
        var files = await bucket.ListAsync(["documents/", "parse-runs/"], ct);
        var protectedIds = (await db.Documents.Select(x => x.Id).ToListAsync(ct)).ToHashSet();
        protectedIds.UnionWith(await db.ParseRuns.Select(x => x.Id).ToListAsync(ct));
        protectedIds.UnionWith(await db.ParseSegments.Select(x => x.Id).ToListAsync(ct));
        protectedIds.UnionWith(await db.Lifecycle.Where(x => x.State == "writing").Select(x => x.TargetId).ToListAsync(ct));
        var recovered = (await db.Lifecycle.Where(x => x.Scope == scope && x.State == "removed")
            .Select(x => x.StorageRef!).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var previous = await db.Lifecycle.Where(x => x.Scope == scope && (x.State == "waiting" || x.State == "review"))
            .ToDictionaryAsync(x => x.StorageRef!, ct);
        var due = new List<(LifecycleRecord Row, InventoryFile File)>();
        var unknown = 0;
        var tracked = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var parts = file.Path.Split('/');
            if (parts.Length < 3 || !Guid.TryParseExact(parts[1], "N", out var id)
                || id == Guid.Empty || parts[1] != id.ToString("N")) { unknown++; continue; }
            if (protectedIds.Contains(id)) continue;
            var proof = recovered.Contains(file.Path) ? null : await ProofAsync(id, file, ct);
            var state = proof == null ? "review" : "waiting";
            if (proof == null) unknown++; else tracked++;
            var fingerprint = LifecycleIdentity.Hash(file.ETag, file.Size.ToString(), file.Modified.Ticks.ToString(), proof);
            if (!previous.Remove(file.Path, out var row) || row.Fingerprint != fingerprint || row.State != state)
            {
                if (row != null) Preserve(row);
                db.Lifecycle.Add(new LifecycleRecord
                {
                    Id = ObservationId(file.Path, recovered.Contains(file.Path)),
                    State = state,
                    Scope = scope,
                    TargetId = id,
                    StorageRef = file.Path,
                    CreatedUtc = now,
                    UpdatedUtc = now,
                    Fingerprint = fingerprint
                });
                continue;
            }
            row.UpdatedUtc = now;
            row.Version = Guid.NewGuid();
            if (automatic && proof != null && now >= row.CreatedUtc.AddDays(proof == "abandoned" ? 1 : 7))
                due.Add((row, file));
        }
        foreach (var old in previous.Values) Preserve(old);
        await db.SaveChangesAsync(ct);
        var removed = 0;
        long budget = 64 * 1024 * 1024;
        foreach (var (row, file) in due.OrderBy(x => x.Row.CreatedUtc).Take(32))
        {
            if (file.Size > budget) continue;
            budget -= file.Size;
            try
            {
                if (await RetireAsync(row, file, bucket, ct)) removed++;
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                // Stop this context after a failed transaction. Never flush a failed
                // retirement together with a later item's successful write.
                log.LogWarning("Recovery deferred for {Id} ({Reason})", row.Id, error.GetType().Name);
                throw;
            }
        }
        log.LogInformation("Storage inventory: {Count} listed, {Review} need review, {Tracked} tracked, {Removed} removed",
            files.Count, unknown, tracked, removed);
    }

    private string ObservationId(string path, bool restored) => (restored ? "r" : "o") + LifecycleIdentity.Hash(scope, path);

    private void Preserve(LifecycleRecord row)
    {
        if (row.BackupRef != null)
            db.Lifecycle.Add(new LifecycleRecord
            {
                Id = "p" + Guid.NewGuid().ToString("N"),
                State = "preserved",
                StorageRef = row.StorageRef,
                Scope = row.Scope,
                TargetId = row.TargetId,
                BackupRef = row.BackupRef,
                Digest = row.Digest,
                CreatedUtc = row.CreatedUtc,
                UpdatedUtc = Now
            });
        db.Lifecycle.Remove(row);
    }

    private async Task<string?> ProofAsync(Guid id, InventoryFile file, CancellationToken ct)
    {
        if (file.Size is <= 0 or > 33554432 || file.Modified > Now
            || await db.Documents.AnyAsync(x => x.Id == id || x.StorageRef == file.Path, ct)
            || await db.ParseRuns.AnyAsync(x => x.Id == id, ct)
            || await db.ParseAssets.AnyAsync(x => x.StorageRef == file.Path, ct)
            || await db.ParseArtifacts.AnyAsync(x => x.StorageRef == file.Path, ct)
            || await db.ParseSegments.AnyAsync(x => x.Id == id || x.StorageRef == file.Path, ct)) return null;
        if (file.Path == $"documents/{id:N}/original" && await db.Lifecycle.AnyAsync(x =>
            x.Scope == scope && x.TargetId == id && x.State == "abandoned"
            && x.Digest != null && x.StorageRef == file.Path && x.UpdatedUtc >= file.Modified, ct)) return "abandoned";
        // A document receipt can also own its child runs. Always require an
        // exact path in the immutable manifest, never just a prefix or an ID.
        var receipts = await db.CleanupJobs.AsNoTracking().Where(x => (x.TargetId == id
            || (x.TargetType == "document" && x.StorageRefsJson.Contains(file.Path)))
            && x.StorageScope == scope && x.Status == "completed" && x.CreatedAtUtc >= file.Modified)
            .Select(x => new { x.Id, x.StorageRefsJson }).ToListAsync(ct);
        return receipts.FirstOrDefault(x => JsonSerializer.Deserialize<string[]>(x.StorageRefsJson)?
            .Contains(file.Path, StringComparer.Ordinal) == true)?.Id.ToString("N");
    }

    private async Task<bool> RetireAsync(LifecycleRecord row, InventoryFile file, VersionedBucket bucket, CancellationToken ct)
    {
        var proof = await ProofAsync(row.TargetId, file, ct);
        if (proof == null) return false;
        var (bytes, _) = await bucket.ReadAsync(file, ct);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (proof == "abandoned" && !await db.Lifecycle.AnyAsync(x => x.Scope == scope
            && x.TargetId == row.TargetId && x.StorageRef == file.Path && x.State == "abandoned"
            && x.Digest == hash, ct)) return false;
        if (row.BackupRef == null)
        {
            row.BackupRef = $"recovery/{Guid.NewGuid():N}/content";
            row.Digest = hash;
            row.Version = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
        }
        if (hash != row.Digest) return false;
        using var source = new MemoryStream(bytes);
        await storage.WriteAsync(row.BackupRef, source, file.Size, ct);
        await using var read = await storage.OpenReadAsync(row.BackupRef, ct);
        if (Convert.ToHexStringLower(await SHA256.HashDataAsync(read, ct)) != hash) return false;
        // A concurrent inventory or a restored observation invalidates this claim.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        row.Version = Guid.NewGuid();
        row.State = "removed";
        await db.SaveChangesAsync(ct);
        if (await ProofAsync(row.TargetId, file, ct) != proof) return false;
        await bucket.DeleteAsync(file, ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
