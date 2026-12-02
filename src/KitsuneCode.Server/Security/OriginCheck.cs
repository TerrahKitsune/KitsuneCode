namespace KitsuneCode.Server.Security;

/// <summary>
/// Refuses requests that a web page on another origin sends. CORS alone would only hide the response from that page;
/// the request itself would still run.
/// </summary>
internal sealed class OriginCheck(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        string? origin = context.Request.Headers.Origin;
        if (origin is null || IsSameOrigin(origin, context.Request))
        {
            return next(context);
        }

        return Results.Problem($"Requests from origin {origin} are not allowed.", statusCode: StatusCodes.Status403Forbidden)
            .ExecuteAsync(context);
    }

    private static bool IsSameOrigin(string origin, HttpRequest request) =>
        string.Equals(origin, $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
}
