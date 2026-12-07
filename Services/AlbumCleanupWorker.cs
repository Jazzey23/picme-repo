using Microsoft.EntityFrameworkCore;
using Picme.Data;

namespace Picme.Services;

public sealed class AlbumCleanupWorker : BackgroundService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly AlbumService _albumService;
    private readonly ILogger<AlbumCleanupWorker> _logger;

    public AlbumCleanupWorker(
        IDbContextFactory<AppDbContext> dbFactory,
        AlbumService albumService,
        ILogger<AlbumCleanupWorker> logger)
    {
        _dbFactory = dbFactory;
        _albumService = albumService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CleanupExpiredAlbumsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during expired album cleanup.");
            }

            if (!await timer.WaitForNextTickAsync(stoppingToken))
                break;
        }
    }

    private async Task CleanupExpiredAlbumsAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;
        var expired = await db.Albums.Where(a => a.ExpiresAt <= now).ToListAsync(ct);
        if (expired.Count == 0) return;

        foreach (var album in expired)
        {
            _logger.LogInformation("Cleaning up expired album {AlbumId} ({Slug})", album.Id, album.Slug);
            await _albumService.DeleteAlbumInternalAsync(db, album, ct);
        }
    }
}
