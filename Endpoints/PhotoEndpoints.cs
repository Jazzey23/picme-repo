using System.IO.Compression;
using System.Net.Http.Headers;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Picme.Data;
using Picme.Services;
using SixLabors.ImageSharp;

namespace Picme.Endpoints;

public static class PhotoEndpoints
{
    private const int MaxFilesPerUploadRequest = 50;
    private const long MaxSelfieBytes = 15L * 1024 * 1024;

    private static readonly Dictionary<string, string> AllowedMimeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/jpeg"] = ".jpg",
        ["image/png"] = ".png",
        ["image/webp"] = ".webp"
    };

    public static void MapPhotoEndpoints(this WebApplication app)
    {
        app.MapPost("/api/albums/{albumId:guid}/photos", async (
            Guid albumId,
            HttpContext http,
            IDbContextFactory<AppDbContext> dbFactory,
            AlbumAccessService accessService,
            AlbumService albumService,
            IStorageService storage,
            QuotaService quota,
            IFaceIndexingQueue indexingQueue,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var album = await db.Albums.AsNoTracking().FirstOrDefaultAsync(a => a.Id == albumId, ct);
            if (album is null) return Results.NotFound(new { error = "Album not found." });

            var access = await accessService.AuthorizeAsync(http, album, ct: ct);
            if (!access.Allowed)
                return Results.Json(new { error = access.ErrorMessage }, statusCode: access.StatusCode);

            if (!http.Request.HasFormContentType)
                return Results.BadRequest(new { error = "Expected multipart/form-data." });

            var form = await http.Request.ReadFormAsync(ct);
            var files = form.Files;
            if (files.Count == 0)
                return Results.BadRequest(new { error = "No files provided." });

            if (files.Count > MaxFilesPerUploadRequest)
                return Results.BadRequest(new { error = "too_many_files", message = $"Maximum {MaxFilesPerUploadRequest} files per request." });

            string chargedUserId;
            string? uploaderUserId = access.CurrentUserId;
            string? uploaderGuestId = null;
            string uploaderName;
            string quotaLabel;

            if (!string.IsNullOrEmpty(uploaderUserId))
            {
                chargedUserId = uploaderUserId;
                var userDisplayName = await db.Users
                    .AsNoTracking()
                    .Where(u => u.Id == uploaderUserId)
                    .Select(u => u.DisplayName)
                    .FirstOrDefaultAsync(ct);

                uploaderName = string.IsNullOrWhiteSpace(userDisplayName) ? "Member" : userDisplayName;
                quotaLabel = $"{uploaderName}'s Storage";
            }
            else
            {
                chargedUserId = album.OwnerUserId;
                uploaderGuestId = SanitizeText(form["guestId"].FirstOrDefault(), 64) ?? Guid.NewGuid().ToString("N");
                uploaderName = SanitizeText(form["guestName"].FirstOrDefault(), 80) ?? "Guest";
                quotaLabel = "Host Storage (Guest)";
            }

            var prepared = new List<PreparedUpload>(files.Count);
            var savedStorageKeys = new List<string>(files.Count);
            var savedThumbKeys = new List<string>(files.Count);

            try
            {
                // Phase 1: Validate and prepare all files before reserving quota or persisting any state.
                foreach (var file in files)
                {
                    if (file.Length <= 0)
                        return Results.BadRequest(new { error = $"File '{file.FileName}' is empty." });

                    var ms = new MemoryStream((int)Math.Min(file.Length, 32 * 1024 * 1024));
                    MemoryStream? convertedMs = null;
                    try
                    {
                        await file.CopyToAsync(ms, ct);
                        ms.Position = 0;

                        MemoryStream payloadStream;
                        string contentType;
                        string ext;
                        string originalName;

                        await ImageSafety.EnsureValidDimensionsAsync(ms, ct);
                        var format = await Image.DetectFormatAsync(ms, ct);
                        if (format is not null && AllowedMimeExtensions.TryGetValue(format.DefaultMimeType, out var allowedExt))
                        {
                            payloadStream = ms;
                            contentType = format.DefaultMimeType;
                            ext = allowedExt;
                            originalName = Path.GetFileName(string.IsNullOrWhiteSpace(file.FileName) ? $"{Guid.NewGuid():N}{ext}" : file.FileName);
                        }
                        else
                        {
                            var fallback = await ImageFallbackConverter.TryConvertToJpegAsync(ms, file.FileName, ct);
                            if (fallback is null)
                            {
                                await ms.DisposeAsync();
                                return Results.Json(
                                    new { error = "unsupported_format", message = $"Unsupported image format for '{file.FileName}'. Could not convert to JPEG." },
                                    statusCode: StatusCodes.Status415UnsupportedMediaType);
                            }

                            convertedMs = fallback.Stream;
                            payloadStream = convertedMs;
                            contentType = fallback.ContentType;
                            ext = fallback.Extension;
                            originalName = fallback.FileName;
                        }

                        await ImageSafety.EnsureValidDimensionsAsync(payloadStream, ct);

                        prepared.Add(new PreparedUpload(
                            Guid.NewGuid(),
                            payloadStream,
                            ms,
                            convertedMs,
                            contentType,
                            ext,
                            originalName,
                            payloadStream.Length));
                    }
                    catch (ImageDimensionsExceededException ex)
                    {
                        await ms.DisposeAsync();
                        if (convertedMs is not null)
                            await convertedMs.DisposeAsync();

                        return Results.Json(
                            new { error = "image_too_large", message = ex.Message },
                            statusCode: StatusCodes.Status400BadRequest);
                    }
                    catch
                    {
                        await ms.DisposeAsync();
                        if (convertedMs is not null)
                            await convertedMs.DisposeAsync();
                        throw;
                    }
                }

                var totalBytes = prepared.Sum(p => p.FileSize);
                var reserved = await quota.TryReserveAsync(chargedUserId, totalBytes, ct);
                if (!reserved)
                {
                    return Results.Json(
                        new { error = "quota_exceeded", message = "Storage quota exceeded (2.0 GB limit)." },
                        statusCode: StatusCodes.Status413PayloadTooLarge);
                }

                if (!string.IsNullOrEmpty(uploaderUserId))
                {
                    await albumService.EnsureContributorMembershipAsync(albumId, uploaderUserId, ct);
                }

                var createdPhotos = new List<PhotoItemDto>(prepared.Count);
                var addedPhotos = new List<Photo>(prepared.Count);

                // Phase 2: Persist blobs and commit database rows atomically for the batch.
                try
                {
                    foreach (var item in prepared)
                    {
                        item.PayloadStream.Position = 0;
                        var storageKey = await storage.SaveOriginalAsync(chargedUserId, albumId, item.PhotoId, item.Ext, item.PayloadStream, ct);
                        savedStorageKeys.Add(storageKey);

                        item.PayloadStream.Position = 0;
                        var thumbKey = await storage.SaveThumbnailAsync(albumId, item.PhotoId, item.PayloadStream, ct);
                        savedThumbKeys.Add(thumbKey);

                        var photo = new Photo
                        {
                            Id = item.PhotoId,
                            AlbumId = albumId,
                            UploaderUserId = uploaderUserId,
                            UploaderGuestId = uploaderGuestId,
                            UploaderName = uploaderName,
                            QuotaChargedUserId = chargedUserId,
                            StorageKey = storageKey,
                            ThumbnailKey = thumbKey,
                            OriginalFileName = item.OriginalName,
                            ContentType = item.ContentType,
                            FileSizeBytes = item.FileSize,
                            IsProcessed = false,
                            FaceCount = 0,
                            UploadedAt = DateTime.UtcNow
                        };

                        db.Photos.Add(photo);
                        addedPhotos.Add(photo);
                    }

                    await db.SaveChangesAsync(ct);
                }
                catch
                {
                    foreach (var storageKey in savedStorageKeys)
                    {
                        try { await storage.DeleteOriginalAsync(storageKey, CancellationToken.None); } catch { }
                    }
                    foreach (var thumbKey in savedThumbKeys)
                    {
                        try { await storage.DeleteThumbnailAsync(thumbKey, CancellationToken.None); } catch { }
                    }
                    await quota.ReleaseAsync(chargedUserId, totalBytes, CancellationToken.None);
                    throw;
                }

                // Phase 3: Post-commit face indexing and response DTO creation.
                foreach (var photo in addedPhotos)
                {
                    try
                    {
                        await indexingQueue.EnqueueAsync(photo.Id, CancellationToken.None);
                    }
                    catch
                    {
                        // Background startup sweep will pick up any unprocessed photo if enqueueing fails.
                    }

                    createdPhotos.Add(new PhotoItemDto(
                        photo.Id,
                        photo.AlbumId,
                        photo.UploaderUserId,
                        photo.UploaderGuestId,
                        photo.UploaderName,
                        photo.QuotaChargedUserId,
                        quotaLabel,
                        photo.OriginalFileName,
                        photo.ContentType,
                        photo.FileSizeBytes,
                        photo.IsProcessed,
                        photo.FaceCount,
                        photo.UploadedAt));
                }

                return Results.Ok(createdPhotos);
            }
            finally
            {
                foreach (var item in prepared)
                {
                    await item.DisposeAsync();
                }
            }
        }).DisableAntiforgery()
          .RequireRateLimiting("upload")
          .AddEndpointFilter<SameOriginEndpointFilter>();

        app.MapGet("/api/photos/{photoId:guid}/thumb", async (
            Guid photoId,
            HttpContext http,
            IDbContextFactory<AppDbContext> dbFactory,
            AlbumAccessService accessService,
            IStorageService storage,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var photo = await db.Photos
                .AsNoTracking()
                .Include(p => p.Album)
                .FirstOrDefaultAsync(p => p.Id == photoId, ct);

            if (photo?.Album is null) return Results.NotFound();

            var access = await accessService.AuthorizeAsync(http, photo.Album, ct: ct);
            if (!access.Allowed)
                return Results.Json(new { error = access.ErrorMessage }, statusCode: access.StatusCode);

            var stream = await storage.OpenThumbnailReadAsync(photo.ThumbnailKey, ct);
            if (stream is null)
                return Results.NotFound();

            http.Response.Headers.CacheControl = "private, no-store";
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.File(stream, "image/jpeg", enableRangeProcessing: stream.CanSeek);
        });

        app.MapGet("/api/photos/{photoId:guid}/full", async (
            Guid photoId,
            [FromQuery] int? download,
            HttpContext http,
            IDbContextFactory<AppDbContext> dbFactory,
            AlbumAccessService accessService,
            IStorageService storage,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var photo = await db.Photos
                .AsNoTracking()
                .Include(p => p.Album)
                .FirstOrDefaultAsync(p => p.Id == photoId, ct);

            if (photo?.Album is null) return Results.NotFound();

            var access = await accessService.AuthorizeAsync(http, photo.Album, ct: ct);
            if (!access.Allowed)
                return Results.Json(new { error = access.ErrorMessage }, statusCode: access.StatusCode);

            var stream = await storage.OpenOriginalReadAsync(photo.StorageKey, ct);
            if (stream is null)
                return Results.NotFound();

            http.Response.Headers.CacheControl = "private, no-store";
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            var downloadName = download == 1 ? photo.OriginalFileName : null;
            return Results.File(stream, photo.ContentType, fileDownloadName: downloadName, enableRangeProcessing: stream.CanSeek);
        });

        app.MapDelete("/api/photos/{photoId:guid}", async (
            Guid photoId,
            HttpContext http,
            IDbContextFactory<AppDbContext> dbFactory,
            AlbumAccessService accessService,
            AlbumService albumService,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var photo = await db.Photos
                .AsNoTracking()
                .Include(p => p.Album)
                .FirstOrDefaultAsync(p => p.Id == photoId, ct);

            if (photo?.Album is null) return Results.NotFound();

            var access = await accessService.AuthorizeAsync(http, photo.Album, ct: ct);
            if (!access.Allowed)
                return Results.Json(new { error = access.ErrorMessage }, statusCode: access.StatusCode);

            var deleteResult = await albumService.DeletePhotoAsync(photo.AlbumId, photo.Id, access.CurrentUserId, access.IsOwner, ct);
            if (deleteResult.NotFound) return Results.NotFound();
            if (deleteResult.Forbidden) return Results.StatusCode(StatusCodes.Status403Forbidden);

            return Results.NoContent();
        }).AddEndpointFilter<SameOriginEndpointFilter>();

        app.MapPost("/api/albums/{albumId:guid}/match-selfie", async (
            Guid albumId,
            HttpContext http,
            IDbContextFactory<AppDbContext> dbFactory,
            AlbumAccessService accessService,
            FaceRecognitionService faceService,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var album = await db.Albums.AsNoTracking().FirstOrDefaultAsync(a => a.Id == albumId, ct);
            if (album is null) return Results.NotFound();

            var access = await accessService.AuthorizeAsync(http, album, ct: ct);
            if (!access.Allowed)
                return Results.Json(new { error = access.ErrorMessage }, statusCode: access.StatusCode);

            if (!http.Request.HasFormContentType)
                return Results.BadRequest(new { error = "Expected multipart/form-data." });

            var form = await http.Request.ReadFormAsync(ct);
            var selfieFile = form.Files.GetFile("selfie") ?? form.Files.FirstOrDefault();
            if (selfieFile is null || selfieFile.Length <= 0)
                return Results.BadRequest(new { error = "Selfie image is required." });

            if (selfieFile.Length > MaxSelfieBytes)
                return Results.Json(
                    new { error = "selfie_too_large", message = "Selfie image must be 15 MB or smaller." },
                    statusCode: StatusCodes.Status413PayloadTooLarge);

            using var ms = new MemoryStream((int)Math.Min(selfieFile.Length, 16 * 1024 * 1024));
            MemoryStream? convertedMs = null;
            try
            {
                await selfieFile.CopyToAsync(ms, ct);
                ms.Position = 0;

                await ImageSafety.EnsureValidDimensionsAsync(ms, ct);

                MemoryStream targetStream = ms;
                var format = await Image.DetectFormatAsync(ms, ct);
                if (format is null || !AllowedMimeExtensions.ContainsKey(format.DefaultMimeType))
                {
                    var fallback = await ImageFallbackConverter.TryConvertToJpegAsync(ms, selfieFile.FileName, ct);
                    if (fallback is null)
                    {
                        return Results.Json(
                            new { error = "unsupported_format", message = "Unsupported selfie image format. Could not convert to JPEG." },
                            statusCode: StatusCodes.Status415UnsupportedMediaType);
                    }

                    convertedMs = fallback.Stream;
                    targetStream = convertedMs;
                }

                targetStream.Position = 0;
                var faces = await faceService.ExtractAsync(targetStream, ct);
                if (faces.Count == 0)
                {
                    return Results.Json(
                        new { error = "no_face", message = "No face detected in your selfie. Try brighter lighting and look straight ahead." },
                        statusCode: StatusCodes.Status422UnprocessableEntity);
                }

                var queryEmbedding = faces.OrderByDescending(f => f.Confidence).First().Embedding;

                var albumFaces = await db.PhotoFaces
                    .AsNoTracking()
                    .Where(f => f.AlbumId == albumId)
                    .Select(f => new { f.PhotoId, f.EmbeddingBytes })
                    .ToListAsync(ct);

                var bestScores = new Dictionary<Guid, float>();
                foreach (var face in albumFaces)
                {
                    if (face.EmbeddingBytes.Length == 0 || face.EmbeddingBytes.Length % sizeof(float) != 0)
                        continue;

                    var candidateSpan = MemoryMarshal.Cast<byte, float>(face.EmbeddingBytes.AsSpan());
                    if (candidateSpan.Length != queryEmbedding.Length)
                        continue;

                    var similarity = TensorPrimitives.CosineSimilarity(queryEmbedding, candidateSpan);
                    if (similarity >= 0.36f)
                    {
                        if (!bestScores.TryGetValue(face.PhotoId, out var prev) || similarity > prev)
                            bestScores[face.PhotoId] = similarity;
                    }
                }

                Array.Clear(queryEmbedding);

                var matches = bestScores
                    .OrderByDescending(kv => kv.Value)
                    .Select(kv => new { photoId = kv.Key, score = kv.Value })
                    .ToList();

                return Results.Ok(matches);
            }
            catch (ImageDimensionsExceededException ex)
            {
                return Results.Json(
                    new { error = "image_too_large", message = ex.Message },
                    statusCode: StatusCodes.Status400BadRequest);
            }
            finally
            {
                if (ms.TryGetBuffer(out var seg) && seg.Array is not null)
                    Array.Clear(seg.Array, seg.Offset, seg.Count);
                if (convertedMs is not null)
                {
                    if (convertedMs.TryGetBuffer(out var convSeg) && convSeg.Array is not null)
                        Array.Clear(convSeg.Array, convSeg.Offset, convSeg.Count);
                    convertedMs.Dispose();
                }
            }
        }).DisableAntiforgery()
          .RequireRateLimiting("selfie")
          .AddEndpointFilter<SameOriginEndpointFilter>();

        app.MapPost("/api/albums/{albumId:guid}/export-zip", async (
            Guid albumId,
            HttpContext http,
            IDbContextFactory<AppDbContext> dbFactory,
            AlbumAccessService accessService,
            IStorageService storage,
            CancellationToken ct) =>
        {
            if (!http.Request.HasFormContentType)
                return Results.BadRequest(new { error = "Expected form submission." });

            var form = await http.Request.ReadFormAsync(ct);
            var tokenOverride = form["t"].FirstOrDefault();
            var unlockOverride = form["u"].FirstOrDefault();
            var photoIdsRaw = form["photoIds"].FirstOrDefault() ?? string.Empty;

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var album = await db.Albums.AsNoTracking().FirstOrDefaultAsync(a => a.Id == albumId, ct);
            if (album is null) return Results.NotFound();

            var access = await accessService.AuthorizeAsync(http, album, tokenOverride, unlockOverride, ct);
            if (!access.Allowed)
                return Results.Json(new { error = access.ErrorMessage }, statusCode: access.StatusCode);

            var rawTokens = photoIdsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var requestedIds = new List<Guid>(rawTokens.Length);
            foreach (var token in rawTokens)
            {
                if (!Guid.TryParse(token, out var parsedId) || parsedId == Guid.Empty)
                {
                    return Results.BadRequest(new
                    {
                        error = "invalid_photo_ids",
                        message = "One or more selected photo IDs are invalid."
                    });
                }
                requestedIds.Add(parsedId);
            }
            requestedIds = requestedIds.Distinct().ToList();

            var photosQuery = db.Photos.AsNoTracking().Where(p => p.AlbumId == albumId);
            if (requestedIds.Count > 0)
                photosQuery = photosQuery.Where(p => requestedIds.Contains(p.Id));

            var photos = await photosQuery.OrderBy(p => p.UploadedAt).ToListAsync(ct);
            if (photos.Count == 0)
                return Results.BadRequest(new { error = "No matching photos selected for export." });

            http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            var syncIoFeature = http.Features.Get<IHttpBodyControlFeature>();
            if (syncIoFeature is not null)
                syncIoFeature.AllowSynchronousIO = true;

            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentType = "application/zip";
            http.Response.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
            {
                FileName = $"{album.Slug}-picme.zip"
            }.ToString();

            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            await using var zip = new ZipArchive(http.Response.Body, ZipArchiveMode.Create, leaveOpen: true);
            foreach (var photo in photos)
            {
                await using var fileStream = await storage.OpenOriginalReadAsync(photo.StorageKey, ct);
                if (fileStream is null)
                    continue;

                var entryName = DeduplicateFileName(photo.OriginalFileName, usedNames);
                var entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
                await using var entryStream = entry.Open();
                await fileStream.CopyToAsync(entryStream, ct);
            }

            return Results.Empty;
        }).DisableAntiforgery()
          .AddEndpointFilter<SameOriginEndpointFilter>();
    }

    private static string DeduplicateFileName(string originalName, HashSet<string> usedNames)
    {
        var safeName = Path.GetFileName(string.IsNullOrWhiteSpace(originalName) ? "photo.jpg" : originalName);
        if (usedNames.Add(safeName))
            return safeName;

        var baseName = Path.GetFileNameWithoutExtension(safeName);
        var ext = Path.GetExtension(safeName);
        var counter = 2;
        while (true)
        {
            var candidate = $"{baseName} ({counter}){ext}";
            if (usedNames.Add(candidate))
                return candidate;
            counter++;
        }
    }

    private static string? SanitizeText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length > maxLength ? trimmed[..maxLength] : trimmed;
    }

    private sealed class PreparedUpload : IAsyncDisposable
    {
        public PreparedUpload(
            Guid photoId,
            MemoryStream payloadStream,
            MemoryStream originalStream,
            MemoryStream? convertedStream,
            string contentType,
            string ext,
            string originalName,
            long fileSize)
        {
            PhotoId = photoId;
            PayloadStream = payloadStream;
            _originalStream = originalStream;
            _convertedStream = convertedStream;
            ContentType = contentType;
            Ext = ext;
            OriginalName = originalName;
            FileSize = fileSize;
        }

        public Guid PhotoId { get; }
        public MemoryStream PayloadStream { get; }
        public string ContentType { get; }
        public string Ext { get; }
        public string OriginalName { get; }
        public long FileSize { get; }

        private readonly MemoryStream _originalStream;
        private readonly MemoryStream? _convertedStream;

        public async ValueTask DisposeAsync()
        {
            await _originalStream.DisposeAsync();
            if (_convertedStream is not null)
                await _convertedStream.DisposeAsync();
        }
    }
}
