using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Picme.Data;

namespace Picme.Services;

public sealed record AlbumCardDto(
    Guid Id,
    string Title,
    string Slug,
    string AccessToken,
    bool HasPin,
    string OwnerUserId,
    string OwnerDisplayName,
    MemberRole Role,
    int PhotoCount,
    DateTime CreatedAt,
    DateTime ExpiresAt,
    List<Guid> PreviewPhotoIds);

public sealed record PhotoItemDto(
    Guid Id,
    Guid AlbumId,
    string? UploaderUserId,
    string? UploaderGuestId,
    string UploaderName,
    string QuotaChargedUserId,
    string QuotaChargedLabel,
    string OriginalFileName,
    string ContentType,
    long FileSizeBytes,
    bool IsProcessed,
    int FaceCount,
    DateTime UploadedAt);

public sealed partial class AlbumService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IStorageService _storage;
    private readonly QuotaService _quota;
    private readonly ILogger<AlbumService> _logger;
    private readonly PasswordHasher<Album> _pinHasher = new();

    public AlbumService(
        IDbContextFactory<AppDbContext> dbFactory,
        IStorageService storage,
        QuotaService quota,
        ILogger<AlbumService> logger)
    {
        _dbFactory = dbFactory;
        _storage = storage;
        _quota = quota;
        _logger = logger;
    }

    public async Task<Album> CreateAlbumAsync(string ownerUserId, string title, string? pin, CancellationToken ct = default)
    {
        var trimmedTitle = title.Trim();
        if (string.IsNullOrWhiteSpace(trimmedTitle))
            throw new ArgumentException("Album title is required.");

        string? pinHash = null;
        if (!string.IsNullOrWhiteSpace(pin))
        {
            var trimmedPin = pin.Trim();
            if (trimmedPin.Length != 4 || !trimmedPin.All(char.IsDigit))
                throw new ArgumentException("PIN must be exactly 4 digits.");
            pinHash = _pinHasher.HashPassword(new Album(), trimmedPin);
        }

        var now = DateTime.UtcNow;
        var album = new Album
        {
            Id = Guid.NewGuid(),
            OwnerUserId = ownerUserId,
            Title = trimmedTitle,
            Slug = GenerateUniqueSlug(trimmedTitle),
            AccessToken = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(24)),
            PinHash = pinHash,
            CreatedAt = now,
            ExpiresAt = now.AddDays(30)
        };

        var member = new AlbumMember
        {
            Id = Guid.NewGuid(),
            AlbumId = album.Id,
            UserId = ownerUserId,
            Role = MemberRole.Owner,
            JoinedAt = now
        };

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.Albums.Add(album);
        db.AlbumMembers.Add(member);
        await db.SaveChangesAsync(ct);

        return album;
    }

    public bool VerifyPin(Album album, string pin)
    {
        if (string.IsNullOrEmpty(album.PinHash)) return true;
        var res = _pinHasher.VerifyHashedPassword(album, album.PinHash, pin.Trim());
        return res != PasswordVerificationResult.Failed;
    }

    public async Task<List<AlbumCardDto>> GetUserAlbumsAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;

        var memberships = await db.AlbumMembers
            .AsNoTracking()
            .Where(m => m.UserId == userId && m.Album != null && m.Album.ExpiresAt > now)
            .Include(m => m.Album!)
                .ThenInclude(a => a.OwnerUser)
            .OrderByDescending(m => m.Album!.CreatedAt)
            .ToListAsync(ct);

        var albumIds = memberships.Select(m => m.AlbumId).ToList();

        var photoStats = await db.Photos
            .AsNoTracking()
            .Where(p => albumIds.Contains(p.AlbumId))
            .OrderByDescending(p => p.UploadedAt)
            .Select(p => new { p.AlbumId, p.Id })
            .ToListAsync(ct);

        var grouped = photoStats.GroupBy(p => p.AlbumId).ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToList());

        return memberships.Select(m =>
        {
            var a = m.Album!;
            grouped.TryGetValue(a.Id, out var ids);
            ids ??= new List<Guid>();
            return new AlbumCardDto(
                a.Id,
                a.Title,
                a.Slug,
                a.AccessToken,
                !string.IsNullOrEmpty(a.PinHash),
                a.OwnerUserId,
                a.OwnerUser?.DisplayName ?? "Host",
                m.Role,
                ids.Count,
                a.CreatedAt,
                a.ExpiresAt,
                ids.Take(3).ToList());
        }).ToList();
    }

    public async Task EnsureContributorMembershipAsync(Guid albumId, string userId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var exists = await db.AlbumMembers.AnyAsync(m => m.AlbumId == albumId && m.UserId == userId, ct);
        if (exists) return;

        db.AlbumMembers.Add(new AlbumMember
        {
            Id = Guid.NewGuid(),
            AlbumId = albumId,
            UserId = userId,
            Role = MemberRole.Contributor,
            JoinedAt = DateTime.UtcNow
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Ignore race on unique (AlbumId, UserId)
        }
    }

    public async Task<bool> DeleteAlbumAsync(Guid albumId, string requestingUserId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var album = await db.Albums.FirstOrDefaultAsync(a => a.Id == albumId, ct);
        if (album is null || album.OwnerUserId != requestingUserId)
            return false;

        await DeleteAlbumInternalAsync(db, album, ct);
        return true;
    }

    public sealed record DeletePhotoResult(bool Deleted, bool NotFound, bool Forbidden, long RefundedBytes, string? FileName);

    public async Task<DeletePhotoResult> DeletePhotoAsync(
        Guid albumId,
        Guid photoId,
        string? requestingUserId,
        bool isAlbumOwner,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var photo = await db.Photos.FirstOrDefaultAsync(p => p.Id == photoId && p.AlbumId == albumId, ct);
        if (photo is null)
            return new DeletePhotoResult(false, true, false, 0, null);

        var canDelete = isAlbumOwner || (!string.IsNullOrEmpty(requestingUserId) && photo.UploaderUserId == requestingUserId);
        if (!canDelete)
            return new DeletePhotoResult(false, false, true, 0, null);

        var storageKey = photo.StorageKey;
        var thumbKey = photo.ThumbnailKey;
        var chargedUserId = photo.QuotaChargedUserId;
        var fileSizeBytes = photo.FileSizeBytes;
        var originalFileName = photo.OriginalFileName;

        db.Photos.Remove(photo);
        await db.SaveChangesAsync(ct);

        try
        {
            await _storage.DeleteOriginalAsync(storageKey, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete original photo blob {StorageKey} for photo {PhotoId}", storageKey, photoId);
        }

        try
        {
            await _storage.DeleteThumbnailAsync(thumbKey, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete thumbnail blob {ThumbnailKey} for photo {PhotoId}", thumbKey, photoId);
        }

        await _quota.ReleaseAsync(chargedUserId, fileSizeBytes, CancellationToken.None);

        return new DeletePhotoResult(true, false, false, fileSizeBytes, originalFileName);
    }

    public async Task DeleteAlbumInternalAsync(AppDbContext db, Album album, CancellationToken ct = default)
    {
        var photos = await db.Photos
            .Where(p => p.AlbumId == album.Id)
            .Select(p => new { p.StorageKey, p.ThumbnailKey, p.QuotaChargedUserId, p.FileSizeBytes })
            .ToListAsync(ct);

        db.Albums.Remove(album);
        await db.SaveChangesAsync(ct);

        foreach (var p in photos)
        {
            try
            {
                await _storage.DeleteOriginalAsync(p.StorageKey, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete original blob {StorageKey} during album {AlbumId} cleanup", p.StorageKey, album.Id);
            }

            try
            {
                await _storage.DeleteThumbnailAsync(p.ThumbnailKey, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete thumbnail blob {ThumbnailKey} during album {AlbumId} cleanup", p.ThumbnailKey, album.Id);
            }
        }

        foreach (var g in photos.GroupBy(p => p.QuotaChargedUserId))
        {
            var total = g.Sum(x => x.FileSizeBytes);
            try
            {
                await _quota.ReleaseAsync(g.Key, total, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to release {Bytes} bytes of quota for user {UserId} during album {AlbumId} cleanup", total, g.Key, album.Id);
            }
        }
    }

    public async Task<List<PhotoItemDto>> GetAlbumPhotosAsync(Guid albumId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Photos
            .AsNoTracking()
            .Where(p => p.AlbumId == albumId)
            .Include(p => p.QuotaChargedUser)
            .OrderByDescending(p => p.UploadedAt)
            .ToListAsync(ct);

        return rows.Select(p => new PhotoItemDto(
            p.Id,
            p.AlbumId,
            p.UploaderUserId,
            p.UploaderGuestId,
            p.UploaderName,
            p.QuotaChargedUserId,
            p.UploaderUserId is not null
                ? $"{p.QuotaChargedUser?.DisplayName ?? p.UploaderName}'s Storage"
                : "Host Storage (Guest)",
            p.OriginalFileName,
            p.ContentType,
            p.FileSizeBytes,
            p.IsProcessed,
            p.FaceCount,
            p.UploadedAt)).ToList();
    }

    private static string GenerateUniqueSlug(string title)
    {
        var lower = title.ToLowerInvariant();
        var kebab = NonAlnumRegex().Replace(lower, "-").Trim('-');
        if (string.IsNullOrEmpty(kebab)) kebab = "outing";
        if (kebab.Length > 48) kebab = kebab[..48].Trim('-');

        const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
        Span<char> suffix = stackalloc char[6];
        for (int i = 0; i < suffix.Length; i++)
        {
            suffix[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }
        return $"{kebab}-{new string(suffix)}";
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonAlnumRegex();
}
