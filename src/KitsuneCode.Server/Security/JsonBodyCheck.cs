namespace KitsuneCode.Server.Security;

/// <summary>Refuses request bodies that aren't JSON, so a plain HTML form can't post to the API.</summary>
internal sealed class JsonBodyCheck(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        bool hasBody = request.ContentLength is > 0 || request.Headers.TransferEncoding.Count > 0;
        if (!hasBody || request.HasJsonContentType())
        {
            return next(context);
        }

        return Results.Problem("Request bodies must be application/json.", statusCode: StatusCodes.Status415UnsupportedMediaType)
            .ExecuteAsync(context);
    }
}
