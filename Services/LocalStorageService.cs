namespace Picme.Services;

public sealed class LocalStorageService : IStorageService
{
    private readonly string _storageRoot;
    private readonly string _thumbsRoot;

    public LocalStorageService(IWebHostEnvironment env, IConfiguration configuration)
    {
        var configuredRoot = configuration["Storage:LocalPath"];
        if (string.IsNullOrWhiteSpace(configuredRoot))
            configuredRoot = configuration["PICME_DATA_DIR"];

        var appData = string.IsNullOrWhiteSpace(configuredRoot)
            ? Path.Combine(env.ContentRootPath, "App_Data")
            : configuredRoot.Trim();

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

        await using var thumbStream = await ThumbnailGenerator.CreateThumbnailJpegAsync(imageContent, ct);
        await using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await thumbStream.CopyToAsync(fs, ct);

        return relKey.Replace('\\', '/');
    }

    public Task<Stream?> OpenOriginalReadAsync(string storageKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(storageKey))
            return Task.FromResult<Stream?>(null);

        var fullPath = ResolveSafePath(_storageRoot, storageKey);
        if (!File.Exists(fullPath))
            return Task.FromResult<Stream?>(null);

        Stream stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Task.FromResult<Stream?>(stream);
    }

    public Task<Stream?> OpenThumbnailReadAsync(string thumbnailKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(thumbnailKey))
            return Task.FromResult<Stream?>(null);

        var fullPath = ResolveSafePath(_thumbsRoot, thumbnailKey);
        if (!File.Exists(fullPath))
            return Task.FromResult<Stream?>(null);

        Stream stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Task.FromResult<Stream?>(stream);
    }

    public Task DeleteOriginalAsync(string storageKey, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(storageKey))
        {
            var fullPath = ResolveSafePath(_storageRoot, storageKey);
            if (File.Exists(fullPath)) File.Delete(fullPath);
        }
        return Task.CompletedTask;
    }

    public Task DeleteThumbnailAsync(string thumbnailKey, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(thumbnailKey))
        {
            var fullPath = ResolveSafePath(_thumbsRoot, thumbnailKey);
            if (File.Exists(fullPath)) File.Delete(fullPath);
        }
        return Task.CompletedTask;
    }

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
