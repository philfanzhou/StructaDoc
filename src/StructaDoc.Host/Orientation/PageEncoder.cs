using System.Buffers.Binary;
using System.Diagnostics;
using SkiaSharp;

namespace StructaDoc.Host.Orientation;

internal static class PageEncoder
{
    internal static async Task<(byte[] Bytes, string Encoding)> RotateAsync(
        PagePixels page, byte[] raw, int degrees, CancellationToken token)
    {
        int transform = PagePixels.Compose(page.Origin, degrees);
        if (!page.NeedsNormalization && page.Jpeg && OperatingSystem.IsLinux() && File.Exists("/usr/bin/jpegtran")
            && CanTransform(raw, transform))
        {
            var perfect = await TryPerfectAsync(raw, transform, token);
            if (perfect != null)
            {
                var profiled = KeepProfile(raw, perfect, true);
                if (profiled.Length <= PagePixels.OutputLimit) return (profiled, "jpeg-perfect");
            }
        }

        token.ThrowIfCancellationRequested();
        using var source = page.Decode(preview: false);
        double scale = Math.Min(1, Math.Min(8192d / Math.Max(source.Width, source.Height),
            Math.Sqrt(16_000_000d / ((long)source.Width * source.Height))));
        int[] qualities = page.Jpeg ? [92, 88, 85] : [100];
        for (int step = 0; step < 5; step++, scale *= .8)
        {
            token.ThrowIfCancellationRequested();
            int w = Math.Max(1, (int)(source.Width * scale));
            int h = Math.Max(1, (int)(source.Height * scale));
            if (step > 0 && Math.Max(w, h) < 1024) break;
            using var reduced = scale >= 1 ? null : source.Resize(source.Info.WithSize(w, h),
                new SKSamplingOptions(SKFilterMode.Linear)) ?? throw OrientationFailure.InvalidImage();
            using var rotated = transform == 1 ? null : PagePixels.Transform(reduced ?? source, transform);
            using var pixels = (rotated ?? reduced ?? source).PeekPixels();
            foreach (int quality in qualities)
            {
                token.ThrowIfCancellationRequested();
                using var buffer = new MemoryStream();
                bool ok = page.Jpeg
                    ? pixels.Encode(buffer, new SKJpegEncoderOptions(
                        quality, SKJpegEncoderDownsample.Downsample444, SKJpegEncoderAlphaOption.Ignore))
                    : pixels.Encode(buffer, new SKPngEncoderOptions(SKPngEncoderFilterFlags.AllFilters, 6));
                if (!ok) throw OrientationFailure.InvalidImage();
                if (buffer.Length > PagePixels.OutputLimit) continue;
                var bytes = buffer.ToArray();
                if (page.PreserveProfile) bytes = KeepProfile(raw, bytes, page.Jpeg);
                if (bytes.Length <= PagePixels.OutputLimit)
                    return (bytes, page.Jpeg ? $"jpeg-q{quality}-444" : "png");
            }
        }
        throw new OrientationFailure(413, "orientation-output-too-large");
    }

    // An incomplete MCU may move to another edge only when the affected axis
    // is not reversed. Check the SOF sampling factors before opening a pipe:
    // jpegtran can reject an imperfect transform while a large input is still being sent.
    private static bool CanTransform(ReadOnlySpan<byte> raw, int transform)
    {
        int offset = 2;
        while (offset < raw.Length - 9 && raw[offset] == 255)
        {
            int marker = raw[offset + 1];
            if (marker == 255)
            {
                offset++;
                continue;
            }
            if (marker is 0xda or 0xd9) break;
            int length = BinaryPrimitives.ReadUInt16BigEndian(raw[(offset + 2)..]);
            if (length < 2 || length > raw.Length - offset - 2) break;
            if (marker is 0xc0 or 0xc1 or 0xc2)
            {
                if (length < 11) return false;
                var frame = raw.Slice(offset + 4, length - 2);
                int components = frame[5];
                if (components is < 1 or > 4 || length != 8 + 3 * components) return false;
                int x = 1, y = 1;
                for (int i = 0; i < components && components > 1; ++i)
                {
                    int sampling = frame[7 + 3 * i];
                    x = Math.Max(x, sampling >> 4);
                    y = Math.Max(y, sampling & 15);
                }
                int width = BinaryPrimitives.ReadUInt16BigEndian(frame[3..]);
                int height = BinaryPrimitives.ReadUInt16BigEndian(frame[1..]);
                return (transform is not (2 or 3 or 7 or 8) || width % (8 * x) == 0)
                    && (transform is not (3 or 4 or 6 or 7) || height % (8 * y) == 0);
            }
            offset += length + 2;
        }
        return false;
    }

    // jpegtran -perfect refuses an incomplete edge instead of trimming or leaving a strip
    // unrotated. No shell, on-disk sample, caller-controlled arguments or inherited secrets.
    private static async Task<byte[]?> TryPerfectAsync(byte[] raw, int transform, CancellationToken token)
    {
        string operation = transform switch
        {
            1 => "",
            2 => "-flip horizontal",
            3 => "-rotate 180",
            4 => "-flip vertical",
            5 => "-transpose",
            6 => "-rotate 90",
            7 => "-transverse",
            8 => "-rotate 270",
            _ => throw OrientationFailure.InvalidImage()
        };
        var start = new ProcessStartInfo("/usr/bin/jpegtran", $"-strict -perfect -copy none -optimize {operation}")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment.Clear();
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        using var cancellation = token.Register(() =>
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
        });
        using var result = new MemoryStream();
        var read = process.StandardOutput.BaseStream.CopyToAsync(result, token);
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        try
        {
            await using var input = process.StandardInput.BaseStream;
            await input.WriteAsync(raw, token);
        }
        catch (IOException)
        {
            // A decoder rejecting a malformed stream can close the pipe early.
        }
        await Task.WhenAll(read, errors, process.WaitForExitAsync(token));
        return process.ExitCode == 0 && result.Length > 0 ? result.ToArray() : null;
    }

    // Copy only the original ICC segments. The decoded samples were transformed without
    // conversion to another color space. Never carry over orientation, thumbnails or GPS.
    private static byte[] KeepProfile(byte[] raw, byte[] encoded, bool jpeg)
    {
        using var profile = new MemoryStream();
        int offset = jpeg ? 2 : 8;
        while (offset < raw.Length - 12)
        {
            int length;
            bool keep;
            if (jpeg)
            {
                if (raw[offset] != 255 || raw[offset + 1] is 0xda or 0xd9) break;
                if (raw[offset + 1] == 255)
                {
                    offset++;
                    continue;
                }
                length = 2 + BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(offset + 2));
                keep = raw[offset + 1] == 0xe2 && raw.AsSpan(offset + 4).StartsWith("ICC_PROFILE\0"u8);
            }
            else
            {
                int size = BinaryPrimitives.ReadInt32BigEndian(raw.AsSpan(offset));
                if (size < 0 || size > raw.Length - offset - 12) throw OrientationFailure.InvalidImage();
                length = 12 + size;
                var type = raw.AsSpan(offset + 4, 4);
                if (type.SequenceEqual("IDAT"u8)) break;
                keep = type.SequenceEqual("iCCP"u8);
            }
            if (length < 4 || length > raw.Length - offset) throw OrientationFailure.InvalidImage();
            if (keep) profile.Write(raw, offset, length);
            offset += length;
        }
        if (profile.Length == 0) return encoded;
        int insert = jpeg ? 2 : 33;
        return [.. encoded.AsSpan(0, insert), .. profile.ToArray(), .. encoded.AsSpan(insert)];
    }
}
