namespace Picme.Endpoints;

public sealed class SameOriginEndpointFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var request = context.HttpContext.Request;

        var secFetchSite = request.Headers["Sec-Fetch-Site"].FirstOrDefault();
        if (!string.IsNullOrEmpty(secFetchSite) &&
            !string.Equals(secFetchSite, "same-origin", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(secFetchSite, "none", StringComparison.OrdinalIgnoreCase))
        {
            return Forbidden();
        }

        var origin = request.Headers.Origin.FirstOrDefault();
        if (!string.IsNullOrEmpty(origin))
        {
            if (string.Equals(origin, "null", StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(origin, UriKind.Absolute, out var originUri) ||
                !MatchesRequestOrigin(request, originUri))
            {
                return Forbidden();
            }
        }
        else
        {
            var referer = request.Headers.Referer.FirstOrDefault();
            if (!string.IsNullOrEmpty(referer))
            {
                if (!Uri.TryCreate(referer, UriKind.Absolute, out var refererUri) ||
                    !MatchesRequestOrigin(request, refererUri))
                {
                    return Forbidden();
                }
            }
        }

        return await next(context);
    }

    private static bool MatchesRequestOrigin(HttpRequest request, Uri candidate)
    {
        if (!string.Equals(candidate.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!request.Host.HasValue)
            return false;

        if (!string.Equals(candidate.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase))
            return false;

        var expectedPort = request.Host.Port
                           ?? (string.Equals(request.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? 443 : 80);

        return candidate.Port == expectedPort;
    }

    private static IResult Forbidden()
        => Results.Json(
            new { error = "cross_origin_forbidden", message = "Cross-site requests are not allowed." },
            statusCode: StatusCodes.Status403Forbidden);
}
