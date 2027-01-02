using System.Buffers.Binary;
using System.Security.Cryptography;

namespace StructaDoc.Host.Orientation;

internal static class JpegEnvelope
{
    // Walk marker boundaries. An EXIF thumbnail can have its own EOI and
    // progressive images can have multiple entropy-coded scans.
    internal static bool Unwrap(ref byte[] raw)
    {
        if (!raw.AsSpan().StartsWith([ (byte)0xff, (byte)0xd8 ])) return false;
        int offset = 2;
        bool scan = false, sawScan = false;
        while (offset < raw.Length)
        {
            if (scan)
            {
                int next = raw.AsSpan(offset).IndexOf((byte)0xff);
                if (next < 0) break;
                offset += next;
            }
            if (raw[offset++] != 0xff) break;
            while (offset < raw.Length && raw[offset] == 0xff) offset++;
            if (offset == raw.Length) break;
            byte marker = raw[offset++];
            if (scan && marker is 0 or >= 0xd0 and <= 0xd7) continue;
            if (marker == 0xd9 && sawScan)
            {
                if (offset == raw.Length) return false;
                if (!Recognized(raw.AsSpan(0, offset), raw.AsSpan(offset))) break;
                raw = raw[..offset];
                return true;
            }
            if (marker is 0 or >= 0xd0 and <= 0xd9 || offset > raw.Length - 2) break;
            int size = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(offset));
            if (size < 2 || size > raw.Length - offset) break;
            offset += size;
            scan = marker == 0xda;
            sawScan |= scan;
        }
        throw OrientationFailure.InvalidImage();
    }

    private static bool Recognized(ReadOnlySpan<byte> image, ReadOnlySpan<byte> suffix)
    {
        if (suffix.Length != 24 ||
            BinaryPrimitives.ReadUInt64LittleEndian(suffix) is not (0x05fc8bc2UL or 0x3ff74ab8UL))
            return false;

        // Legacy format checksum only. Source identity is SHA-256 over the entire download.
        return MD5.HashData(image).AsSpan().SequenceEqual(suffix[8..]);
    }
}
