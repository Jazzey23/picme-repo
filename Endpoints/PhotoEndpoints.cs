using System.IO.Compression;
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
                await albumService.EnsureContributorMembershipAsync(albumId, uploaderUserId, ct);
            }
            else
            {
                chargedUserId = album.OwnerUserId;
                uploaderGuestId = SanitizeText(form["guestId"].FirstOrDefault(), 64) ?? Guid.NewGuid().ToString("N");
                uploaderName = SanitizeText(form["guestName"].FirstOrDefault(), 80) ?? "Guest";
                quotaLabel = "Host Storage (Guest)";
            }

            var createdPhotos = new List<PhotoItemDto>(files.Count);

            foreach (var file in files)
            {
                if (file.Length <= 0)
                    return Results.BadRequest(new { error = $"File '{file.FileName}' is empty." });

                await using var ms = new MemoryStream((int)Math.Min(file.Length, 32 * 1024 * 1024));
                await file.CopyToAsync(ms, ct);
                ms.Position = 0;

                MemoryStream? convertedMs = null;
                try
                {
                    MemoryStream payloadStream;
                    string contentType;
                    string ext;
                    string originalName;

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

                    var fileSize = payloadStream.Length;
                    var reserved = await quota.TryReserveAsync(chargedUserId, fileSize, ct);
                    if (!reserved)
                    {
                        return Results.Json(
                            new { error = "quota_exceeded", message = "Storage quota exceeded (2.0 GB limit)." },
                            statusCode: StatusCodes.Status413PayloadTooLarge);
                    }

                    var photoId = Guid.NewGuid();
                    string? storageKey = null;
                    string? thumbKey = null;

                    try
                    {
                        payloadStream.Position = 0;
                        storageKey = await storage.SaveOriginalAsync(chargedUserId, albumId, photoId, ext, payloadStream, ct);

                        payloadStream.Position = 0;
                        thumbKey = await storage.SaveThumbnailAsync(albumId, photoId, payloadStream, ct);

                        var photo = new Photo
                        {
                            Id = photoId,
                            AlbumId = albumId,
                            UploaderUserId = uploaderUserId,
                            UploaderGuestId = uploaderGuestId,
                            UploaderName = uploaderName,
                            QuotaChargedUserId = chargedUserId,
                            StorageKey = storageKey,
                            ThumbnailKey = thumbKey,
                            OriginalFileName = originalName,
                            ContentType = contentType,
                            FileSizeBytes = fileSize,
                            IsProcessed = false,
                            FaceCount = 0,
                            UploadedAt = DateTime.UtcNow
                        };

                        db.Photos.Add(photo);
                        await db.SaveChangesAsync(ct);

                        await indexingQueue.EnqueueAsync(photo.Id, ct);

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
                    catch
                    {
                        if (storageKey is not null) storage.DeleteOriginal(storageKey);
                        if (thumbKey is not null) storage.DeleteThumbnail(thumbKey);
                        await quota.ReleaseAsync(chargedUserId, fileSize, CancellationToken.None);
                        throw;
                    }
                }
                finally
                {
                    if (convertedMs is not null)
                        await convertedMs.DisposeAsync();
                }
            }

            return Results.Ok(createdPhotos);
        }).DisableAntiforgery();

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

            if (!storage.ThumbnailExists(photo.ThumbnailKey))
                return Results.NotFound();

            var stream = storage.OpenThumbnailRead(photo.ThumbnailKey);
            return Results.File(stream, "image/jpeg", enableRangeProcessing: true);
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

            if (!storage.OriginalExists(photo.StorageKey))
                return Results.NotFound();

            var stream = storage.OpenOriginalRead(photo.StorageKey);
            var downloadName = download == 1 ? photo.OriginalFileName : null;
            return Results.File(stream, photo.ContentType, fileDownloadName: downloadName, enableRangeProcessing: true);
        });

        app.MapDelete("/api/photos/{photoId:guid}", async (
            Guid photoId,
            HttpContext http,
            IDbContextFactory<AppDbContext> dbFactory,
            AlbumAccessService accessService,
            IStorageService storage,
            QuotaService quota,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var photo = await db.Photos
                .Include(p => p.Album)
                .FirstOrDefaultAsync(p => p.Id == photoId, ct);

            if (photo?.Album is null) return Results.NotFound();

            var access = await accessService.AuthorizeAsync(http, photo.Album, ct: ct);
            if (!access.Allowed)
                return Results.Json(new { error = access.ErrorMessage }, statusCode: access.StatusCode);

            var canDelete = access.IsOwner || (!string.IsNullOrEmpty(access.CurrentUserId) && photo.UploaderUserId == access.CurrentUserId);
            if (!canDelete)
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            db.Photos.Remove(photo);
            await db.SaveChangesAsync(ct);

            storage.DeleteOriginal(photo.StorageKey);
            storage.DeleteThumbnail(photo.ThumbnailKey);
            await quota.ReleaseAsync(photo.QuotaChargedUserId, photo.FileSizeBytes, ct);

            return Results.NoContent();
        });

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

            using var ms = new MemoryStream((int)Math.Min(selfieFile.Length, 16 * 1024 * 1024));
            MemoryStream? convertedMs = null;
            try
            {
                await selfieFile.CopyToAsync(ms, ct);
                ms.Position = 0;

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
        }).DisableAntiforgery();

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

            var requestedIds = photoIdsRaw
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty)
                .Where(g => g != Guid.Empty)
                .Distinct()
                .ToList();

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
            http.Response.Headers.ContentDisposition = $"attachment; filename=\"{album.Slug}-picme.zip\"";

            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            await using var zip = new ZipArchive(http.Response.Body, ZipArchiveMode.Create, leaveOpen: true);
            foreach (var photo in photos)
            {
                if (!storage.OriginalExists(photo.StorageKey))
                    continue;

                var entryName = DeduplicateFileName(photo.OriginalFileName, usedNames);
                var entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
                await using var entryStream = entry.Open();
                await using var fileStream = storage.OpenOriginalRead(photo.StorageKey);
                await fileStream.CopyToAsync(entryStream, ct);
            }

            return Results.Empty;
        }).DisableAntiforgery();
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
}
