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
        if (page.Jpeg && OperatingSystem.IsLinux() && File.Exists("/usr/bin/jpegtran"))
        {
            var perfect = await TryPerfectAsync(raw, transform, token);
            if (perfect != null)
            {
                return (KeepProfile(raw, perfect, true), "jpeg-perfect");
            }
        }

        token.ThrowIfCancellationRequested();
        using var source = page.Decode(preview: false);
        using var rotated = PagePixels.Transform(source, transform);
        using var pixels = rotated.PeekPixels();
        using var buffer = new MemoryStream();
        bool ok = page.Jpeg
            ? pixels.Encode(buffer, new SKJpegEncoderOptions(
                92, SKJpegEncoderDownsample.Downsample444, SKJpegEncoderAlphaOption.Ignore))
            : pixels.Encode(buffer, new SKPngEncoderOptions(SKPngEncoderFilterFlags.AllFilters, 6));
        if (!ok)
        {
            throw OrientationFailure.InvalidImage();
        }
        return (KeepProfile(raw, buffer.ToArray(), page.Jpeg), page.Jpeg ? "jpeg-q92-444" : "png");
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
            await process.StandardInput.BaseStream.WriteAsync(raw, token);
        }
        catch (IOException)
        {
            // An imperfect transformation can exit before reading the image body.
        }
        finally
        {
            process.StandardInput.Close();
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
