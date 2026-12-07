using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Processing;

namespace Picme.Services;

public static class ThumbnailGenerator
{
    public static async Task<MemoryStream> CreateThumbnailJpegAsync(Stream imageContent, CancellationToken ct = default)
    {
        if (imageContent.CanSeek)
            imageContent.Position = 0;

        await ImageSafety.EnsureValidDimensionsAsync(imageContent, ct);
        using var image = await Image.LoadAsync(imageContent, ct);
        image.Mutate(x =>
        {
            x.AutoOrient();
            if (image.Width > 600 || image.Height > 600)
            {
                x.Resize(new ResizeOptions
                {
                    Mode = ResizeMode.Max,
                    Size = new Size(600, 600)
                });
            }
        });

        var output = new MemoryStream();
        try
        {
            await image.SaveAsJpegAsync(output, new JpegEncoder { Quality = 80 }, ct);
            output.Position = 0;
            return output;
        }
        catch
        {
            await output.DisposeAsync();
            throw;
        }
    }
}
