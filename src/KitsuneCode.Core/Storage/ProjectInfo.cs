namespace KitsuneCode.Core.Storage;

public sealed record ProjectInfo(string Folder, int Sessions, DateTimeOffset LastUsedAt);
