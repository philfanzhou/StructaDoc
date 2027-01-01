using System.Runtime.InteropServices;
using SkiaSharp;

namespace StructaDoc.Host.Orientation;

// Linux deployment ships libheif and its AV1 and HEVC decoders. Read in memory only.
// libheif applies the container's rotation, mirror and clean aperture on decode.
internal static class HeifImage
{
    private const string Lib = "libheif.so.1";
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Error(int Code, int Subcode, nint Message)
    {
        public void Check()
        {
            if (Code != 0) throw OrientationFailure.InvalidImage();
        }
    }

    [DllImport(Lib)] private static extern nint heif_context_alloc();
    [DllImport(Lib)] private static extern void heif_context_free(nint ctx);
    [DllImport(Lib)] private static extern void heif_context_set_maximum_image_size_limit(nint ctx, int limit);
    [DllImport(Lib)] private static extern void heif_context_set_max_decoding_threads(nint ctx, int threads);
    [DllImport(Lib)] private static extern Error heif_context_read_from_memory(nint ctx, byte[] data, nuint size, nint options);
    [DllImport(Lib)] private static extern int heif_context_get_number_of_top_level_images(nint ctx);
    [DllImport(Lib)] private static extern Error heif_context_get_primary_image_handle(nint ctx, out nint handle);
    [DllImport(Lib)] private static extern void heif_image_handle_release(nint handle);
    [DllImport(Lib)] private static extern int heif_image_handle_get_width(nint handle);
    [DllImport(Lib)] private static extern int heif_image_handle_get_height(nint handle);
    [DllImport(Lib)] private static extern int heif_image_handle_has_alpha_channel(nint handle);
    [DllImport(Lib)] private static extern Error heif_decode_image(nint handle, out nint image, int color, int chroma, nint options);
    [DllImport(Lib)] private static extern void heif_image_release(nint image);
    [DllImport(Lib)] private static extern int heif_image_get_width(nint image, int channel);
    [DllImport(Lib)] private static extern int heif_image_get_height(nint image, int channel);
    [DllImport(Lib)] private static extern nint heif_image_get_plane_readonly(nint image, int channel, out int stride);

    public static bool IsContainer(byte[] data) => data.Length >= 16 && data.AsSpan(4, 4).SequenceEqual("ftyp"u8);

    public static SKBitmap Decode(byte[] data)
    {
        int size = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data);
        if (size < 16 || size > data.Length || !OperatingSystem.IsLinux()) throw OrientationFailure.InvalidImage();
        bool supported = false;
        for (int i = 8; i <= size - 4; i += 4)
        {
            if (i == 12) continue;
            var brand = data.AsSpan(i, 4);
            if (brand.SequenceEqual("avis"u8) || brand.SequenceEqual("msf1"u8)) throw OrientationFailure.InvalidImage();
            supported |= brand.SequenceEqual("avif"u8) || brand.SequenceEqual("heic"u8) ||
                         brand.SequenceEqual("heix"u8) || brand.SequenceEqual("mif1"u8);
        }
        if (!supported) throw OrientationFailure.InvalidImage();

        nint ctx = heif_context_alloc(), handle = 0, image = 0;
        if (ctx == 0) throw new InvalidOperationException();
        try
        {
            heif_context_set_maximum_image_size_limit(ctx, 16384);
            heif_context_set_max_decoding_threads(ctx, 1);
            heif_context_read_from_memory(ctx, data, (nuint)data.Length, 0).Check();
            if (heif_context_get_number_of_top_level_images(ctx) != 1) throw OrientationFailure.InvalidImage();
            heif_context_get_primary_image_handle(ctx, out handle).Check();
            int w = heif_image_handle_get_width(handle), h = heif_image_handle_get_height(handle);
            PagePixels.CheckBounds(w, h);
            // heif_colorspace_RGB, heif_chroma_interleaved_RGBA, heif_channel_interleaved
            heif_decode_image(handle, out image, 1, 11, 0).Check();
            if (heif_image_get_width(image, 10) != w || heif_image_get_height(image, 10) != h)
                throw OrientationFailure.InvalidImage();
            var plane = heif_image_get_plane_readonly(image, 10, out int stride);
            if (plane == 0 || stride < w * 4 || stride > 131072) throw OrientationFailure.InvalidImage();
            var bitmap = new SKBitmap(w, h, SKColorType.Rgba8888,
                heif_image_handle_has_alpha_channel(handle) != 0 ? SKAlphaType.Unpremul : SKAlphaType.Opaque);
            var row = new byte[w * 4];
            for (int y = 0; y < h; ++y)
            {
                Marshal.Copy(plane + y * stride, row, 0, row.Length);
                Marshal.Copy(row, 0, bitmap.GetPixels() + y * bitmap.RowBytes, row.Length);
            }
            return bitmap;
        }
        finally
        {
            if (image != 0) heif_image_release(image);
            if (handle != 0) heif_image_handle_release(handle);
            heif_context_free(ctx);
        }
    }
}
