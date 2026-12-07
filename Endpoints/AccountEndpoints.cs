using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Picme.Data;

namespace Picme.Endpoints;

public static class AccountEndpoints
{
    public static void MapAccountEndpoints(this WebApplication app)
    {
        app.MapPost("/account/logout", async (SignInManager<ApplicationUser> signInManager) =>
        {
            await signInManager.SignOutAsync();
            return Results.LocalRedirect("/");
        });

        app.MapGet("/join", ([FromQuery] string? invite) =>
        {
            if (string.IsNullOrWhiteSpace(invite))
                return Results.LocalRedirect("/?joinError=missing");

            var trimmed = invite.Trim();
            string pathAndQuery;

            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absUri))
            {
                pathAndQuery = absUri.PathAndQuery;
            }
            else
            {
                pathAndQuery = trimmed.StartsWith('/') ? trimmed : $"/{trimmed}";
            }

            var qIdx = pathAndQuery.IndexOf('?');
            var path = qIdx >= 0 ? pathAndQuery[..qIdx] : pathAndQuery;
            var query = qIdx >= 0 ? pathAndQuery[qIdx..] : string.Empty;

            if (!path.StartsWith("/album/", StringComparison.OrdinalIgnoreCase))
                return Results.LocalRedirect("/?joinError=invalid");

            var slug = path["/album/".Length..].Trim('/');
            if (string.IsNullOrWhiteSpace(slug) || slug.Contains('/'))
                return Results.LocalRedirect("/?joinError=invalid");

            var parsed = QueryHelpers.ParseQuery(query);
            if (!parsed.TryGetValue("t", out var token) || string.IsNullOrWhiteSpace(token.ToString()))
                return Results.LocalRedirect("/?joinError=token");

            var target = $"/album/{Uri.EscapeDataString(slug)}?t={Uri.EscapeDataString(token.ToString())}";
            return Results.LocalRedirect(target);
        });
    }
}
