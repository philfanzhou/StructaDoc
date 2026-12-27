using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using StructaDoc.Adapters.Persistence;
using StructaDoc.Adapters.Persistence.Entities;
using StructaDoc.Adapters.Storage;
using StructaDoc.Application.Authentication;
using StructaDoc.Application.ParseRuns;
using StructaDoc.Application.Resources;
using StructaDoc.Application.Storage;
using StructaDoc.Domain.ParseRuns;
using StructaDoc.Domain.Resources;

namespace StructaDoc.Adapters.Resources;

public sealed class EfCoreResourceDeletionService(
    StructaDocDbContext dbContext,
    IFileStorage fileStorage) : IResourceDeletionService
{
    private static readonly string[] FinalStatuses = ParseRunStatuses.Final;
    private const int DeletionAttempts = 3;

    public async Task<ResourceDeletionResult> RequestDocumentDeletionAsync(
        Guid documentId,
        ResourceAccessContext access,
        DateTime nowUtc,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < DeletionAttempts; attempt++)
        {
            var document = await ApplyAccess(
                    dbContext.Documents
                        .Include(item => item.ParseRuns)
                        .Where(item => item.Id == documentId),
                    access,
                    DocumentPermissions.Delete)
                .SingleOrDefaultAsync(cancellationToken);
            if (document is null)
            {
                return new(ResourceDeletionStatus.NotFound);
            }

            if (access.Exclusive)
            {
                if (!access.HasPrincipalIdentity) return new(ResourceDeletionStatus.NotFound);
                var caller = DocumentOwnerIdentity.From(access);
                if (!Owned(document, caller) || (access.UnattachedOnly && document.ParseRuns.Count != 0)
                    || document.ParseRuns.Any(run => !CreatedBy(run, caller))
                    || await dbContext.DocumentAccessGrants.AnyAsync(x => x.DocumentId == document.Id, cancellationToken))
                    return new(ResourceDeletionStatus.NotFound);
            }
            if (document.LifecycleState != ResourceLifecycleStates.Active)
            {
                return new(
                    ResourceDeletionStatus.AlreadyPending,
                    await ExistingJobIdAsync(
                        CleanupTargetTypes.Document,
                        documentId,
                        cancellationToken));
            }

            if (document.ParseRuns.Any(run => !FinalStatuses.Contains(run.Status)))
            {
                return new(ResourceDeletionStatus.ActiveParseRuns);
            }

            var refs = (await StorageRefsForRunsAsync(
                    dbContext.ParseRuns.Where(run => run.DocumentId == documentId),
                    cancellationToken))
                .Append(document.StorageRef)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            document.LifecycleState = ResourceLifecycleStates.DeletionPending;
            document.DeletionRequestedAtUtc = nowUtc;
            foreach (var run in document.ParseRuns)
            {
                run.LifecycleState = ResourceLifecycleStates.DeletionPending;
                run.DeletionRequestedAtUtc = nowUtc;
            }

            var job = NewJob(CleanupTargetTypes.Document, documentId, refs, nowUtc, access);
            dbContext.CleanupJobs.Add(job);
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                return new(ResourceDeletionStatus.Accepted, job.Id);
            }
            catch (DbUpdateConcurrencyException) when (attempt + 1 < DeletionAttempts)
            {
                // Parse Run creation increments the same Document concurrency version in its
                // transaction. Reloading makes the next pass observe that new active run.
                dbContext.ChangeTracker.Clear();
            }
        }

        throw new DbUpdateConcurrencyException(
            $"Document '{documentId:D}' kept changing while deletion was requested.");
    }

    public async Task<ResourceDeletionResult> RequestParseRunDeletionAsync(
        Guid parseRunId,
        ResourceAccessContext access,
        DateTime nowUtc,
        CancellationToken cancellationToken = default)
    {
        var run = await ApplyRunAccess(
            dbContext.ParseRuns.Where(item => item.Id == parseRunId),
            access,
            DocumentPermissions.Delete).SingleOrDefaultAsync(cancellationToken);
        if (run is null) return new(ResourceDeletionStatus.NotFound);
        if (access.Exclusive)
        {
            if (!access.HasPrincipalIdentity) return new(ResourceDeletionStatus.NotFound);
            var caller = DocumentOwnerIdentity.From(access);
            var parent = await dbContext.Documents.SingleAsync(x => x.Id == run.DocumentId, cancellationToken);
            if (!Owned(parent, caller) || !CreatedBy(run, caller)
                || await dbContext.DocumentAccessGrants.AnyAsync(x => x.DocumentId == parent.Id, cancellationToken))
                return new(ResourceDeletionStatus.NotFound);
            dbContext.Entry(parent).Property(x => x.ConcurrencyVersion).IsModified = true;
        }
        if (run.LifecycleState != ResourceLifecycleStates.Active)
            return new(
                ResourceDeletionStatus.AlreadyPending,
                await ExistingJobIdAsync(CleanupTargetTypes.ParseRun, parseRunId, cancellationToken));
        if (!FinalStatuses.Contains(run.Status)) return new(ResourceDeletionStatus.ActiveParseRuns);
        var refs = (await StorageRefsForRunsAsync(
                dbContext.ParseRuns.Where(item => item.Id == parseRunId),
                cancellationToken))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        run.LifecycleState = ResourceLifecycleStates.DeletionPending;
        run.DeletionRequestedAtUtc = nowUtc;
        var job = NewJob(CleanupTargetTypes.ParseRun, parseRunId, refs, nowUtc, access);
        dbContext.CleanupJobs.Add(job);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new(ResourceDeletionStatus.Accepted, job.Id);
    }

    private Task<Guid?> ExistingJobIdAsync(
        string type,
        Guid id,
        CancellationToken cancellationToken) => dbContext.CleanupJobs.AsNoTracking()
            .Where(job => job.TargetType == type && job.TargetId == id)
            .Select(job => (Guid?)job.Id)
            .SingleOrDefaultAsync(cancellationToken);
    private async Task<IReadOnlyList<string>> StorageRefsForRunsAsync(
        IQueryable<ParseRunEntity> runs,
        CancellationToken cancellationToken)
    {
        var runRows = await runs
            .AsNoTracking()
            .OrderBy(run => run.Id)
            .Select(run => new RunStorageRow(run.Id, run.ConversionJson))
            .ToArrayAsync(cancellationToken);
        var assetRows = await runs
            .AsNoTracking()
            .SelectMany(run => run.Assets)
            .OrderBy(asset => asset.ParseRunId)
            .ThenBy(asset => asset.Id)
            .Select(asset => new StorageRefRow(
                asset.ParseRunId,
                asset.Id,
                asset.StorageRef))
            .ToArrayAsync(cancellationToken);
        var artifactRows = await runs
            .AsNoTracking()
            .SelectMany(run => run.Artifacts)
            .OrderBy(artifact => artifact.ParseRunId)
            .ThenBy(artifact => artifact.Id)
            .Select(artifact => new StorageRefRow(
                artifact.ParseRunId,
                artifact.Id,
                artifact.StorageRef))
            .ToArrayAsync(cancellationToken);
        var segmentRows = await runs
            .AsNoTracking()
            .SelectMany(run => run.Segments)
            .OrderBy(segment => segment.ParseRunId)
            .ThenBy(segment => segment.Id)
            .Select(segment => new StorageRefRow(
                segment.ParseRunId,
                segment.Id,
                segment.StorageRef))
            .ToArrayAsync(cancellationToken);

        var assetsByRun = assetRows.ToLookup(row => row.ParseRunId);
        var artifactsByRun = artifactRows.ToLookup(row => row.ParseRunId);
        var segmentsByRun = segmentRows.ToLookup(row => row.ParseRunId);
        var storageRefs = new List<string>(
            runRows.Length
            + assetRows.Length
            + artifactRows.Length
            + (segmentRows.Length * 2));

        foreach (var run in runRows)
        {
            storageRefs.AddRange(assetsByRun[run.Id].Select(row => row.StorageRef));
            storageRefs.AddRange(artifactsByRun[run.Id].Select(row => row.StorageRef));
            storageRefs.Add($"parse-runs/{run.Id:N}/provider/result.zip");
            await AppendDerivedManifestOutputsAsync(
                storageRefs,
                run.Id,
                $"Parse Run '{run.Id:D}'",
                cancellationToken);
            foreach (var segment in segmentsByRun[run.Id])
            {
                storageRefs.Add(segment.StorageRef);
                storageRefs.Add($"parse-runs/{segment.Id:N}/provider/result.zip");
                await AppendDerivedManifestOutputsAsync(
                    storageRefs,
                    segment.Id,
                    $"Parse Segment '{segment.Id:D}'",
                    cancellationToken);
                // A merged bundle keeps only the concatenated Markdown row, so each segment's own
                // Markdown object stays outside committed rows even after a successful merge.
                storageRefs.Add($"parse-runs/{segment.Id:N}/artifacts/markdown.md");
            }

            if (segmentsByRun[run.Id].Any())
            {
                // The merged parent Markdown is written before the final canonical commit, so a
                // failed commit leaves this deterministic object without a committed row.
                storageRefs.Add($"parse-runs/{run.Id:N}/artifacts/document.md");
            }

            if (run.ConversionJson is not null)
            {
                RunConversion conversion;
                try
                {
                    conversion = RunConversion.FromJson(run.ConversionJson);
                }
                catch (JsonException)
                {
                    throw new InvalidDataException(
                        $"The persisted conversion snapshot for Parse Run '{run.Id:D}' is invalid. "
                        + "Restore or repair this record before requesting deletion again.");
                }

                storageRefs.Add(conversion.StorageRef);
            }
        }

        return storageRefs;
    }

    // A run or segment normalized by the current normalizer owns a durable manifest of every
    // planned derived key. Its key is always inventoried — deleting a missing object is an
    // idempotent no-op — and a manifest that exists but is malformed or targets another identity
    // fails the whole deletion request before any lifecycle mutation. A manifest that is truly
    // absent is the legacy case and falls back to committed rows plus the known deterministic
    // keys the caller already collected.
    private async Task AppendDerivedManifestOutputsAsync(
        List<string> storageRefs,
        Guid identity,
        string identityDescription,
        CancellationToken cancellationToken)
    {
        storageRefs.Add(DerivedOutputManifest.StorageKey(identity));
        var outputs = await DerivedOutputManifest.ReadAsync(
            fileStorage,
            identity,
            identityDescription,
            cancellationToken);
        if (outputs is not null)
        {
            storageRefs.AddRange(outputs);
        }
    }

    private sealed record RunStorageRow(Guid Id, string? ConversionJson);

    private sealed record StorageRefRow(Guid ParseRunId, Guid Id, string StorageRef);

    private static bool Owned(DocumentEntity doc, DocumentOwnerIdentity caller) =>
        doc.OwnerIssuer?.SequenceEqual(caller.Issuer) == true && doc.OwnerSubject?.SequenceEqual(caller.Subject) == true;

    private static bool CreatedBy(ParseRunEntity run, DocumentOwnerIdentity caller) =>
        run.CreatedByIssuer?.SequenceEqual(caller.Issuer) == true && run.CreatedBySubject?.SequenceEqual(caller.Subject) == true;

    private CleanupJobEntity NewJob(string type, Guid id, IReadOnlyList<string> refs,
        DateTime now, ResourceAccessContext access) => new()
        {
            Id = Guid.NewGuid(),
            TargetType = type,
            RequestedBy = LifecycleIdentity.Caller(access),
            StorageScope = LifecycleIdentity.Store(fileStorage),
            TargetId = id,
            StorageRefsJson = JsonSerializer.Serialize(refs),
            Status = CleanupJobStatuses.Pending,
            NextAttemptAtUtc = now,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

    private static IQueryable<DocumentEntity> ApplyAccess(
        IQueryable<DocumentEntity> query,
        ResourceAccessContext access,
        DocumentPermissions permission) => access.IsAdministrator ? query : access.HasPrincipalIdentity ? ApplyPrincipalAccess(query, DocumentOwnerIdentity.From(access), permission) : query.Where(_ => false);
    private static IQueryable<ParseRunEntity> ApplyRunAccess(IQueryable<ParseRunEntity> query, ResourceAccessContext access, DocumentPermissions permission) => access.IsAdministrator ? query : access.HasPrincipalIdentity ? ApplyPrincipalRunAccess(query, DocumentOwnerIdentity.From(access), permission) : query.Where(_ => false);

    private static IQueryable<DocumentEntity> ApplyPrincipalAccess(
        IQueryable<DocumentEntity> query,
        DocumentOwnerIdentity owner,
        DocumentPermissions permission) => query.Where(
            document => document.OwnerIssuer == owner.Issuer && document.OwnerSubject == owner.Subject || document.AccessGrants.Any(
                grant => grant.PrincipalIssuer == owner.Issuer && grant.PrincipalSubject == owner.Subject && (grant.Permissions & (int)permission) == (int)permission));
    private static IQueryable<ParseRunEntity> ApplyPrincipalRunAccess(
        IQueryable<ParseRunEntity> query,
        DocumentOwnerIdentity owner,
        DocumentPermissions permission) => query.Where(
            run => run.Document.OwnerIssuer == owner.Issuer && run.Document.OwnerSubject == owner.Subject || run.Document.AccessGrants.Any(
                grant => grant.PrincipalIssuer == owner.Issuer && grant.PrincipalSubject == owner.Subject && (grant.Permissions & (int)permission) == (int)permission));
}
