using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using SkiaSharp;
using StructaDoc.Application.ParseRuns;

namespace StructaDoc.Host.ParseRuns;

/// <summary>Compare ink in the same normalized strip on the source page and the actual chart.</summary>
public static class ChartProof
{
    private static readonly SemaphoreSlim Slots = new(2);

    public static async Task<bool> ConfirmAsync(byte[] pdf, int page, byte[] image,
        BoundingBoxRecord text, BoundingBoxRecord chart, CancellationToken cancellationToken)
    {
        await Slots.WaitAsync(cancellationToken);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "pdftoppm.exe" : "/usr/bin/pdftoppm")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "-f", page.ToString(CultureInfo.InvariantCulture), "-singlefile",
                    "-scale-to", "2000", "-png", "-" }
            };
            // The renderer needs no application credentials or configuration.
            if (OperatingSystem.IsLinux()) start.Environment.Clear();
            using var process = Process.Start(start)!;
            try
            {
                var token = timeout.Token;
                var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
                var input = FeedAsync(process.StandardInput.BaseStream, pdf, token);
                using var output = new MemoryStream();
                var stream = process.StandardOutput.BaseStream;
                var buffer = new byte[65536];
                int read;
                while ((read = await stream.ReadAsync(buffer, token)) > 0)
                {
                    if (output.Length + read > 16 * 1024 * 1024) return false;
                    output.Write(buffer, 0, read);
                }
                await Task.WhenAll(input, errors, process.WaitForExitAsync(token));
                return process.ExitCode == 0 && Matches(output.ToArray(), image, text, chart);
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
        catch (Exception e) when (e is IOException or Win32Exception or InvalidOperationException or
            DllNotFoundException or TypeInitializationException or ArgumentException)
        { return false; }
        finally { Slots.Release(); }
    }

    private static async Task FeedAsync(Stream input, byte[] pdf, CancellationToken token)
    {
        await using (input) await input.WriteAsync(pdf, token);
    }

    public static bool Matches(byte[] page, byte[] image, BoundingBoxRecord text, BoundingBoxRecord chart)
    {
        if (!ReadingView.Candidate(text, chart)) return false;
        using var original = Decode(page);
        using var crop = Decode(image);
        if (original == null || crop == null) return false;
        double w = chart.X1 - chart.X0, h = chart.Y1 - chart.Y0;
        double sx = crop.Width / (w * original.Width), sy = crop.Height / (h * original.Height);
        if (Math.Abs(sx / sy - 1) > .05) return false;
        var a = Sample(original, text);
        var b = Sample(crop, new((text.X0 - chart.X0) / w, (text.Y0 - chart.Y0) / h,
            (text.X1 - chart.X0) / w, (text.Y1 - chart.Y0) / h));
        if (a == null || b == null || Math.Abs(b.Width / (a.Width * sx) - 1) > .06 ||
            Math.Abs(b.Height / (a.Height * sy) - 1) > .10) return false;
        // Compare normalized ink profiles after trimming only whitespace. A translated crop
        // can match; a changed title, missing strokes or a line touching the edge cannot.
        double error = 0, total = 0;
        for (int i = 0; i < a.Ink.Length; i++)
        {
            error += Math.Abs(a.Ink[i] - b.Ink[i]);
            total += a.Ink[i] + b.Ink[i];
        }
        return total > 0 && error / total < .20;
    }

    private static SKBitmap? Decode(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec == null || codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg)
            || codec.EncodedOrigin != SKEncodedOrigin.TopLeft || (long)codec.Info.Width * codec.Info.Height > 8000000)
            return null;
        return SKBitmap.Decode(codec);
    }

    private sealed record Strip(int Width, int Height, double[] Ink);

    private static Strip? Sample(SKBitmap bitmap, BoundingBoxRecord box)
    {
        int left = (int)(box.X0 * bitmap.Width) - 3, right = (int)(box.X1 * bitmap.Width) + 3;
        int top = Math.Max(0, (int)(box.Y0 * bitmap.Height) - 3), bottom = (int)(box.Y1 * bitmap.Height) + 3;
        if (left < 0 || right >= bitmap.Width || bottom >= bitmap.Height ||
            (long)(right - left) * (bottom - top) > 500000) return null;
        int x0 = right, x1 = left, y0 = bottom, y1 = top;
        bool Ink(int x, int y)
        {
            var p = bitmap.GetPixel(x, y);
            return p.Alpha > 220 && p.Red + p.Green + p.Blue < 480;
        }
        for (int y = top; y <= bottom; y++)
            for (int x = left; x <= right; x++)
            {
                if (!Ink(x, y)) continue;
                x0 = Math.Min(x, x0);
                x1 = Math.Max(x, x1);
                y0 = Math.Min(y, y0);
                y1 = Math.Max(y, y1);
            }
        int width = x1 - x0 + 1, height = y1 - y0 + 1;
        if (width < 48 || height < 12 || x0 <= left || x1 >= right || y0 <= top || y1 >= bottom ||
            width < (right - left) * .70 || height < (bottom - top) * .46) return null;
        var bins = new double[48 * 8];
        int count = 0;
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                if (!Ink(x, y)) continue;
                bins[(y - y0) * 8 / height * 48 + (x - x0) * 48 / width] += 1d / (width * height);
                count++;
            }
        return count > width * height * .06 && count < width * height * .60 ? new(width, height, bins) : null;
    }
}
