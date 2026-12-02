namespace KitsuneCode.Core.Sessions;

/// <summary>What starting a child needs: its parent, the folder, and either a new session's agent and model or a stored session to start again.</summary>
public sealed record ChildStart(string ParentId, string Folder, string? Agent, string? Model, string? ResumeId, string? Title = null);
