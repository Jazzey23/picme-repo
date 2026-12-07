using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Picme.Data;

namespace Picme.Services;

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
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IDataProtector _unlockProtector;

    public AlbumAccessService(IDbContextFactory<AppDbContext> dbFactory, IDataProtectionProvider dataProtection)
    {
        _dbFactory = dbFactory;
        _unlockProtector = dataProtection.CreateProtector("Picme.AlbumUnlock");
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
