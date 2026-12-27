using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StructaDoc.Adapters.Persistence;
using StructaDoc.Adapters.Persistence.Entities;
using StructaDoc.Adapters.Resources;
using StructaDoc.Application.Authentication;
using StructaDoc.Application.Documents;
using StructaDoc.Application.Storage;

namespace StructaDoc.Adapters.Documents;

public sealed class EfCoreDocumentIngestionService(
    StructaDocDbContext dbContext,
    IFileStorage fileStorage,
    IDocumentTypeDetector documentTypeDetector,
    DocumentUploadLimits uploadLimits,
    TimeProvider timeProvider,
    ILogger<EfCoreDocumentIngestionService> logger) : IDocumentIngestionService
{
    public async Task<IngestedDocument> IngestAsync(
        DocumentIngestionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Content);

        var originalFileName = NormalizeFileName(request.OriginalFileName);
        var documentId = Guid.NewGuid();
        var storageRef = $"documents/{documentId:N}/original";
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var caller = LifecycleIdentity.Hash(request.Owner?.Issuer, request.Owner?.Subject);
        var receipt = new LifecycleRecord
        {
            Id = LifecycleIdentity.Upload(caller, request.UploadKey ?? Guid.NewGuid()),
            State = "writing",
            TargetId = documentId,
            Scope = LifecycleIdentity.Store(fileStorage) ?? "",
            StorageRef = storageRef,
            CreatedUtc = now,
            UpdatedUtc = now
        };
        if (request.UploadKey.HasValue)
        {
            var existing = await dbContext.Lifecycle.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == receipt.Id, cancellationToken);
            if (existing != null)
            {
                if (existing.State != "attached" || existing.Scope != receipt.Scope || request.Owner == null)
                    throw new UploadConflictException();
                var previous = await dbContext.Documents.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == existing.TargetId, cancellationToken);
                if (previous == null || previous.LifecycleState != "active"
                    || previous.OriginalFileName != originalFileName
                    || previous.OwnerIssuer?.SequenceEqual(request.Owner.EncodeIssuer()) != true
                    || previous.OwnerSubject?.SequenceEqual(request.Owner.EncodeSubject()) != true
                    || previous.Sha256 != Convert.ToHexStringLower(
                        await SHA256.HashDataAsync(request.Content, cancellationToken)))
                    throw new UploadConflictException();
                return new(previous.Id, previous.OriginalFileName, previous.MediaType,
                    previous.Extension, previous.SizeBytes, previous.Sha256, previous.CreatedAtUtc);
            }
        }

        // Reserve the immutable key before writing bytes. Publishing the document and
        // completing its reservation share one transaction and a compare-and-swap token.
        dbContext.Lifecycle.Add(receipt);
        try { await dbContext.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException) when (request.UploadKey.HasValue)
        {
            if (await dbContext.Lifecycle.AsNoTracking().AnyAsync(x => x.Id == receipt.Id, cancellationToken))
                throw new UploadConflictException();
            throw;
        }
        StoredFile? storedFile = null;
        var committing = false;

        try
        {
            // The size limit is read per ingestion from the running holder rather than the startup
            // options snapshot, which is what lets an administrator change it without a restart.
            // This write is the authoritative rejection: nothing before it decides what "too
            // large" means for the document itself.
            storedFile = await fileStorage.WriteAsync(
                storageRef,
                request.Content,
                uploadLimits.MaxUploadBytes,
                cancellationToken);

            receipt.Digest = storedFile.Sha256;
            await dbContext.SaveChangesAsync(cancellationToken);

            var detectedType = await DetectStoredTypeAsync(
                storedFile,
                originalFileName,
                cancellationToken) ?? throw new UnsupportedDocumentTypeException();
            var createdAtUtc = timeProvider.GetUtcNow().UtcDateTime;
            var entity = new DocumentEntity
            {
                Id = documentId,
                OriginalFileName = originalFileName,
                MediaType = detectedType.MediaType,
                Extension = detectedType.Extension,
                SizeBytes = storedFile.SizeBytes,
                Sha256 = storedFile.Sha256,
                StorageRef = storedFile.StorageRef,
                CreatedByIssuer = request.CreatedBy?.EncodeIssuer(),
                CreatedBySubject = request.CreatedBy?.EncodeSubject(),
                OwnerIssuer = request.Owner?.EncodeIssuer(),
                OwnerSubject = request.Owner?.EncodeSubject(),
                CreatedAtUtc = createdAtUtc,
            };

            if (request.Owner is not null
                && !PrincipalIdentity.IsValid(request.Owner.Issuer, request.Owner.Subject))
            {
                throw new ArgumentException(
                    "Document owner is neither an OIDC issuer and subject pair nor an API client.");
            }

            receipt.State = "attached";
            receipt.Version = Guid.NewGuid();
            receipt.UpdatedUtc = createdAtUtc;
            dbContext.Documents.Add(entity);
            committing = true;
            await dbContext.SaveChangesAsync(cancellationToken);

            return new IngestedDocument(
                entity.Id,
                entity.OriginalFileName,
                entity.MediaType,
                entity.Extension,
                entity.SizeBytes,
                entity.Sha256,
                entity.CreatedAtUtc);
        }
        catch
        {
            // A lost commit acknowledgement can mean the original is already live.
            // Leave an ambiguous write to the fenced reservation check.
            if (!committing && storedFile is not null)
            {
                await DeleteAfterFailureAsync(storedFile.StorageRef);
            }

            throw;
        }
    }

    private async Task<DetectedDocumentType?> DetectStoredTypeAsync(
        StoredFile stored,
        string fileName,
        CancellationToken cancellationToken)
    {
        await using var source = await fileStorage.OpenReadAsync(stored.StorageRef, cancellationToken);
        if (source.CanSeek)
        {
            return await documentTypeDetector.DetectAsync(source, fileName, cancellationToken);
        }

        // S3 returns a forward-only stream. Office detection needs random access to the ZIP
        // directory. Bound staging by the size accepted on upload, including on a corrupt read.
        await using var staging = new FileStream(
            Path.Combine(Path.GetTempPath(), $"structadoc-detect-{Guid.NewGuid():N}.tmp"),
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            65536,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long remaining = stored.SizeBytes;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) != 0)
        {
            if (read > remaining)
            {
                throw new InvalidDataException("Stored document exceeds its upload size.");
            }

            remaining -= read;
            digest.AppendData(buffer, 0, read);
            await staging.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        if (remaining != 0 || !Convert.ToHexString(digest.GetHashAndReset())
            .Equals(stored.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Stored document differs from the uploaded content.");
        }

        staging.Position = 0;
        return await documentTypeDetector.DetectAsync(staging, fileName, cancellationToken);
    }

    private async Task DeleteAfterFailureAsync(string storageRef)
    {
        try
        {
            await fileStorage.DeleteIfExistsAsync(storageRef, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Failed to delete stored object {StorageRef} after Document ingestion failed.",
                storageRef);
        }
    }

    private static string NormalizeFileName(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        var normalizedPath = fileName.Replace('\\', '/');
        var normalizedFileName = normalizedPath[(normalizedPath.LastIndexOf('/') + 1)..].Trim();

        if (normalizedFileName.Length is 0 or > 255)
        {
            throw new ArgumentException(
                "Original file name must contain between 1 and 255 characters.",
                nameof(fileName));
        }

        if (normalizedFileName.Any(char.IsControl))
        {
            throw new ArgumentException("Original file name contains control characters.", nameof(fileName));
        }

        return normalizedFileName;
    }

}
