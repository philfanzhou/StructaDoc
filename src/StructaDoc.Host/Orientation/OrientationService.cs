using System.Security.Cryptography;
using System.Threading.RateLimiting;
using StructaDoc.Contracts.Orientation;

namespace StructaDoc.Host.Orientation;

internal sealed class OrientationService(
    OrientationOptions options, OrientationStorage storage, OrientationDetector detector) : IDisposable
{
    private readonly ConcurrencyLimiter admission = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = options.MaxConcurrent,
        QueueLimit = options.QueueLimit,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    });
    private readonly SemaphoreSlim rotations = new(options.MaxRotations, options.MaxRotations);

    internal async Task<OrientImageResponse> ProcessAsync(OrientImageRequest request, CancellationToken token)
    {
        if (!options.Enabled) throw new OrientationFailure(503, "orientation-disabled");
        if (request.Mode is not ("detect" or "auto" or "rotate") ||
            (request.Mode == "rotate" ? request.Degrees is not (90 or 180 or 270) : request.Degrees != null) ||
            (request.Mode == "detect") != (request.DestinationUrl is null) ||
            request.SourceSha256 is not { Length: 64 } || !request.SourceSha256.All(char.IsAsciiHexDigit))
        {
            throw OrientationFailure.InvalidRequest();
        }
        var source = storage.Validate(request.SourceUrl);
        var destination = request.DestinationUrl is null ? null : storage.Validate(request.DestinationUrl);
        if (destination != null && Uri.UnescapeDataString(source.AbsolutePath) == Uri.UnescapeDataString(destination.AbsolutePath))
        {
            throw OrientationFailure.InvalidRequest();
        }

        using var lease = await admission.AcquireAsync(1, token);
        if (!lease.IsAcquired) throw new OrientationFailure(429, "orientation-busy");
        var raw = await storage.ReadAsync(source, token);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(raw)), request.SourceSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new OrientationFailure(409, "orientation-source-changed");
        }

        using var page = PagePixels.Open(raw);
        var estimate = request.Mode == "rotate"
            ? new Estimate(request.Degrees, null, null)
            : detector.Detect(page, token);
        var response = new OrientImageResponse(
            estimate.Degrees switch { null => "uncertain", 0 => "upright", _ => "rotate" },
            estimate.Degrees, estimate.Confidence, estimate.Votes, page.Width, page.Height, null);
        token.ThrowIfCancellationRequested();
        if (destination is null || estimate.Degrees is not > 0) return response;

        await rotations.WaitAsync(token);
        try
        {
            int degrees = estimate.Degrees.Value;
            var (bytes, encoding) = await PageEncoder.RotateAsync(page, raw, degrees, token);
            if (bytes.Length > OrientationStorage.MaxBytes) throw OrientationFailure.TooLarge();
            using var check = PagePixels.Open(bytes);
            if (check.Origin != 1 || check.Jpeg != page.Jpeg ||
                check.Width != (degrees == 180 ? page.Width : page.Height) ||
                check.Height != (degrees == 180 ? page.Height : page.Width))
            {
                throw new OrientationFailure(500, "orientation-output-invalid");
            }
            token.ThrowIfCancellationRequested();
            await storage.WriteAsync(destination, bytes, page.MediaType, token);
            return response with
            {
                Decision = "rotated",
                Output = new OrientationOutput(page.MediaType, check.Width, check.Height, bytes.Length,
                    Convert.ToHexStringLower(SHA256.HashData(bytes)), encoding)
            };
        }
        finally
        {
            rotations.Release();
        }
    }

    public void Dispose()
    {
        rotations.Dispose();
        admission.Dispose();
    }
}
