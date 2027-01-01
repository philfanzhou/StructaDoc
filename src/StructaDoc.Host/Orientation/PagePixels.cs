using System.Runtime.InteropServices;
using SkiaSharp;
using StructaDoc.Host.Layout;

namespace StructaDoc.Host.Orientation;

internal sealed class PagePixels : IDisposable
{
    private readonly SKCodec codec;
    public bool Jpeg { get; }
    public string MediaType => Jpeg ? "image/jpeg" : "image/png";
    public int Origin { get; }
    public int Width => Origin >= 5 ? codec.Info.Height : codec.Info.Width;
    public int Height => Origin >= 5 ? codec.Info.Width : codec.Info.Height;

    private PagePixels(SKCodec codec, bool jpeg)
    {
        this.codec = codec;
        Jpeg = jpeg;
        Origin = (int)codec.EncodedOrigin;
    }

    public static PagePixels Open(byte[] raw)
    {
        var header = ImageInspection.Parse(raw);
        if (header.Verdict == ImageVerdict.PixelBoundExceeded || header.StoredWidth > 8192 ||
            header.StoredHeight > 8192 || (long)header.StoredWidth * header.StoredHeight > 16_000_000)
        {
            throw OrientationFailure.TooLarge();
        }
        bool jpeg = header.MediaType == "image/jpeg";
        if (header.Verdict != ImageVerdict.Supported ||
            jpeg && (raw[^2] != 255 || raw[^1] != 217) ||
            !jpeg && (raw.Length < 45 || raw[24] > 8 || !raw.AsSpan().EndsWith(PngEnd)))
        {
            throw OrientationFailure.InvalidImage();
        }
        using var data = SKData.CreateCopy(raw);
        var codec = SKCodec.Create(data);
        if (codec is null || codec.Info.Width != header.StoredWidth || codec.Info.Height != header.StoredHeight ||
            codec.FrameCount > 1 || codec.EncodedFormat != (jpeg ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png))
        {
            codec?.Dispose();
            throw OrientationFailure.InvalidImage();
        }
        return new PagePixels(codec, jpeg);
    }

    private static ReadOnlySpan<byte> PngEnd => [0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130];

    public SKBitmap Decode(bool preview)
    {
        float scale = 1;
        while (preview && Jpeg && scale > .125f && Math.Min(Width, Height) * scale >= 1200)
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

    public void Dispose() => codec.Dispose();
}
