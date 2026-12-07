using Microsoft.AspNetCore.Identity;

namespace Picme.Data;

public enum MemberRole
{
    Owner,
    Contributor
}

public class ApplicationUser : IdentityUser
{
    public string DisplayName { get; set; } = string.Empty;
    public long StorageLimitBytes { get; set; } = 2_147_483_648L;
    public long StorageUsedBytes { get; set; } = 0L;

    public ICollection<Album> OwnedAlbums { get; set; } = new List<Album>();
    public ICollection<AlbumMember> AlbumMemberships { get; set; } = new List<AlbumMember>();
}

public class Album
{
    public Guid Id { get; set; }
    public string OwnerUserId { get; set; } = string.Empty;
    public ApplicationUser? OwnerUser { get; set; }

    public string Title { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;
    public string? PinHash { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }

    public ICollection<AlbumMember> Members { get; set; } = new List<AlbumMember>();
    public ICollection<Photo> Photos { get; set; } = new List<Photo>();
}

public class AlbumMember
{
    public Guid Id { get; set; }
    public Guid AlbumId { get; set; }
    public Album? Album { get; set; }

    public string UserId { get; set; } = string.Empty;
    public ApplicationUser? User { get; set; }

    public MemberRole Role { get; set; }
    public DateTime JoinedAt { get; set; }
}

public class Photo
{
    public Guid Id { get; set; }
    public Guid AlbumId { get; set; }
    public Album? Album { get; set; }

    public string? UploaderUserId { get; set; }
    public ApplicationUser? UploaderUser { get; set; }

    public string? UploaderGuestId { get; set; }
    public string UploaderName { get; set; } = string.Empty;

    public string QuotaChargedUserId { get; set; } = string.Empty;
    public ApplicationUser? QuotaChargedUser { get; set; }

    public string StorageKey { get; set; } = string.Empty;
    public string ThumbnailKey { get; set; } = string.Empty;
    public string OriginalFileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }

    public bool IsProcessed { get; set; }
    public int FaceCount { get; set; }
    public DateTime UploadedAt { get; set; }

    public ICollection<PhotoFace> Faces { get; set; } = new List<PhotoFace>();
}

public class PhotoFace
{
    public Guid Id { get; set; }
    public Guid PhotoId { get; set; }
    public Photo? Photo { get; set; }

    public Guid AlbumId { get; set; }
    public byte[] EmbeddingBytes { get; set; } = Array.Empty<byte>();
    public float Confidence { get; set; }
}
