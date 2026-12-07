using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Picme.Data;
using Picme.Services;

namespace Picme.Endpoints;

public sealed record CreateAlbumRequest(string Title, string? Pin);
public sealed record UnlockAlbumRequest(string Pin);

public static class AlbumEndpoints
{
    public static void MapAlbumEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/albums");

        group.MapGet("/", async (HttpContext http, AlbumService albumService, CancellationToken ct) =>
        {
            var userId = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Results.Unauthorized();

            var albums = await albumService.GetUserAlbumsAsync(userId, ct);
            return Results.Ok(albums);
        }).RequireAuthorization();

        group.MapPost("/", async (
            HttpContext http,
            [FromBody] CreateAlbumRequest request,
            AlbumService albumService,
            CancellationToken ct) =>
        {
            var userId = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Results.Unauthorized();

            try
            {
                var album = await albumService.CreateAlbumAsync(userId, request.Title, request.Pin, ct);
                var url = $"/album/{album.Slug}?t={Uri.EscapeDataString(album.AccessToken)}";
                return Results.Created(url, new
                {
                    id = album.Id,
                    slug = album.Slug,
                    accessToken = album.AccessToken,
                    url
                });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireAuthorization();

        group.MapDelete("/{id:guid}", async (
            Guid id,
            HttpContext http,
            AlbumService albumService,
            CancellationToken ct) =>
        {
            var userId = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Results.Unauthorized();

            var deleted = await albumService.DeleteAlbumAsync(id, userId, ct);
            return deleted ? Results.NoContent() : Results.NotFound();
        }).RequireAuthorization();

        group.MapPost("/{id:guid}/unlock", async (
            Guid id,
            HttpContext http,
            [FromBody] UnlockAlbumRequest request,
            IDbContextFactory<AppDbContext> dbFactory,
            AlbumService albumService,
            AlbumAccessService accessService,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var album = await db.Albums.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);
            if (album is null) return Results.NotFound();
            if (album.ExpiresAt <= DateTime.UtcNow) return Results.StatusCode(StatusCodes.Status410Gone);

            var userId = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
            var isMember = !string.IsNullOrEmpty(userId) &&
                           (album.OwnerUserId == userId ||
                            await db.AlbumMembers.AnyAsync(m => m.AlbumId == album.Id && m.UserId == userId, ct));

            var token = http.Request.Headers["X-Album-Token"].FirstOrDefault()
                        ?? http.Request.Query["t"].FirstOrDefault();

            if (!isMember && !AlbumAccessService.TokensMatch(album.AccessToken, token))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            if (!albumService.VerifyPin(album, request.Pin ?? string.Empty))
                return Results.Json(new { error = "invalid_pin", message = "Incorrect 4-digit PIN." }, statusCode: StatusCodes.Status401Unauthorized);

            var unlock = accessService.CreateUnlockProof(album.Id);
            return Results.Ok(new { unlock });
        });
    }
}
