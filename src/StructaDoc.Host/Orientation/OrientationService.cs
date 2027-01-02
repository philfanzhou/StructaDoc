using System.Security.Cryptography;
using System.Threading.RateLimiting;
using StructaDoc.Contracts.Orientation;

namespace StructaDoc.Host.Orientation;

internal sealed class OrientationService(
    OrientationOptions options, OrientationStorage storage, OrientationDetector detector, ILogger<OrientationService> logger) : IDisposable
{
    private readonly ConcurrencyLimiter admission = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = options.MaxConcurrent,
        QueueLimit = options.QueueLimit,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    });
    private readonly SemaphoreSlim rotations = new(options.MaxRotations, options.MaxRotations);

    internal async Task ProcessAsync(OrientImageRequest request, HttpResponse http, CancellationToken token)
    {
        if (!options.Enabled) throw new OrientationFailure(503, "orientation-disabled");
        if (request.AdditionalFields is { Count: > 0 } || request.Mode is not ("detect" or "auto" or "rotate") ||
            (request.Mode == "rotate" ? request.Degrees is not (90 or 180 or 270) : request.Degrees != null) ||
            request.SourceSha256 is not { Length: 64 } || !request.SourceSha256.All(char.IsAsciiHexDigit))
        {
            throw OrientationFailure.InvalidRequest();
        }
        var source = storage.Validate(request.SourceUrl);
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        using var lease = await admission.AcquireAsync(1, token);
        if (!lease.IsAcquired) throw new OrientationFailure(429, "orientation-busy");
        var queued = System.Diagnostics.Stopwatch.GetElapsedTime(start);
        var raw = await storage.ReadAsync(source, token);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(raw)), request.SourceSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new OrientationFailure(409, "orientation-source-changed");
        }

        bool unwrapped = JpegEnvelope.Unwrap(ref raw);
        // Serialize large decodes as well as transforms under the memory budget.
        bool locked = false;
        try
        {
            if (HeifImage.IsContainer(raw))
            {
                await rotations.WaitAsync(token);
                locked = true;
            }
            using var page = PagePixels.Open(raw);
            if (!locked && (unwrapped || page.NeedsNormalization))
            {
                await rotations.WaitAsync(token);
                locked = true;
            }
            if (unwrapped)
            {
                using var verified = page.Decode(preview: false);
            }
            var estimate = request.Mode == "rotate"
                ? new Estimate(request.Degrees, null, null)
                : detector.Detect(page, token);
            var response = new OrientImageResponse(
                estimate.Degrees switch { null => "uncertain", 0 => "upright", _ => "rotate" },
                estimate.Degrees, estimate.Confidence, estimate.Votes, page.Width, page.Height, null);
            token.ThrowIfCancellationRequested();
            http.Headers.CacheControl = "no-store";
            if (request.Mode == "detect" || (!unwrapped && !page.NeedsNormalization && estimate.Degrees is not > 0))
            {
                await http.WriteAsJsonAsync(response, token);
                return;
            }
            if (!locked)
            {
                await rotations.WaitAsync(token);
                locked = true;
            }
            int degrees = estimate.Degrees ?? 0;
            var (bytes, encoding) = unwrapped && !page.NeedsNormalization && page.Origin == 1 && degrees == 0
                ? (raw, "jpeg-original")
                : await PageEncoder.RotateAsync(page, raw, degrees, token);
            using var check = PagePixels.Open(bytes);
            if (check.Origin != 1 || check.NeedsNormalization || check.MediaType != page.MediaType)
                throw new OrientationFailure(500, "orientation-output-invalid");

            var result = response with
            {
                Decision = degrees == 0 ? response.Decision : "rotated",
                Standardized = unwrapped || page.NeedsNormalization || (long)check.Width * check.Height != (long)page.Width * page.Height,
                Output = new OrientationOutput(check.MediaType, check.Width, check.Height, bytes.Length,
                    Convert.ToHexStringLower(SHA256.HashData(bytes)), encoding)
            };
            token.ThrowIfCancellationRequested();
            http.ContentType = check.MediaType;
            http.ContentLength = bytes.Length;
            http.Headers["Orientation-Result"] = Convert.ToBase64String(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(result, System.Text.Json.JsonSerializerOptions.Web));
            await http.Body.WriteAsync(bytes, token);
        }
        finally
        {
            if (locked) rotations.Release();
            logger.LogInformation("Orientation {Mode} queued {QueueMs} ms, elapsed {ElapsedMs} ms, available {Available}, waiting {Waiting}",
                request.Mode, queued.TotalMilliseconds, System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                admission.GetStatistics()?.CurrentAvailablePermits, admission.GetStatistics()?.CurrentQueuedCount);
        }
    }

    public void Dispose()
    {
        rotations.Dispose();
        admission.Dispose();
    }
}
