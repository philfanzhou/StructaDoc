using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StructaDoc.Adapters.Persistence.Entities;
using StructaDoc.Application.Authentication;
using StructaDoc.Application.Canonical;
using StructaDoc.Application.ParseRuns;
using StructaDoc.Application.Storage;
using StructaDoc.Domain.Resources;

namespace StructaDoc.Adapters.Persistence.ParseRuns;

public sealed class EfCoreResultReadService(
    StructaDocDbContext dbContext,
    IFileStorage fileStorage,
    ILogger<EfCoreResultReadService> logger) : IResultReadService
{
    public async Task<IReadOnlyList<RunRecord>> ListForDocumentAsync(
        Guid documentId,
        ResourceAccessContext access,
        CancellationToken cancellationToken = default)
    {
        if (!await CanReadDocumentAsync(documentId, access, cancellationToken)) return [];
        // Narrowed and ordered on the entity rather than on the projection. A database cannot filter
        // by a property of a record it never constructs, so the same conditions placed after the
        // Select below fail to translate and the endpoint answers 500.
        return await QueryRuns(forDocumentId: documentId).ToListAsync(cancellationToken);
    }

    public async Task<RunRecord?> GetAsync(
        Guid parseRunId,
        ResourceAccessContext access,
        CancellationToken cancellationToken = default)
    {
        return await QueryRuns(parseRunId, access: access).SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PageRecord>?> ListPagesAsync(
        Guid parseRunId,
        ResourceAccessContext access,
        CancellationToken cancellationToken = default)
    {
        var readable = ReadableRuns(access);
        var rows = await dbContext.ParsePages.AsNoTracking().Where(
            page => page.ParseRunId == parseRunId && readable.Any(run => run.Id == page.ParseRunId)).OrderBy(page => page.Number)
            .Select(
                page => new PageRecord(
                    page.Number,
                    page.Width,
                    page.Height,
                    page.Unit,
                    page.Label,
                    page.LabelSource)).ToListAsync(cancellationToken);
        return rows.Count > 0 || await CanReadRunAsync(parseRunId, access, cancellationToken) ? rows : null;
    }

    public async Task<BlockPage?> ListBlocksAsync(
        Guid parseRunId,
        ResourceAccessContext access,
        int limit,
        int? afterSequence = null,
        int? pageNumber = null,
        CancellationToken cancellationToken = default)
    {
        var readable = ReadableRuns(access);
        var query = dbContext.ParseBlocks.AsNoTracking().Where(block =>
            block.ParseRunId == parseRunId && readable.Any(run => run.Id == block.ParseRunId));
        if (afterSequence.HasValue) query = query.Where(block => block.Sequence > afterSequence.Value);
        if (pageNumber.HasValue) query = query.Where(block => block.PageNumber == pageNumber.Value);
        var rows = await query.OrderBy(block => block.Sequence).Take(limit + 1).Select(block => new BlockRecord(
            block.Id, block.Sequence, block.PageNumber, block.Type, block.Subtype, block.Content, block.ContentFormat,
            block.BoundingBoxX0.HasValue && block.BoundingBoxY0.HasValue && block.BoundingBoxX1.HasValue && block.BoundingBoxY1.HasValue
                ? new BoundingBoxRecord(
                    block.BoundingBoxX0.Value,
                    block.BoundingBoxY0.Value,
                    block.BoundingBoxX1.Value,
                    block.BoundingBoxY1.Value)
                : null,
            block.Confidence, block.AssetId, block.Caption, block.Footnote)).ToListAsync(cancellationToken);
        if (rows.Count == 0 && !await CanReadRunAsync(parseRunId, access, cancellationToken)) return null;
        var hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        return new BlockPage(rows, hasMore ? rows[^1].Sequence : null);
    }

    public async Task<IReadOnlyList<AssetRecord>?> ListAssetsAsync(
        Guid parseRunId,
        ResourceAccessContext access,
        CancellationToken cancellationToken = default)
    {
        var readable = ReadableRuns(access);
        var rows = await dbContext.ParseAssets.AsNoTracking().Where(
            asset => asset.ParseRunId == parseRunId && readable.Any(run => run.Id == asset.ParseRunId)).OrderBy(asset => asset.Name)
            .Select(
                asset => new AssetRecord(
                    asset.Id,
                    asset.Name,
                    asset.MediaType,
                    asset.SizeBytes,
                    asset.Sha256,
                    asset.Width,
                    asset.Height)).ToListAsync(cancellationToken);
        return rows.Count > 0 || await CanReadRunAsync(parseRunId, access, cancellationToken) ? rows : null;
    }

    public async Task<IReadOnlyList<ExportAssetRecord>?> ListAssetsForExportAsync(
        Guid parseRunId,
        ResourceAccessContext access,
        CancellationToken cancellationToken = default)
    {
        var readable = ReadableRuns(access);
        var rows = await dbContext.ParseAssets.AsNoTracking().Where(
            asset => asset.ParseRunId == parseRunId && readable.Any(run => run.Id == asset.ParseRunId)).OrderBy(asset => asset.Name)
            .Select(
                asset => new ExportAssetRecord(
                    asset.ParseRunId,
                    asset.Id,
                    asset.Name,
                    asset.MediaType,
                    asset.SizeBytes,
                    asset.Sha256,
                    asset.Width,
                    asset.Height,
                    asset.StorageRef)).ToListAsync(cancellationToken);
        return rows.Count > 0 || await CanReadRunAsync(parseRunId, access, cancellationToken) ? rows : null;
    }

    public async Task<IReadOnlyList<ArtifactRecord>?> ListArtifactsAsync(
        Guid parseRunId,
        ResourceAccessContext access,
        CancellationToken cancellationToken = default)
    {
        var readable = ReadableRuns(access);
        var rows = await dbContext.ParseArtifacts.AsNoTracking()
            .Where(artifact => artifact.ParseRunId == parseRunId && readable.Any(run => run.Id == artifact.ParseRunId))
            .OrderBy(artifact => artifact.Type)
            .ThenBy(artifact => artifact.Name)
            .Select(
                artifact => new ArtifactRecord(
                    artifact.Id,
                    artifact.Type,
                    artifact.Name,
                    artifact.MediaType,
                    artifact.SizeBytes,
                    artifact.Sha256,
                    artifact.CreatedAtUtc)).ToListAsync(cancellationToken);
        return rows.Count > 0 || await CanReadRunAsync(parseRunId, access, cancellationToken) ? rows : null;
    }

    public async Task<ResultContent?> OpenAssetAsync(
        Guid parseRunId,
        Guid assetId,
        ResourceAccessContext access,
        CancellationToken cancellationToken = default)
    {
        var readable = ReadableRuns(access);
        var item = await dbContext.ParseAssets.AsNoTracking().Where(
            asset => asset.ParseRunId == parseRunId
                && readable.Any(run => run.Id == asset.ParseRunId)
                && asset.Id == assetId)
            .Select(
                asset => new StoredResult(
                    asset.Name,
                    asset.MediaType,
                    asset.SizeBytes,
                    asset.Sha256,
                    asset.StorageRef)).SingleOrDefaultAsync(cancellationToken);
        return await OpenAsync(item, parseRunId, cancellationToken);
    }

    public Task<ResultContent?> OpenExportAssetAsync(
        Guid parseRunId,
        ExportAssetRecord asset,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (asset.ParseRunId != parseRunId)
        {
            throw new ArgumentException("The export Asset does not belong to the requested Parse Run.", nameof(asset));
        }

        return OpenAsync(
            new StoredResult(asset.Name, asset.MediaType, asset.SizeBytes, asset.Sha256, asset.StorageRef),
            parseRunId,
            cancellationToken);
    }

    public async Task<ResultContent?> OpenArtifactAsync(
        Guid parseRunId,
        Guid artifactId,
        ResourceAccessContext access,
        CancellationToken cancellationToken = default)
    {
        var readable = ReadableRuns(access);
        var item = await dbContext.ParseArtifacts.AsNoTracking().Where(
            artifact => artifact.ParseRunId == parseRunId
                && readable.Any(run => run.Id == artifact.ParseRunId)
                && artifact.Id == artifactId)
            .Select(
                artifact => new StoredResult(
                    artifact.Name,
                    artifact.MediaType,
                    artifact.SizeBytes,
                    artifact.Sha256,
                    artifact.StorageRef)).SingleOrDefaultAsync(cancellationToken);
        return await OpenAsync(item, parseRunId, cancellationToken);
    }

    public async Task<ResultContent?> OpenMarkdownAsync(
        Guid parseRunId,
        ResourceAccessContext access,
        CancellationToken cancellationToken = default)
    {
        var readable = ReadableRuns(access);
        var item = await dbContext.ParseArtifacts.AsNoTracking().Where(
            artifact => artifact.ParseRunId == parseRunId
                && readable.Any(run => run.Id == artifact.ParseRunId)
                && artifact.Type == ArtifactTypes.Markdown)
            .OrderBy(artifact => artifact.Name).Select(
                artifact => new StoredResult(
                    artifact.Name,
                    artifact.MediaType,
                    artifact.SizeBytes,
                    artifact.Sha256,
                    artifact.StorageRef)).FirstOrDefaultAsync(cancellationToken);
        return await OpenAsync(item, parseRunId, cancellationToken);
    }

    private async Task<ResultContent?> OpenAsync(
        StoredResult? item,
        Guid parseRunId,
        CancellationToken cancellationToken)
    {
        if (item is null) return null;
        try
        {
            return new ResultContent(
                await fileStorage.OpenReadAsync(item.StorageRef, cancellationToken),
                item.Name,
                item.MediaType,
                item.SizeBytes,
                item.Sha256);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            logger.LogError(exception, "Stored result for Parse Run {ParseRunId} is missing.", parseRunId);
            throw new ResultContentUnavailableException(parseRunId, exception);
        }
    }

    // A nonempty list already proves access. Only an empty result needs a second
    // query to distinguish a readable run with no matching rows from a 404.
    private Task<bool> CanReadRunAsync(
        Guid parseRunId,
        ResourceAccessContext access,
        CancellationToken cancellationToken) =>
        ReadableRuns(access).AnyAsync(run => run.Id == parseRunId, cancellationToken);

    // Compose access and storage reference selection into the same database statement.
    private IQueryable<ParseRunEntity> ReadableRuns(ResourceAccessContext access) =>
        ApplyAccess(
            dbContext.ParseRuns.AsNoTracking().Where(run => run.LifecycleState == ResourceLifecycleStates.Active),
            access);

    private Task<bool> CanReadDocumentAsync(
        Guid documentId,
        ResourceAccessContext access,
        CancellationToken cancellationToken) =>
        ApplyDocumentAccess(
            dbContext.Documents.AsNoTracking().Where(
                document => document.Id == documentId && document.LifecycleState == ResourceLifecycleStates.Active),
            access)
            .AnyAsync(cancellationToken);

    private IQueryable<ParseRunEntity> ApplyAccess(IQueryable<ParseRunEntity> query, ResourceAccessContext access) =>
        access.IsAdministrator ? query : access.HasPrincipalIdentity
            ? ApplyPrincipalAccess(
                query,
                DocumentOwnerIdentity.From(access))
            : query.Where(_ => false);

    private IQueryable<DocumentEntity> ApplyDocumentAccess(
        IQueryable<DocumentEntity> query,
        ResourceAccessContext access) =>
        access.IsAdministrator ? query : access.HasPrincipalIdentity
            ? ApplyPrincipalDocumentAccess(
                query,
                DocumentOwnerIdentity.From(access))
            : query.Where(_ => false);

    private static IQueryable<ParseRunEntity> ApplyPrincipalAccess(
        IQueryable<ParseRunEntity> query,
        DocumentOwnerIdentity owner) => query.Where(run =>
            run.Document.OwnerIssuer == owner.Issuer
            && run.Document.OwnerSubject == owner.Subject
            || run.Document.AccessGrants.Any(grant =>
                grant.PrincipalIssuer == owner.Issuer
                && grant.PrincipalSubject == owner.Subject
                && (grant.Permissions & (int)DocumentPermissions.Read) != 0));

    private static IQueryable<DocumentEntity> ApplyPrincipalDocumentAccess(
        IQueryable<DocumentEntity> query,
        DocumentOwnerIdentity owner) => query.Where(document =>
            document.OwnerIssuer == owner.Issuer
            && document.OwnerSubject == owner.Subject
            || document.AccessGrants.Any(grant =>
                grant.PrincipalIssuer == owner.Issuer
                && grant.PrincipalSubject == owner.Subject
                && (grant.Permissions & (int)DocumentPermissions.Read) != 0));

    private IQueryable<RunRecord> QueryRuns(Guid? id = null, Guid? forDocumentId = null, ResourceAccessContext? access = null)
    {
        var query = dbContext.ParseRuns.AsNoTracking().Where(
            run => run.LifecycleState == ResourceLifecycleStates.Active);
        if (access is not null) query = ApplyAccess(query, access);
        if (id.HasValue) query = query.Where(run => run.Id == id.Value);
        // Newest first, then by ID: two Parse Runs created in the same tick would otherwise come back
        // in whatever order the database chose that time.
        if (forDocumentId.HasValue)
            query = query.Where(
                run => run.DocumentId == forDocumentId.Value)
                    .OrderByDescending(run => run.CreatedAtUtc)
                    .ThenByDescending(run => run.Id);
        return query.Select(
            run => new RunRecord(
                run.Id,
                run.DocumentId,
                run.Status,
                run.Stage,
                run.ProviderType,
                run.ProviderConfigId,
                run.ProviderConfigVersion,
                run.OptionsJson,
                run.SourceMediaType,
                run.SubmittedMediaType,
                run.AttemptCount,
                run.MaxAttempts,
                run.NextAttemptAtUtc,
                run.ErrorCode,
                run.ErrorMessage,
                run.CreatedAtUtc,
                run.StartedAtUtc,
                run.CompletedAtUtc));
    }

    private sealed record StoredResult(string Name, string MediaType, long SizeBytes, string Sha256, string StorageRef);
}

public sealed class ResultContentUnavailableException(Guid parseRunId, Exception innerException)
    : IOException($"Stored result content for Parse Run '{parseRunId:D}' is unavailable.", innerException);
