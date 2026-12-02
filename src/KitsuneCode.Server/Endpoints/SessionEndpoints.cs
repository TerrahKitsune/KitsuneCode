using KitsuneCode.Core.Control;
using KitsuneCode.Server.Contracts;
using Microsoft.AspNetCore.Http.HttpResults;

namespace KitsuneCode.Server.Endpoints;

internal static class SessionEndpoints
{
    public static void MapSessionEndpoints(this IEndpointRouteBuilder app)
    {
        var sessions = app.MapGroup("/sessions").AddEndpointFilter<SessionErrors>();
        sessions.MapGet("/", List);
        sessions.MapGet("/{id}", Status);
    }

    /// <summary>The live sessions, in one folder or in all of them.</summary>
    private static async Task<Ok<SessionListResponse>> List(string? folder, SessionControl control, CancellationToken cancellationToken)
    {
        var live = await control.ListLiveAsync(folder, cancellationToken);
        return TypedResults.Ok(new SessionListResponse([.. live.Select(SessionStatusResponse.From)]));
    }

    private static async Task<Ok<SessionStatusResponse>> Status(string id, SessionControl control, CancellationToken cancellationToken) =>
        TypedResults.Ok(SessionStatusResponse.From(await control.StatusAsync(id, cancellationToken)));
}
