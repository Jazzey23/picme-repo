using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Processing;

namespace Picme.Services;

public sealed class LocalStorageService : IStorageService
{
    private readonly string _storageRoot;
    private readonly string _thumbsRoot;

    public LocalStorageService(IWebHostEnvironment env)
    {
        var appData = Path.Combine(env.ContentRootPath, "App_Data");
        _storageRoot = Path.GetFullPath(Path.Combine(appData, "storage"));
        _thumbsRoot = Path.GetFullPath(Path.Combine(appData, "thumbs"));
        Directory.CreateDirectory(_storageRoot);
        Directory.CreateDirectory(_thumbsRoot);
    }

    public async Task<string> SaveOriginalAsync(
        string chargedUserId,
        Guid albumId,
        Guid photoId,
        string extension,
        Stream content,
        CancellationToken ct = default)
    {
        var safeExt = extension.StartsWith('.') ? extension.ToLowerInvariant() : $".{extension.ToLowerInvariant()}";
        var relKey = Path.Combine("users", SanitizeSegment(chargedUserId), albumId.ToString("N"), $"{photoId:N}{safeExt}");
        var fullPath = ResolveSafePath(_storageRoot, relKey);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        if (content.CanSeek) content.Position = 0;
        await using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await content.CopyToAsync(fs, ct);

        return relKey.Replace('\\', '/');
    }

    public async Task<string> SaveThumbnailAsync(
        Guid albumId,
        Guid photoId,
        Stream imageContent,
        CancellationToken ct = default)
    {
        var relKey = Path.Combine(albumId.ToString("N"), $"{photoId:N}.jpg");
        var fullPath = ResolveSafePath(_thumbsRoot, relKey);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        if (imageContent.CanSeek) imageContent.Position = 0;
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

        await image.SaveAsJpegAsync(fullPath, new JpegEncoder { Quality = 80 }, ct);
        return relKey.Replace('\\', '/');
    }

    public Stream OpenOriginalRead(string storageKey)
    {
        var fullPath = ResolveSafePath(_storageRoot, storageKey);
        return new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
    }

    public Stream OpenThumbnailRead(string thumbnailKey)
    {
        var fullPath = ResolveSafePath(_thumbsRoot, thumbnailKey);
        return new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
    }

    public void DeleteOriginal(string storageKey)
    {
        if (string.IsNullOrWhiteSpace(storageKey)) return;
        var fullPath = ResolveSafePath(_storageRoot, storageKey);
        if (File.Exists(fullPath)) File.Delete(fullPath);
    }

    public void DeleteThumbnail(string thumbnailKey)
    {
        if (string.IsNullOrWhiteSpace(thumbnailKey)) return;
        var fullPath = ResolveSafePath(_thumbsRoot, thumbnailKey);
        if (File.Exists(fullPath)) File.Delete(fullPath);
    }

    public bool OriginalExists(string storageKey)
        => !string.IsNullOrWhiteSpace(storageKey) && File.Exists(ResolveSafePath(_storageRoot, storageKey));

    public bool ThumbnailExists(string thumbnailKey)
        => !string.IsNullOrWhiteSpace(thumbnailKey) && File.Exists(ResolveSafePath(_thumbsRoot, thumbnailKey));

    private static string ResolveSafePath(string rootFullPath, string relativeKey)
    {
        var combined = Path.GetFullPath(Path.Combine(rootFullPath, relativeKey));
        var normalizedRoot = rootFullPath.EndsWith(Path.DirectorySeparatorChar)
            ? rootFullPath
            : rootFullPath + Path.DirectorySeparatorChar;

        if (!combined.StartsWith(normalizedRoot, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Invalid storage path.");

        return combined;
    }

    private static string SanitizeSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Where(c => !invalid.Contains(c) && c != '.' && c != '/' && c != '\\').ToArray());
        return string.IsNullOrEmpty(cleaned) ? "user" : cleaned;
    }
}
