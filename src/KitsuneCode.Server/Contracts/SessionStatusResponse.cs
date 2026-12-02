using KitsuneCode.Core.Control;

namespace KitsuneCode.Server.Contracts;

public sealed record SessionStatusResponse(
    string Id,
    string Folder,
    string Title,
    string? Agent,
    string? Model,
    string? Effort,
    bool Live,
    int? Pid,
    string State,
    long ContextTokens,
    int? ContextWindow,
    double? ContextPercent,
    int Messages,
    int Queued,
    DateTimeOffset LastUsedAt)
{
    public static SessionStatusResponse From(SessionStatus status) => new(
        status.Id,
        status.Folder,
        status.Title,
        status.Agent,
        status.Model,
        status.Effort,
        status.Live,
        status.Pid,
        status.State,
        status.ContextTokens,
        status.ContextWindow,
        status.ContextPercent is { } percent ? Math.Round(percent, 1) : null,
        status.Messages,
        status.Queued,
        status.LastUsedAt);
}
