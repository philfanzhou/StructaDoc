using System.Buffers.Binary;
using System.Security.Cryptography;

namespace StructaDoc.Host.Orientation;

internal static class JpegEnvelope
{
    // Walk marker boundaries. An EXIF thumbnail can have its own EOI and
    // progressive images can have multiple entropy-coded scans.
    internal static bool Unwrap(ref byte[] raw)
    {
        if (!raw.AsSpan().StartsWith([(byte)0xff, (byte)0xd8])) return false;
        var primary = Scan(raw);
        var suffix = raw.AsSpan(primary.End);
        if (suffix.IsEmpty) return false;
        if (suffix.StartsWith([(byte)0xff, (byte)0xd8]))
        {
            // A camera may embed exactly one auxiliary JPEG. Keep the original
            // container for unchanged pages. Transforms use the primary canvas.
            var auxiliary = Scan(suffix);
            if (auxiliary.End == suffix.Length &&
                (primary.DocumentLength == suffix.Length ||
                 primary.Mpf && primary.GainLength == suffix.Length && auxiliary.GainMetadata ||
                 primary.Mpf && primary.Iso && auxiliary.Iso && auxiliary.HdrMap))
                return false;
        }
        if (!Recognized(raw.AsSpan(0, primary.End), suffix))
            throw OrientationFailure.InvalidImage();
        raw = raw[..primary.End];
        return true;
    }

    private sealed class Frame
    {
        internal int End, DocumentLength, GainLength;
        internal bool Mpf, Iso, GainMetadata, HdrMap;

        internal void Observe(byte marker, ReadOnlySpan<byte> data)
        {
            if (marker == 0xe2)
            {
                Mpf |= data.StartsWith("MPF\0"u8);
                Iso |= data.StartsWith("urn:iso:std:iso:ts:21496"u8);
            }
            if (marker != 0xe1 || !data.StartsWith("http://ns.adobe.com/xap/1.0/\0"u8)) return;

            if (data.IndexOf("MiCamera:XMPMeta="u8) >= 0 && data.IndexOf("&lt;docPhoto "u8) >= 0)
                DocumentLength = Length(data, " rawLength=&quot;"u8, "&quot;"u8);
            if (data.IndexOf("Item:Semantic=\"GainMap\""u8) >= 0)
                GainLength = Length(data, "Item:Length=\""u8, "\""u8);
            GainMetadata |= data.IndexOf("hdrgm:GainMapMax="u8) >= 0;
            HdrMap |= data.IndexOf("xmlns:HDRGainMap="u8) >= 0;
        }

        private static int Length(ReadOnlySpan<byte> data, ReadOnlySpan<byte> key, ReadOnlySpan<byte> end)
        {
            int start = data.IndexOf(key);
            if (start < 0) return 0;
            var text = data[(start + key.Length)..];
            return System.Buffers.Text.Utf8Parser.TryParse(text, out int value, out int used)
                && text[used..].StartsWith(end) ? value : 0;
        }
    }

    private static Frame Scan(ReadOnlySpan<byte> raw)
    {
        var frame = new Frame();
        int offset = 2;
        bool scan = false, sawScan = false;
        while (offset < raw.Length)
        {
            if (scan)
            {
                int next = raw[offset..].IndexOf((byte)0xff);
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
                frame.End = offset;
                return frame;
            }
            if (marker is 0 or >= 0xd0 and <= 0xd9 || offset > raw.Length - 2) break;
            int size = BinaryPrimitives.ReadUInt16BigEndian(raw[offset..]);
            if (size < 2 || size > raw.Length - offset) break;
            frame.Observe(marker, raw.Slice(offset + 2, size - 2));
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
