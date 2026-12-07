using SixLabors.ImageSharp;

namespace Picme.Services;

public sealed class ImageDimensionsExceededException(string message) : Exception(message);

public static class ImageSafety
{
    public const int MaxDimension = 12_000;
    public const long MaxPixels = 60_000_000L;

    public static async Task EnsureValidDimensionsAsync(Stream stream, CancellationToken ct = default)
    {
        if (stream.CanSeek)
            stream.Position = 0;

        try
        {
            var info = await Image.IdentifyAsync(stream, ct);
            if (info is null)
                return;

            if (info.Width <= 0 ||
                info.Height <= 0 ||
                info.Width > MaxDimension ||
                info.Height > MaxDimension ||
                (long)info.Width * info.Height > MaxPixels)
            {
                throw new ImageDimensionsExceededException(
                    $"Image resolution ({info.Width}x{info.Height}) exceeds the maximum supported limit ({MaxDimension}px / 60 MP).");
            }
        }
        catch (UnknownImageFormatException)
        {
            // Let format detection / fallback converter handle unknown formats
        }
        finally
        {
            if (stream.CanSeek)
                stream.Position = 0;
        }
    }
}
