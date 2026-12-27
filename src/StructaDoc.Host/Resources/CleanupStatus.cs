using Microsoft.EntityFrameworkCore;
using StructaDoc.Adapters.Persistence;
using StructaDoc.Adapters.Resources;
using StructaDoc.Application.Authentication;
using StructaDoc.Application.Storage;
using StructaDoc.Domain.Resources;
using StructaDoc.Host.Authentication;

namespace StructaDoc.Host.Resources;

public sealed record UploadReceipt(string Status, Guid? DocumentId);
public sealed record CleanupReceipt(Guid CleanupJobId, string Status, int Attempts);

internal static class CleanupStatus
{
    public static IEndpointRouteBuilder MapCleanupStatus(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/uploads/{key:guid}", UploadAsync).WithName("GetUploadReceipt")
            .WithTags("Documents").Produces<UploadReceipt>().ProducesProblem(404)
            .RequireAuthorization(AuthorizationPolicies.DocumentsWrite);
        endpoints.MapGet("/api/v1/documents/{id:guid}/cleanup", DocumentAsync).WithName("GetDocumentCleanup")
            .RequiresDocumentPermission(DocumentPermissions.Delete)
            .Produces<CleanupReceipt>().ProducesProblem(404)
            .RequireAuthorization(AuthorizationPolicies.DocumentsWrite);
        endpoints.MapGet("/api/v1/parse-runs/{id:guid}/cleanup", RunAsync).WithName("GetParseRunCleanup")
            .RequiresDocumentPermission(DocumentPermissions.Delete)
            .Produces<CleanupReceipt>().ProducesProblem(404)
            .RequireAuthorization(AuthorizationPolicies.ParsesWrite);
        endpoints.MapGet("/api/v1/documents/{id:guid}/submissions/{key:guid}", SubmissionAsync)
            .WithName("GetSubmissionReceipt")
            .RequiresDocumentPermission(DocumentPermissions.Parse)
            .Produces<SubmissionReceipt>().ProducesProblem(404)
            .RequireAuthorization(AuthorizationPolicies.ParsesWrite);
        endpoints.MapGet("/api/v1/admin/cleanup", SummaryAsync).WithName("GetCleanupSummary")
            .RequireAuthorization(AuthorizationPolicies.Administrator);
        return endpoints;
    }

    public sealed record SubmissionReceipt(Guid ParseRunId);

    internal static IQueryable<StructaDoc.Adapters.Persistence.Entities.ParseRunEntity> ExclusiveRuns(
        StructaDocDbContext db, ResourceAccessContext access)
    {
        if (access.Issuer != PrincipalIdentity.ApiClientIssuer || !access.HasPrincipalIdentity)
            return db.ParseRuns.Where(x => false);
        var actor = CanonicalActor.Create(access.Issuer!, access.Subject!);
        var issuer = actor.EncodeIssuer();
        var subject = actor.EncodeSubject();
        return db.ParseRuns.Where(r => r.Document.OwnerIssuer == issuer && r.Document.OwnerSubject == subject
            && r.CreatedByIssuer == issuer && r.CreatedBySubject == subject && !r.Document.AccessGrants.Any());
    }

    private static async Task<IResult> SubmissionAsync(Guid id, Guid key, HttpContext http,
        StructaDocDbContext db, CancellationToken ct)
    {
        var value = key.ToString("N");
        var run = await ExclusiveRuns(db, ResourceAccessContextFactory.Create(http.User))
            .Where(r => r.DocumentId == id && r.IdempotencyKey == value)
            .Select(r => new SubmissionReceipt(r.Id)).SingleOrDefaultAsync(ct);
        return run == null ? Results.NotFound() : Results.Ok(run);
    }

    private static async Task<IResult> UploadAsync(Guid key, HttpContext http, StructaDocDbContext db,
        IFileStorage storage, CancellationToken ct)
    {
        var access = ResourceAccessContextFactory.Create(http.User);
        if (access.Issuer != PrincipalIdentity.ApiClientIssuer || LifecycleIdentity.Caller(access) is not { } owner)
            return Results.NotFound();
        var id = LifecycleIdentity.Upload(owner, key);
        var scope = LifecycleIdentity.Store(storage);
        var row = await db.Lifecycle.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.Scope == scope, ct);
        if (row == null) return Results.NotFound();
        return Results.Ok(new UploadReceipt(row.State, row.State == "attached" ? row.TargetId : null));
    }

    private static Task<IResult> DocumentAsync(Guid id, HttpContext http, StructaDocDbContext db, CancellationToken ct) =>
        ReceiptAsync(id, CleanupTargetTypes.Document, http, db, ct);

    private static Task<IResult> RunAsync(Guid id, HttpContext http, StructaDocDbContext db, CancellationToken ct) =>
        ReceiptAsync(id, CleanupTargetTypes.ParseRun, http, db, ct);

    private static async Task<IResult> ReceiptAsync(Guid id, string type, HttpContext http,
        StructaDocDbContext db, CancellationToken ct)
    {
        var access = ResourceAccessContextFactory.Create(http.User);
        var caller = LifecycleIdentity.Caller(access);
        var job = await db.CleanupJobs.AsNoTracking().Where(x => x.TargetType == type && x.TargetId == id
            && (access.IsAdministrator || (caller != null && x.RequestedBy == caller)))
            .Select(x => new CleanupReceipt(x.Id, x.Status, x.AttemptCount)).SingleOrDefaultAsync(ct);
        return job == null ? Results.NotFound() : Results.Ok(job);
    }

    private static async Task<IResult> SummaryAsync(StructaDocDbContext db, CancellationToken ct) =>
        Results.Ok(new
        {
            jobs = await db.CleanupJobs.GroupBy(x => x.Status)
                .Select(g => new { status = g.Key, count = g.Count(), oldest = g.Min(x => x.CreatedAtUtc) }).ToListAsync(ct),
            records = await db.Lifecycle.GroupBy(x => x.State)
                .Select(g => new { status = g.Key, count = g.Count(), oldest = g.Min(x => x.CreatedUtc) }).ToListAsync(ct),
            review = await db.Lifecycle.Where(x => x.State == "review" || x.State == "preserved")
                .OrderBy(x => x.CreatedUtc).Select(x => new { x.Id, x.TargetId, x.State, x.CreatedUtc }).Take(100).ToListAsync(ct)
        });
}
