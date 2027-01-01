using Microsoft.AspNetCore.Mvc;
using StructaDoc.Contracts.Orientation;
using StructaDoc.Host.Authentication;

namespace StructaDoc.Host.Orientation;

internal static class OrientationEndpoints
{
    public static void AddImageOrientation(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection("Orientation").Get<OrientationOptions>() ?? new();
        options.Validate();
        services.AddSingleton(options);
        services.AddSingleton<OrientationService>();
        services.AddSingleton<OrientationDetector>();
        services.AddSingleton<OrientationStorage>();
        services.AddHttpClient(OrientationStorage.Client)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ActivityHeadersPropagator = null
            });
    }

    public static void MapImageOrientation(this IEndpointRouteBuilder endpoints)
    {
        var route = endpoints.MapPost("/api/v1/image/orient", HandleAsync)
            .WithName("OrientImage")
            .WithSummary("Detect or correct one caller-owned JPEG or PNG through signed S3 requests.")
            .WithDescription("Use detect, auto or rotate. Positive degrees are clockwise after EXIF. Only rotated writes a new object.")
            .RequireAuthorization(AuthorizationPolicies.ImageOrient)
            .WithMetadata(new RequestSizeLimitAttribute(32 * 1024))
            .Produces<OrientImageResponse>();
        foreach (int status in new[] { 400, 401, 403, 409, 413, 415, 429, 500, 502, 503, 504 })
        {
            route.ProducesProblem(status);
        }
    }

    private static async Task<IResult> HandleAsync(
        OrientImageRequest request, OrientationOptions options, OrientationService service,
        HttpResponse response, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        try
        {
            return Results.Ok(await service.ProcessAsync(request, deadline.Token));
        }
        catch (OrientationFailure ex)
        {
            if (ex.Status == 429) response.Headers.RetryAfter = "2";
            return Results.Problem(statusCode: ex.Status, title: ex.Message);
        }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Results.Problem(statusCode: 504, title: "orientation-timeout");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return Results.Problem(statusCode: 502, title: "orientation-transfer-failed");
        }
        catch (Exception)
        {
            // Exception details may contain signed URLs or third-party decoder diagnostics.
            return Results.Problem(statusCode: 500, title: "orientation-processing-failed");
        }
    }
}
