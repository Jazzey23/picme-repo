using System.Runtime.InteropServices;
using Microsoft.EntityFrameworkCore;
using Picme.Data;

namespace Picme.Services;

public sealed class FaceIndexingWorker : BackgroundService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IStorageService _storage;
    private readonly FaceRecognitionService _faceService;
    private readonly IFaceIndexingQueue _queue;
    private readonly ILogger<FaceIndexingWorker> _logger;

    public FaceIndexingWorker(
        IDbContextFactory<AppDbContext> dbFactory,
        IStorageService storage,
        FaceRecognitionService faceService,
        IFaceIndexingQueue queue,
        ILogger<FaceIndexingWorker> logger)
    {
        _dbFactory = dbFactory;
        _storage = storage;
        _faceService = faceService;
        _queue = queue;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _faceService.WarmupAsync(stoppingToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to warm up face recognition models on startup.");
        }

        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(stoppingToken);
            var pendingIds = await db.Photos
                .AsNoTracking()
                .Where(p => !p.IsProcessed)
                .Select(p => p.Id)
                .ToListAsync(stoppingToken);

            foreach (var id in pendingIds)
            {
                await _queue.EnqueueAsync(id, stoppingToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to re-enqueue unprocessed photos on startup.");
        }

        await foreach (var photoId in _queue.DequeueAllAsync(stoppingToken))
        {
            try
            {
                await ProcessPhotoAsync(photoId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error indexing faces for photo {PhotoId}", photoId);
                await MarkProcessedZeroFacesAsync(photoId, stoppingToken);
            }
        }
    }

    private async Task ProcessPhotoAsync(Guid photoId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var photo = await db.Photos.FirstOrDefaultAsync(p => p.Id == photoId, ct);
        if (photo is null || photo.IsProcessed) return;

        List<(float[] Embedding, float Confidence)> extracted;
        await using (var stream = await _storage.OpenOriginalReadAsync(photo.StorageKey, ct))
        {
            if (stream is null)
            {
                photo.FaceCount = 0;
                photo.IsProcessed = true;
                await db.SaveChangesAsync(ct);
                return;
            }

            extracted = await _faceService.ExtractAsync(stream, ct);
        }

        foreach (var (embedding, confidence) in extracted)
        {
            db.PhotoFaces.Add(new PhotoFace
            {
                Id = Guid.NewGuid(),
                PhotoId = photo.Id,
                AlbumId = photo.AlbumId,
                EmbeddingBytes = MemoryMarshal.AsBytes(embedding.AsSpan()).ToArray(),
                Confidence = confidence
            });
        }

        photo.FaceCount = extracted.Count;
        photo.IsProcessed = true;
        await db.SaveChangesAsync(ct);
    }

    private async Task MarkProcessedZeroFacesAsync(Guid photoId, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await db.Photos
                .Where(p => p.Id == photoId && !p.IsProcessed)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.FaceCount, 0)
                    .SetProperty(p => p.IsProcessed, true), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to mark photo {PhotoId} as processed after error.", photoId);
        }
    }
}
