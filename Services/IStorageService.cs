namespace Picme.Services;

public interface IStorageService
{
    Task<string> SaveOriginalAsync(string chargedUserId, Guid albumId, Guid photoId, string extension, Stream content, CancellationToken ct = default);
    Task<string> SaveThumbnailAsync(Guid albumId, Guid photoId, Stream imageContent, CancellationToken ct = default);
    Task<Stream?> OpenOriginalReadAsync(string storageKey, CancellationToken ct = default);
    Task<Stream?> OpenThumbnailReadAsync(string thumbnailKey, CancellationToken ct = default);
    Task DeleteOriginalAsync(string storageKey, CancellationToken ct = default);
    Task DeleteThumbnailAsync(string thumbnailKey, CancellationToken ct = default);
}
