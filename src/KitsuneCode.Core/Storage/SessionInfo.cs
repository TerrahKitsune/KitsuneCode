namespace KitsuneCode.Core.Storage;

public sealed class SessionInfo
{
    public required string Id { get; init; }
    public required string Folder { get; set; }
    public string Title { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastUsedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? LastAgent { get; set; }
    public string? LastModel { get; set; }
    public string? ReasoningEffort { get; set; }
    public int? LivePid { get; set; }

    /// <summary>How many messages the session has, filled by the store.</summary>
    public int MessageCount { get; set; }

    /// <summary>The size of the text of its messages. Only <see cref="ISessionStore.ListSessions"/> fills it: it costs a read of the whole session.</summary>
    public long Size { get; set; }

    /// <summary>True once a real (non-synthetic) message was sent in the session, so notes like the /cd one don't start it and /clear doesn't un-start it.</summary>
    public bool Started { get; set; }

    /// <summary>The session that started this one as a child with the session tools, or null for a session a person started.</summary>
    public string? ParentId { get; set; }

    /// <summary>The goal the session works towards until a reviewer says it holds (<c>/goal</c>), or null for a regular session.</summary>
    public string? Goal { get; set; }

    /// <summary>The prompts the session runs later (the model's wake-up, the user's loop), each with its due time; empty for none.</summary>
    public IReadOnlyList<Agent.ScheduleEntry> Schedule { get; set; } = [];

    /// <summary>The title, or a placeholder for a session without one.</summary>
    public string DisplayTitle => Display(Title);

    /// <summary><paramref name="title"/>, or a placeholder when a session has none.</summary>
    public static string Display(string title) => title.Length > 0 ? title : "(untitled)";
}
