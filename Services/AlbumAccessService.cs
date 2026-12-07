using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Picme.Data;

namespace Picme.Services;

public enum PinVerifyStatus
{
    Success,
    InvalidPin,
    RateLimited
}

public sealed record AlbumAccessResult(
    bool Allowed,
    int StatusCode,
    string? ErrorMessage,
    string? CurrentUserId,
    bool IsMember,
    bool IsOwner,
    bool NeedsPin);

public sealed class AlbumAccessService
{
    private static readonly TimeSpan PinAttemptWindow = TimeSpan.FromMinutes(5);
    private const int MaxClientAttempts = 5;
    private const int MaxAlbumAttempts = 20;
    private const int MaxTrackedBuckets = 4096;

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly AlbumService _albumService;
    private readonly IDataProtector _unlockProtector;
    private readonly ConcurrentDictionary<string, AttemptBucket> _pinAttempts = new(StringComparer.Ordinal);

    public AlbumAccessService(
        IDbContextFactory<AppDbContext> dbFactory,
        AlbumService albumService,
        IDataProtectionProvider dataProtection)
    {
        _dbFactory = dbFactory;
        _albumService = albumService;
        _unlockProtector = dataProtection.CreateProtector("Picme.AlbumUnlock");
    }

    public PinVerifyStatus TryVerifyPin(Album album, string pin, string clientKey)
    {
        if (string.IsNullOrEmpty(album.PinHash))
            return PinVerifyStatus.Success;

        var now = DateTime.UtcNow;
        var normalizedClient = string.IsNullOrWhiteSpace(clientKey) ? "anonymous" : clientKey;
        var clientBucketKey = $"c:{album.Id:N}:{normalizedClient}";
        var albumBucketKey = $"a:{album.Id:N}";

        if (IsLimitExceeded(clientBucketKey, MaxClientAttempts, now) ||
            IsLimitExceeded(albumBucketKey, MaxAlbumAttempts, now))
        {
            return PinVerifyStatus.RateLimited;
        }

        if (_albumService.VerifyPin(album, pin))
        {
            _pinAttempts.TryRemove(clientBucketKey, out _);
            return PinVerifyStatus.Success;
        }

        RecordFailedAttempt(clientBucketKey, now);
        RecordFailedAttempt(albumBucketKey, now);
        PruneExpiredBucketsIfNeeded(now);
        return PinVerifyStatus.InvalidPin;
    }

    private bool IsLimitExceeded(string key, int limit, DateTime now)
    {
        if (!_pinAttempts.TryGetValue(key, out var bucket))
            return false;

        lock (bucket.Sync)
        {
            PruneBucket(bucket, now);
            return bucket.Timestamps.Count >= limit;
        }
    }

    private void RecordFailedAttempt(string key, DateTime now)
    {
        var bucket = _pinAttempts.GetOrAdd(key, static _ => new AttemptBucket());
        lock (bucket.Sync)
        {
            PruneBucket(bucket, now);
            bucket.Timestamps.Add(now);
        }
    }

    private static void PruneBucket(AttemptBucket bucket, DateTime now)
    {
        var cutoff = now - PinAttemptWindow;
        bucket.Timestamps.RemoveAll(t => t < cutoff);
    }

    private void PruneExpiredBucketsIfNeeded(DateTime now)
    {
        if (_pinAttempts.Count <= MaxTrackedBuckets)
            return;

        foreach (var kvp in _pinAttempts)
        {
            bool empty;
            lock (kvp.Value.Sync)
            {
                PruneBucket(kvp.Value, now);
                empty = kvp.Value.Timestamps.Count == 0;
            }
            if (empty)
            {
                _pinAttempts.TryRemove(kvp.Key, out _);
            }
        }
    }

    private sealed class AttemptBucket
    {
        public object Sync { get; } = new();
        public List<DateTime> Timestamps { get; } = new();
    }

    public string CreateUnlockProof(Guid albumId)
    {
        return _unlockProtector.Protect(albumId.ToString("N"));
    }

    public bool ValidateUnlockProof(Guid albumId, string? proof)
    {
        if (string.IsNullOrWhiteSpace(proof)) return false;
        try
        {
            var raw = _unlockProtector.Unprotect(proof);
            return string.Equals(raw, albumId.ToString("N"), StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public static bool TokensMatch(string expectedToken, string? providedToken)
    {
        if (string.IsNullOrEmpty(expectedToken) || string.IsNullOrEmpty(providedToken))
            return false;

        var a = Encoding.UTF8.GetBytes(expectedToken);
        var b = Encoding.UTF8.GetBytes(providedToken);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    public async Task<AlbumAccessResult> AuthorizeAsync(
        HttpContext httpContext,
        Album album,
        string? tokenOverride = null,
        string? unlockOverride = null,
        CancellationToken ct = default)
    {
        if (album.ExpiresAt <= DateTime.UtcNow)
        {
            return new AlbumAccessResult(false, StatusCodes.Status410Gone, "This album has expired.", null, false, false, false);
        }

        var userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var isOwner = !string.IsNullOrEmpty(userId) && album.OwnerUserId == userId;

        var isMember = isOwner;
        if (!isMember && !string.IsNullOrEmpty(userId))
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            isMember = await db.AlbumMembers.AnyAsync(m => m.AlbumId == album.Id && m.UserId == userId, ct);
        }

        var token = tokenOverride
                    ?? httpContext.Request.Headers["X-Album-Token"].FirstOrDefault()
                    ?? httpContext.Request.Query["t"].FirstOrDefault();

        var hasValidToken = TokensMatch(album.AccessToken, token);

        if (!hasValidToken && !isMember)
        {
            return new AlbumAccessResult(false, StatusCodes.Status403Forbidden, "Invalid or missing album invite token.", userId, false, false, false);
        }

        if (!string.IsNullOrEmpty(album.PinHash) && !isMember)
        {
            var unlock = unlockOverride
                         ?? httpContext.Request.Headers["X-Album-Unlock"].FirstOrDefault()
                         ?? httpContext.Request.Query["u"].FirstOrDefault();

            if (!ValidateUnlockProof(album.Id, unlock))
            {
                return new AlbumAccessResult(false, StatusCodes.Status403Forbidden, "PIN unlock required.", userId, false, false, true);
            }
        }

        return new AlbumAccessResult(true, StatusCodes.Status200OK, null, userId, isMember, isOwner, false);
    }
}
