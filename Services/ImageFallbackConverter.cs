using System.Buffers.Binary;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.Processing;

namespace Picme.Services;

public sealed record FallbackJpegResult(
    MemoryStream Stream,
    string ContentType,
    string Extension,
    string FileName);

/// <summary>
/// Fallback converter that transcodes unsupported image formats (e.g. BMP, GIF, TIFF, TGA, PBM, QOI,
/// and Sony Alpha RAW .arw files) into a standard/generic JPEG stream in memory.
/// </summary>
public static class ImageFallbackConverter
{
    public const string JpegMimeType = "image/jpeg";
    public const string JpegExtension = ".jpg";
    private const int DefaultJpegQuality = 90;

    public static async Task<FallbackJpegResult?> TryConvertToJpegAsync(
        Stream sourceStream,
        string? originalFileName,
        CancellationToken ct = default)
    {
        if (sourceStream.CanSeek)
            sourceStream.Position = 0;

        // Sony .arw files are TIFF-based containers whose main IFD holds compressed RAW sensor data
        // that ImageSharp cannot decode directly, alongside an embedded JPEG preview.
        if (IsArwFileName(originalFileName) && HasTiffHeader(sourceStream))
        {
            var arwResult = await TryConvertArwToJpegAsync(sourceStream, originalFileName, ct);
            if (arwResult is not null)
                return arwResult;
        }

        MemoryStream? output = null;
        try
        {
            if (sourceStream.CanSeek)
                sourceStream.Position = 0;

            await ImageSafety.EnsureValidDimensionsAsync(sourceStream, ct);
            using var image = await Image.LoadAsync(sourceStream, ct);
            image.Mutate(x => x.AutoOrient());

            output = new MemoryStream();
            await image.SaveAsJpegAsync(output, new JpegEncoder { Quality = DefaultJpegQuality }, ct);
            output.Position = 0;

            var normalizedName = NormalizeToJpegFileName(originalFileName);
            return new FallbackJpegResult(output, JpegMimeType, JpegExtension, normalizedName);
        }
        catch (Exception ex) when (ex is ImageFormatException or NotSupportedException)
        {
            output?.Dispose();

            // Also attempt TIFF-embedded JPEG extraction for renamed RAW/ARW files.
            if (HasTiffHeader(sourceStream))
                return await TryConvertArwToJpegAsync(sourceStream, originalFileName, ct);

            return null;
        }
        catch
        {
            output?.Dispose();
            throw;
        }
    }

    public static string NormalizeToJpegFileName(string? originalFileName)
    {
        var safeName = Path.GetFileName(string.IsNullOrWhiteSpace(originalFileName) ? "photo.jpg" : originalFileName);
        var baseName = Path.GetFileNameWithoutExtension(safeName);
        if (string.IsNullOrWhiteSpace(baseName))
            baseName = "photo";
        return $"{baseName}{JpegExtension}";
    }

    private static bool IsArwFileName(string? fileName)
        => !string.IsNullOrWhiteSpace(fileName)
           && fileName.EndsWith(".arw", StringComparison.OrdinalIgnoreCase);

    private static bool HasTiffHeader(Stream stream)
    {
        if (!stream.CanSeek || stream.Length < 8)
            return false;

        var prev = stream.Position;
        try
        {
            stream.Position = 0;
            Span<byte> header = stackalloc byte[4];
            if (stream.Read(header) < 4)
                return false;

            return (header[0] == (byte)'I' && header[1] == (byte)'I' && header[2] == 0x2A && header[3] == 0x00)
                || (header[0] == (byte)'M' && header[1] == (byte)'M' && header[2] == 0x00 && header[3] == 0x2A);
        }
        finally
        {
            stream.Position = prev;
        }
    }

    private static async Task<FallbackJpegResult?> TryConvertArwToJpegAsync(
        Stream sourceStream,
        string? originalFileName,
        CancellationToken ct)
    {
        if (!sourceStream.CanSeek)
            return null;

        byte[] rawBytes;
        if (sourceStream is MemoryStream ms && ms.TryGetBuffer(out var seg) && seg.Offset == 0 && seg.Count == ms.Length && seg.Array is not null)
        {
            rawBytes = seg.Array;
        }
        else
        {
            sourceStream.Position = 0;
            using var copy = new MemoryStream((int)Math.Min(sourceStream.Length, int.MaxValue));
            await sourceStream.CopyToAsync(copy, ct);
            rawBytes = copy.ToArray();
        }

        if (!TryExtractLargestEmbeddedJpeg(rawBytes, out var jpegSlice, out var tiffOrientation))
            return null;

        MemoryStream? output = null;
        try
        {
            using var embeddedStream = new MemoryStream(rawBytes, jpegSlice.Offset, jpegSlice.Length, writable: false);
            await ImageSafety.EnsureValidDimensionsAsync(embeddedStream, ct);
            using var image = await Image.LoadAsync(embeddedStream, ct);

            var hasEmbeddedOrientation = image.Metadata.ExifProfile?.TryGetValue(ExifTag.Orientation, out var embeddedOrient) == true
                                         && embeddedOrient.Value > 1;

            image.Mutate(x =>
            {
                if (hasEmbeddedOrientation)
                {
                    x.AutoOrient();
                }
                else if (tiffOrientation is >= 2 and <= 8)
                {
                    ApplyExifOrientation(x, tiffOrientation);
                }
            });

            output = new MemoryStream();
            await image.SaveAsJpegAsync(output, new JpegEncoder { Quality = DefaultJpegQuality }, ct);
            output.Position = 0;

            return new FallbackJpegResult(output, JpegMimeType, JpegExtension, NormalizeToJpegFileName(originalFileName));
        }
        catch (Exception ex) when (ex is ImageFormatException or NotSupportedException)
        {
            output?.Dispose();
            return null;
        }
        catch
        {
            output?.Dispose();
            throw;
        }
    }

    private static void ApplyExifOrientation(IImageProcessingContext ctx, ushort orientation)
    {
        switch (orientation)
        {
            case 2:
                ctx.Flip(FlipMode.Horizontal);
                break;
            case 3:
                ctx.Rotate(RotateMode.Rotate180);
                break;
            case 4:
                ctx.Flip(FlipMode.Vertical);
                break;
            case 5:
                ctx.Rotate(RotateMode.Rotate90);
                ctx.Flip(FlipMode.Horizontal);
                break;
            case 6:
                ctx.Rotate(RotateMode.Rotate90);
                break;
            case 7:
                ctx.Rotate(RotateMode.Rotate270);
                ctx.Flip(FlipMode.Horizontal);
                break;
            case 8:
                ctx.Rotate(RotateMode.Rotate270);
                break;
        }
    }

    private readonly record struct ByteSlice(int Offset, int Length);

    private static bool TryExtractLargestEmbeddedJpeg(byte[] data, out ByteSlice bestSlice, out ushort ifd0Orientation)
    {
        bestSlice = default;
        ifd0Orientation = 1;

        if (data.Length < 8)
            return false;

        bool littleEndian;
        if (data[0] == (byte)'I' && data[1] == (byte)'I' && data[2] == 0x2A && data[3] == 0x00)
            littleEndian = true;
        else if (data[0] == (byte)'M' && data[1] == (byte)'M' && data[2] == 0x00 && data[3] == 0x2A)
            littleEndian = false;
        else
            return false;

        var firstIfdOffset = ReadUInt32(data, 4, littleEndian);
        var queue = new Queue<uint>();
        var visited = new HashSet<uint>();
        if (firstIfdOffset >= 8 && firstIfdOffset < (uint)data.Length)
            queue.Enqueue(firstIfdOffset);

        var isFirstIfd = true;
        const int maxIfds = 32;

        while (queue.Count > 0 && visited.Count < maxIfds)
        {
            var ifdOffset = queue.Dequeue();
            if (!visited.Add(ifdOffset) || ifdOffset + 2 > (uint)data.Length)
                continue;

            var entryCount = ReadUInt16(data, (int)ifdOffset, littleEndian);
            var entriesStart = (long)ifdOffset + 2;
            var nextIfdFieldPos = entriesStart + (long)entryCount * 12;
            if (nextIfdFieldPos + 4 > data.Length)
                continue;

            uint? jpegOffset = null;
            uint? jpegLength = null;
            uint? stripOffset = null;
            uint? stripLength = null;
            ushort compression = 0;

            for (var i = 0; i < entryCount; i++)
            {
                var entryPos = (int)(entriesStart + i * 12);
                var tag = ReadUInt16(data, entryPos, littleEndian);
                var type = ReadUInt16(data, entryPos + 2, littleEndian);
                var count = ReadUInt32(data, entryPos + 4, littleEndian);
                var valueOrOffset = ReadUInt32(data, entryPos + 8, littleEndian);

                switch (tag)
                {
                    case 0x0112 when isFirstIfd && count == 1: // Orientation
                        ifd0Orientation = ReadInlineUInt16(data, entryPos + 8, type, littleEndian);
                        break;

                    case 0x0103 when count == 1: // Compression
                        compression = ReadInlineUInt16(data, entryPos + 8, type, littleEndian);
                        break;

                    case 0x0201 when count == 1: // JPEGInterchangeFormat
                        jpegOffset = valueOrOffset;
                        break;

                    case 0x0202 when count == 1: // JPEGInterchangeFormatLength
                        jpegLength = valueOrOffset;
                        break;

                    case 0x0111 when count == 1: // StripOffsets (single-strip embedded JPEG)
                        stripOffset = valueOrOffset;
                        break;

                    case 0x0117 when count == 1: // StripByteCounts
                        stripLength = valueOrOffset;
                        break;

                    case 0x8769 when count == 1: // ExifIFDPointer
                        if (valueOrOffset >= 8 && valueOrOffset < (uint)data.Length)
                            queue.Enqueue(valueOrOffset);
                        break;

                    case 0x014A: // SubIFDs
                        EnqueueOffsetList(data, count, valueOrOffset, littleEndian, queue);
                        break;
                }
            }

            isFirstIfd = false;

            if (jpegOffset.HasValue && jpegLength.HasValue)
            {
                ConsiderCandidate(data, jpegOffset.Value, jpegLength.Value, ref bestSlice);
            }
            else if ((compression == 6 || compression == 7) && stripOffset.HasValue && stripLength.HasValue)
            {
                ConsiderCandidate(data, stripOffset.Value, stripLength.Value, ref bestSlice);
            }

            var nextIfdOffset = ReadUInt32(data, (int)nextIfdFieldPos, littleEndian);
            if (nextIfdOffset >= 8 && nextIfdOffset < (uint)data.Length)
                queue.Enqueue(nextIfdOffset);
        }

        if (bestSlice.Length > 0)
            return true;

        return TryScanLargestJpegSegment(data, out bestSlice);
    }

    private static void EnqueueOffsetList(
        byte[] data,
        uint count,
        uint valueOrOffset,
        bool littleEndian,
        Queue<uint> queue)
    {
        if (count == 0 || count > 16)
            return;

        if (count == 1)
        {
            if (valueOrOffset >= 8 && valueOrOffset < (uint)data.Length)
                queue.Enqueue(valueOrOffset);
            return;
        }

        var listStart = (long)valueOrOffset;
        if (listStart < 8 || listStart + count * 4 > data.Length)
            return;

        for (var i = 0; i < count; i++)
        {
            var subOffset = ReadUInt32(data, (int)(listStart + i * 4), littleEndian);
            if (subOffset >= 8 && subOffset < (uint)data.Length)
                queue.Enqueue(subOffset);
        }
    }

    private static void ConsiderCandidate(byte[] data, uint offset, uint length, ref ByteSlice bestSlice)
    {
        if (length < 128 || (long)offset + length > data.Length)
            return;

        var start = (int)offset;
        if (data[start] != 0xFF || data[start + 1] != 0xD8 || data[start + 2] != 0xFF)
            return;

        if ((int)length > bestSlice.Length)
            bestSlice = new ByteSlice(start, (int)length);
    }

    private static bool TryScanLargestJpegSegment(byte[] data, out ByteSlice bestSlice)
    {
        bestSlice = default;
        var i = 0;
        var limit = data.Length - 4;

        while (i < limit)
        {
            if (data[i] == 0xFF && data[i + 1] == 0xD8 && data[i + 2] == 0xFF &&
                (data[i + 3] == 0xE0 || data[i + 3] == 0xE1 || data[i + 3] == 0xDB || data[i + 3] == 0xC0))
            {
                var start = i;
                var end = FindJpegEnd(data, start);

                if (end > start)
                {
                    var len = end - start;
                    if (len >= 1024 && len > bestSlice.Length)
                        bestSlice = new ByteSlice(start, len);
                    i = end;
                    continue;
                }
            }
            i++;
        }

        return bestSlice.Length > 0;
    }

    private static int FindJpegEnd(byte[] data, int start)
    {
        if (start < 0 || start + 4 > data.Length || data[start] != 0xFF || data[start + 1] != 0xD8)
            return -1;

        var pos = start + 2;
        while (pos < data.Length)
        {
            if (data[pos] != 0xFF)
                return -1;

            while (pos < data.Length && data[pos] == 0xFF)
                pos++;

            if (pos >= data.Length)
                return -1;

            var marker = data[pos++];
            if (marker == 0xD9)
                return pos;

            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                continue;

            if (marker == 0x00 || marker == 0xD8)
                return -1;

            if (pos + 2 > data.Length)
                return -1;

            var segLen = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
            if (segLen < 2 || pos + segLen > data.Length)
                return -1;

            pos += segLen;

            if (marker == 0xDA)
            {
                while (pos < data.Length - 1)
                {
                    if (data[pos] != 0xFF)
                    {
                        pos++;
                        continue;
                    }

                    var ffStart = pos;
                    var nextPos = pos + 1;
                    while (nextPos < data.Length && data[nextPos] == 0xFF)
                        nextPos++;

                    if (nextPos >= data.Length)
                        return -1;

                    var nextByte = data[nextPos];
                    if (nextByte == 0x00 && nextPos == ffStart + 1)
                    {
                        pos = nextPos + 1;
                        continue;
                    }

                    if (nextByte >= 0xD0 && nextByte <= 0xD7)
                    {
                        pos = nextPos + 1;
                        continue;
                    }

                    pos = nextPos - 1;
                    break;
                }

                if (pos >= data.Length - 1)
                    return -1;
            }
        }

        return -1;
    }

    private static ushort ReadUInt16(byte[] data, int offset, bool littleEndian)
        => littleEndian
            ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2))
            : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2));

    private static uint ReadUInt32(byte[] data, int offset, bool littleEndian)
        => littleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4))
            : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));

    private static ushort ReadInlineUInt16(byte[] data, int offset, ushort tiffType, bool littleEndian)
        => tiffType == 3
            ? ReadUInt16(data, offset, littleEndian)
            : (ushort)ReadUInt32(data, offset, littleEndian);
}
