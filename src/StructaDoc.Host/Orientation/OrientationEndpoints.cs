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
        var route = endpoints.MapPost("/api/v2/image/orient", HandleAsync)
            .WithName("OrientImage")
            .WithSummary("Normalize and orient one caller-owned image through signed S3 GET.")
            .WithDescription("Use detect, auto or rotate. Positive degrees are clockwise after EXIF. Changed images return binary with base64 JSON metadata in Orientation-Result.")
            .RequireAuthorization(AuthorizationPolicies.ImageOrient)
            .WithMetadata(new RequestSizeLimitAttribute(32 * 1024))
            .Produces<OrientImageResponse>()
            .Produces(200, typeof(byte[]), "image/jpeg", "image/png");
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
            await service.ProcessAsync(request, response, deadline.Token);
            return Results.Empty;
        }
        catch (Exception) when (response.HasStarted)
        {
            response.HttpContext.Abort();
            return Results.Empty;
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
        catch (Exception ex) when (ex is HttpRequestException)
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
