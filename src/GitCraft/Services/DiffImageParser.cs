using GitCraft.Models;

namespace GitCraft.Services;

/// <summary>
/// Detects image formats from their magic bytes and reads pixel dimensions from the headers
/// that carry them. Pure C# (no WPF), so the smoke harness can exercise it directly. Anything
/// unrecognised — text, executables, truncated headers — reports "Unknown" with no dimensions;
/// detection never throws on short or malformed input.
/// </summary>
public static class DiffImageParser
{
    /// <summary>Format name for <paramref name="bytes"/> by magic bytes ("Unknown" when none match).</summary>
    public static string DetectFormat(ReadOnlySpan<byte> bytes)
    {
        if (IsPng(bytes)) return "PNG";
        if (IsJpeg(bytes)) return "JPEG";
        if (IsGif(bytes)) return "GIF";
        if (IsBmp(bytes)) return "BMP";
        if (IsWebP(bytes)) return "WebP";
        if (IsTiff(bytes)) return "TIFF";
        if (IsIco(bytes)) return "ICO";
        return "Unknown";
    }

    /// <summary>
    /// Builds a <see cref="DiffImageSide"/> for bytes already known to be within the size cap.
    /// </summary>
    public static DiffImageSide CreateSide(byte[] bytes)
    {
        var format = DetectFormat(bytes);
        var (width, height) = ReadDimensions(bytes, format);
        return new DiffImageSide
        {
            Bytes = bytes,
            Format = format,
            Width = width,
            Height = height,
            SizeBytes = bytes.Length
        };
    }

    /// <summary>Pixel dimensions for a detected format; (0, 0) when the header does not carry them.</summary>
    public static (int Width, int Height) ReadDimensions(ReadOnlySpan<byte> bytes, string format)
    {
        try
        {
            return format switch
            {
                "PNG" => ReadPngDimensions(bytes),
                "JPEG" => ReadJpegDimensions(bytes),
                "GIF" => ReadGifDimensions(bytes),
                "BMP" => ReadBmpDimensions(bytes),
                "WebP" => ReadWebpDimensions(bytes),
                _ => (0, 0)
            };
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or OverflowException)
        {
            return (0, 0);
        }
    }

    private static bool IsPng(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 8
        && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
        && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;

    private static bool IsJpeg(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;

    private static bool IsGif(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 6
        && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F'
        && bytes[3] == (byte)'8' && (bytes[4] == (byte)'7' || bytes[4] == (byte)'9') && bytes[5] == (byte)'a';

    private static bool IsBmp(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M';

    private static bool IsWebP(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 12
        && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
        && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P';

    private static bool IsTiff(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 4
        && ((bytes[0] == (byte)'I' && bytes[1] == (byte)'I' && bytes[2] == 42 && bytes[3] == 0)
            || (bytes[0] == (byte)'M' && bytes[1] == (byte)'M' && bytes[2] == 0 && bytes[3] == 42));

    private static bool IsIco(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 1 && bytes[3] == 0;

    private static (int, int) ReadPngDimensions(ReadOnlySpan<byte> bytes)
    {
        // IHDR width/height are big-endian int32 at offsets 16 and 20.
        if (bytes.Length < 24 || !IsPng(bytes)) return (0, 0);
        return (ReadBigEndianInt32(bytes, 16), ReadBigEndianInt32(bytes, 20));
    }

    private static (int, int) ReadJpegDimensions(ReadOnlySpan<byte> bytes)
    {
        // Walk segments after SOI looking for a start-of-frame marker (C0/C1/C2 carry dimensions).
        var index = 2;
        while (index + 9 < bytes.Length)
        {
            if (bytes[index] != 0xFF)
            {
                index++;
                continue;
            }

            var marker = bytes[index + 1];
            if (marker is 0xC0 or 0xC1 or 0xC2)
            {
                // FF Cn LL LL P HH HH WW WW — height/width are big-endian uint16.
                var height = (bytes[index + 5] << 8) | bytes[index + 6];
                var width = (bytes[index + 7] << 8) | bytes[index + 8];
                return (width, height);
            }

            if (marker is 0xD8 or 0x01 || marker is >= 0xD0 and <= 0xD9)
            {
                // Standalone markers carry no length field.
                index += 2;
                continue;
            }

            var segmentLength = (bytes[index + 2] << 8) | bytes[index + 3];
            if (segmentLength < 2)
            {
                return (0, 0);
            }

            index += 2 + segmentLength;
        }

        return (0, 0);
    }

    private static (int, int) ReadGifDimensions(ReadOnlySpan<byte> bytes) =>
        // Logical screen width/height are little-endian uint16 at offsets 6 and 8.
        bytes.Length >= 10
            ? (bytes[6] | (bytes[7] << 8), bytes[8] | (bytes[9] << 8))
            : (0, 0);

    private static (int, int) ReadBmpDimensions(ReadOnlySpan<byte> bytes)
    {
        // BITMAPINFOHEADER: width/height are little-endian int32 at offsets 18 and 22
        // (height is negative for top-down bitmaps).
        if (bytes.Length < 26) return (0, 0);
        var width = ReadLittleEndianInt32(bytes, 18);
        var height = Math.Abs(ReadLittleEndianInt32(bytes, 22));
        return (width, height);
    }

    private static (int, int) ReadWebpDimensions(ReadOnlySpan<byte> bytes)
    {
        // Only the extended VP8X chunk stores the canvas size (stored minus one, 24-bit LE).
        if (bytes.Length < 30 || !IsWebP(bytes)) return (0, 0);
        if (bytes[12] != (byte)'V' || bytes[13] != (byte)'P' || bytes[14] != (byte)'8' || bytes[15] != (byte)'X')
        {
            return (0, 0);
        }

        var width = 1 + (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16));
        var height = 1 + (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16));
        return (width, height);
    }

    private static int ReadBigEndianInt32(ReadOnlySpan<byte> bytes, int offset) =>
        (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];

    private static int ReadLittleEndianInt32(ReadOnlySpan<byte> bytes, int offset) =>
        bytes[offset] | (bytes[offset + 1] << 8) | (bytes[offset + 2] << 16) | (bytes[offset + 3] << 24);
}
