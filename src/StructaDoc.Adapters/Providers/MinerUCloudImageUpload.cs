using System.Runtime.InteropServices;
using SkiaSharp;
using StructaDoc.Application.Providers;

namespace StructaDoc.Adapters.Providers;

internal sealed record MinerUCloudImageUpload(ReadOnlyMemory<byte> Bytes, string MediaType)
{
    private const int MaximumBytes = 10_000_000;

    public static MinerUCloudImageUpload Prepare(LayoutDetectionRequest request, CancellationToken cancellationToken)
    {
        if (request.Image.Length <= MaximumBytes)
        {
            return new(request.Image, request.MediaType);
        }

        using var input = SKData.CreateCopy(request.Image.Span);
        using var codec = SKCodec.Create(input);
        var expectedFormat = request.MediaType == "image/png" ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg;
        if (codec is null || codec.EncodedFormat != expectedFormat
            || codec.Info.Width != request.StoredWidth || codec.Info.Height != request.StoredHeight)
        {
            throw InvalidImage();
        }

        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        if (info.Width > LayoutDetectionRequest.MaximumDimensionPixels
            || info.Height > LayoutDetectionRequest.MaximumDimensionPixels
            || (long)info.Width * info.Height > LayoutDetectionRequest.MaximumTotalPixels)
        {
            throw InvalidImage();
        }

        using var bitmap = new SKBitmap(info);
        if (codec.GetPixels(info, bitmap.GetPixels()) != SKCodecResult.Success)
        {
            throw InvalidImage();
        }

        // The decoder returns stored pixels. Flatten transparency onto paper white in place.
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.DrawColor(SKColors.White, SKBlendMode.DstOver);
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var pixels = bitmap.PeekPixels();
        using var output = new JpegUploadStream();
        var options = new SKJpegEncoderOptions(95, SKJpegEncoderDownsample.Downsample444, SKJpegEncoderAlphaOption.Ignore);
        var encoded = pixels.Encode(output, options);
        if (output.ExceededLimit)
        {
            throw SizeLimitExceeded();
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!encoded)
        {
            throw InvalidImage();
        }

        return new(output.Finish(request.ExifOrientation), "image/jpeg");
    }

    internal static ProviderException SizeLimitExceeded() => new(
        LayoutDetectionRequest.InputTooLargeErrorCode,
        "The image exceeds the MinerU Cloud single-image upload limit of 10 MB. Submit a smaller image.",
        ProviderFailureCategory.Input);

    private static ProviderException InvalidImage() => new(
        LayoutDetectionRequest.InvalidImageErrorCode,
        "The submitted image could not be converted to JPEG at its inspected dimensions.",
        ProviderFailureCategory.Input);

    private sealed class JpegUploadStream : SKAbstractManagedWStream
    {
        private readonly byte[] buffer = new byte[MaximumBytes];
        private int length;

        public bool ExceededLimit { get; private set; }

        protected override bool OnWrite(nint source, nint size)
        {
            if (size > buffer.Length - length)
            {
                ExceededLimit = true;
                return false;
            }

            Marshal.Copy(source, buffer, length, (int)size);
            length += (int)size;
            return true;
        }

        protected override nint OnBytesWritten() => length;

        protected override void OnFlush() { }

        public ReadOnlyMemory<byte> Finish(int? orientation)
        {
            if (orientation is > 1)
            {
                // Add a minimal EXIF APP1 after the JPEG SOI. Its sole TIFF entry is the
                // orientation SHORT (0x0112). The cloud sees the same rotation or reflection
                // as the original, without copying GPS, thumbnails, or other source metadata.
                ReadOnlySpan<byte> exif = [
                    0xff, 0xe1, 0, 34, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
                    0x49, 0x49, 42, 0, 8, 0, 0, 0, 1, 0,
                    0x12, 1, 3, 0, 1, 0, 0, 0, (byte)orientation, 0, 0, 0, 0, 0, 0, 0,
                ];
                if (length + exif.Length > MaximumBytes)
                {
                    throw SizeLimitExceeded();
                }

                Array.Copy(buffer, 2, buffer, 2 + exif.Length, length - 2);
                exif.CopyTo(buffer.AsSpan(2));
                length += exif.Length;
            }

            return buffer.AsMemory(0, length);
        }
    }
}
