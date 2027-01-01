using System.Runtime.InteropServices;
using SkiaSharp;

namespace StructaDoc.Host.Orientation;

internal sealed class PagePixels : IDisposable
{
    internal const int OutputLimit = 15 * 1024 * 1024;
    private readonly SKCodec? codec;
    private readonly SKBitmap? decoded;
    public bool Jpeg { get; }
    public bool PreserveProfile { get; }
    public bool NeedsNormalization { get; }
    public string MediaType => Jpeg ? "image/jpeg" : "image/png";
    public int Origin { get; }
    public int Width { get; }
    public int Height { get; }

    private PagePixels(SKBitmap bitmap)
    {
        decoded = bitmap;
        Origin = 1;
        Width = bitmap.Width;
        Height = bitmap.Height;
        Jpeg = bitmap.AlphaType == SKAlphaType.Opaque;
        NeedsNormalization = true;
    }

    private PagePixels(SKCodec codec, byte[] raw)
    {
        this.codec = codec;
        Origin = (int)codec.EncodedOrigin;
        Width = Origin >= 5 ? codec.Info.Height : codec.Info.Width;
        Height = Origin >= 5 ? codec.Info.Width : codec.Info.Height;
        var format = codec.EncodedFormat;
        PreserveProfile = format is SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png;
        Jpeg = format == SKEncodedImageFormat.Jpeg || !PreserveProfile && codec.Info.IsOpaque;
        NeedsNormalization = !PreserveProfile || raw.Length > OutputLimit ||
            Width > 8192 || Height > 8192 || (long)Width * Height > 16_000_000 ||
            format == SKEncodedImageFormat.Png && raw[24] > 8;
    }

    internal static void CheckBounds(int width, int height)
    {
        if (width <= 0 || height <= 0) throw OrientationFailure.InvalidImage();
        if (width > 16384 || height > 16384 || (long)width * height > 52_000_000)
            throw OrientationFailure.TooLarge();
    }

    public static PagePixels Open(byte[] raw)
    {
        if (raw.Length < 12) throw OrientationFailure.InvalidImage();
        if (HeifImage.IsContainer(raw)) return new PagePixels(HeifImage.Decode(raw));
        using var data = SKData.CreateCopy(raw);
        var codec = SKCodec.Create(data) ?? throw OrientationFailure.InvalidImage();
        try
        {
            CheckBounds(codec.Info.Width, codec.Info.Height);
            switch (codec.EncodedFormat)
            {
                case SKEncodedImageFormat.Jpeg when raw[^2] == 255 && raw[^1] == 217:
                case SKEncodedImageFormat.Bmp:
                case SKEncodedImageFormat.Webp when codec.FrameCount <= 1:
                    break;
                case SKEncodedImageFormat.Png when raw.Length >= 45 && raw.AsSpan().EndsWith(PngEnd):
                    for (int i = 8; i <= raw.Length - 12;)
                    {
                        int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(raw.AsSpan(i));
                        if (length < 0 || length > raw.Length - i - 12 || raw.AsSpan(i + 4, 4).SequenceEqual("acTL"u8))
                            throw OrientationFailure.InvalidImage();
                        i += length + 12;
                    }
                    break;
                default:
                    throw OrientationFailure.InvalidImage();
            }
            return new PagePixels(codec, raw);
        }
        catch
        {
            codec.Dispose();
            throw;
        }
    }

    private static ReadOnlySpan<byte> PngEnd => [0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130];

    public SKBitmap Decode(bool preview)
    {
        if (decoded != null) return decoded.Copy();
        ArgumentNullException.ThrowIfNull(codec);
        float scale = 1;
        while (preview && codec.EncodedFormat == SKEncodedImageFormat.Jpeg && scale > .125f && Math.Min(Width, Height) * scale >= 1200)
        {
            scale /= 2;
        }
        var size = codec.GetScaledDimensions(scale);
        var bitmap = new SKBitmap(new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888,
            Jpeg ? SKAlphaType.Opaque : SKAlphaType.Unpremul));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
        {
            bitmap.Dispose();
            throw OrientationFailure.InvalidImage();
        }
        return bitmap;
    }

    // Compose EXIF with the clockwise correction. Entries include reflected origins.
    internal static int Compose(int origin, int degrees)
    {
        ReadOnlySpan<int> quarterTurn = [0, 6, 7, 8, 5, 2, 3, 4, 1];
        for (int turn = 0; turn < degrees; turn += 90)
        {
            origin = quarterTurn[origin];
        }
        return origin;
    }

    // Copy exact pixels, including non-premultiplied alpha, without resampling the page.
    internal static SKBitmap Transform(SKBitmap source, int origin)
    {
        int w = source.Width, h = source.Height;
        var result = new SKBitmap(source.Info.WithSize(origin >= 5 ? h : w, origin >= 5 ? w : h));
        var src = MemoryMarshal.Cast<byte, uint>(source.GetPixelSpan());
        var dst = MemoryMarshal.Cast<byte, uint>(result.GetPixelSpan());
        for (int y = 0; y < h; ++y)
        {
            for (int x = 0; x < w; ++x)
            {
                int dx = origin is 2 or 3 or 7 or 8 ? w - 1 - x : x;
                int dy = origin is 3 or 4 or 6 or 7 ? h - 1 - y : y;
                dst[origin >= 5 ? dx * h + dy : dy * w + dx] = src[y * w + x];
            }
        }
        return result;
    }

    public void Dispose()
    {
        codec?.Dispose();
        decoded?.Dispose();
    }
}
