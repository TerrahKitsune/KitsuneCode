using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;

namespace KitsuneCode.Server.Endpoints;

/// <summary>Turns the session errors <see cref="SessionControl"/> throws into problem responses.</summary>
internal sealed class SessionErrors : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (UnknownSessionException e)
        {
            return TypedResults.Problem(e.Message, statusCode: StatusCodes.Status404NotFound);
        }
        catch (SessionException e)
        {
            // Not live, a run in progress, already answered: the session's state doesn't allow it now.
            return TypedResults.Problem(e.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }
}
