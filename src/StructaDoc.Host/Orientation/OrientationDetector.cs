using System.Buffers;
using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using SkiaSharp;

namespace StructaDoc.Host.Orientation;

internal readonly record struct Estimate(int? Degrees, float? Confidence, int? Votes);

internal sealed class OrientationDetector : IDisposable
{
    private const int side = 224, area = side * side, len = 8 * 3 * area;
    private readonly Lazy<InferenceSession> session = new(Load);

    private static InferenceSession Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Orientation", "Assets", "orientation.onnx");
        var bytes = File.ReadAllBytes(path);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) !=
            "af9a0a4f317ff0709ce752067807f819cb15d883f8ecad89f28df1c6ee2d9c92")
        {
            throw new InvalidDataException("Invalid orientation model.");
        }
        using var options = new Microsoft.ML.OnnxRuntime.SessionOptions
        {
            IntraOpNumThreads = 1,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
        return new InferenceSession(bytes, options);
    }

    public Estimate Detect(PagePixels page, CancellationToken token)
    {
        using var decoded = page.Decode(preview: true);
        if (Math.Min(page.Width, page.Height) < 40) return new(null, 0, 0);
        using var oriented = page.Origin == 1 ? null : PagePixels.Transform(decoded, page.Origin);
        var bm = oriented ?? decoded;
        // Two central crops with four rotations each, normalized in NCHW order.
        var x = ArrayPool<float>.Shared.Rent(len);
        try
        {
            double contrast = 0;
            for (int f = 0; f < 2; f++)
            {
                int w = bm.Width, h = bm.Height;
                int size = 2 * (int)Math.Round(Math.Min(w, h) * (f == 0 ? .875 : .625) / 2);
                int left = (w - size) / 2, top = (h - size) / 2;

                using var rgb = new SKBitmap(new SKImageInfo(side, side, SKColorType.Rgba8888, SKAlphaType.Opaque));
                using (var canvas = new SKCanvas(rgb))
                {
                    canvas.Translate(112, 112);
                    canvas.Clear(SKColors.White);
                    using var img = SKImage.FromBitmap(bm);
                    canvas.DrawImage(img, new SKRect(left, top, left + size, top + size), new SKRect(-112, -112, 112, 112), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                }
                float[] means = { .485f, .456f, .406f }, sd = { .229f, .224f, .225f };
                var p = rgb.GetPixelSpan();
                double sumstd = 0;
                for (int ch = 0; ch < 3; ch++)
                {
                    double sum = 0, ss = 0;
                    int offset = (f * 12 + ch) * area;
                    for (int idx = 0; idx < area; idx++)
                    {
                        int j = idx / side;
                        int k = idx % side;
                        int v = p[4 * idx + ch];
                        sum += v;
                        ss += v * v;
                        float z = (v / 255f - means[ch]) / sd[ch];
                        x[offset + idx] = z;
                        x[offset + 3 * area + (223 - k) * side + j] = z;
                        x[offset + 6 * area + area - 1 - idx] = z;
                        x[offset + 9 * area + k * side + 223 - j] = z;
                    }
                    sumstd += Math.Sqrt(Math.Max(0, ss / area - Math.Pow(sum / area, 2)));
                }
                contrast = Math.Max(contrast, sumstd / 3);
            }
            if (contrast < 4) return new(null, 0, 0);
            token.ThrowIfCancellationRequested();
            using var runOptions = new RunOptions();
            using var cancellation = token.Register(() => runOptions.Terminate = true);
            var model = session.Value;
            using var value = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance,
                x.AsMemory(0, len), new long[] { 8, 3, 224, 224 });
            using var results = model.Run(runOptions, ["x"], [value], model.OutputNames);
            return Vote(results[0].GetTensorDataAsSpan<float>());
        }
        finally { ArrayPool<float>.Shared.Return(x); }
    }
    // Undo the counterclockwise input turns in class space before combining views.
    internal static Estimate Vote(ReadOnlySpan<float> y)
    {
        if (y.Length != 32 || y.ToArray().Any(v => !float.IsFinite(v) || v < 0 || v > 1.00001f)) throw new InvalidDataException();

        float[] sums = new float[4];
        int[] votes = new int[4];
        for (int j = 0; j < 8; j++)
        {
            int best = 0;
            for (int k = 0; k < 4; k++)
            {
                sums[(k + j) % 4] += y[4 * j + k] / 8;
                if (y[4 * j + k] > y[4 * j + best]) best = k;
            }
            votes[(best + j) % 4]++;
        }
        int b = Array.IndexOf(sums, sums.Max());
        bool accepted = votes[b] >= 6 && sums[b] >= .60f && sums[b] - sums.OrderDescending().Skip(1).First() >= .30f;
        return new(accepted ? (360 - 90 * b) % 360 : null, sums[b], votes[b]);
    }
    public void Dispose()
    {
        if (session.IsValueCreated) session.Value.Dispose();
    }
}
