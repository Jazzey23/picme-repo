namespace Picme.Services;

public interface IStorageService
{
    Task<string> SaveOriginalAsync(string chargedUserId, Guid albumId, Guid photoId, string extension, Stream content, CancellationToken ct = default);
    Task<string> SaveThumbnailAsync(Guid albumId, Guid photoId, Stream imageContent, CancellationToken ct = default);
    Stream OpenOriginalRead(string storageKey);
    Stream OpenThumbnailRead(string thumbnailKey);
    void DeleteOriginal(string storageKey);
    void DeleteThumbnail(string thumbnailKey);
    bool OriginalExists(string storageKey);
    bool ThumbnailExists(string thumbnailKey);
}
