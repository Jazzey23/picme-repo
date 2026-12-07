using Microsoft.EntityFrameworkCore;
using Picme.Data;

namespace Picme.Services;

public sealed class QuotaService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;

    public QuotaService(IDbContextFactory<AppDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    /// <summary>
    /// Atomically reserves storage bytes for the target user if within StorageLimitBytes.
    /// </summary>
    public async Task<bool> TryReserveAsync(string userId, long bytes, CancellationToken ct = default)
    {
        if (bytes < 0) return false;
        if (bytes == 0) return true;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Users
            .Where(u => u.Id == userId && u.StorageUsedBytes + bytes <= u.StorageLimitBytes)
            .ExecuteUpdateAsync(s => s.SetProperty(
                u => u.StorageUsedBytes,
                u => u.StorageUsedBytes + bytes), ct);

        return rows == 1;
    }

    public async Task ReleaseAsync(string userId, long bytes, CancellationToken ct = default)
    {
        if (bytes <= 0) return;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await db.Users
            .Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(
                u => u.StorageUsedBytes,
                u => u.StorageUsedBytes > bytes ? u.StorageUsedBytes - bytes : 0L), ct);
    }

    public async Task<(long UsedBytes, long LimitBytes)> GetQuotaAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var info = await db.Users
            .Where(u => u.Id == userId)
            .Select(u => new { u.StorageUsedBytes, u.StorageLimitBytes })
            .FirstOrDefaultAsync(ct);

        return info is null ? (0L, 2_147_483_648L) : (info.StorageUsedBytes, info.StorageLimitBytes);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1_073_741_824L)
            return $"{bytes / 1_073_741_824.0:0.##} GB";
        if (bytes >= 1_048_576L)
            return $"{bytes / 1_048_576.0:0.#} MB";
        if (bytes >= 1024L)
            return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes} B";
    }
}
