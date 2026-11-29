namespace KitsuneCode.Server.Contracts;

public sealed record SessionListResponse(IReadOnlyList<SessionStatusResponse> Sessions);
