using System.Text.Json;

namespace KitsuneCode.Core.Tools;

/// <summary>
/// A tool call that needs the user's approval, and why. <paramref name="Remembers"/> is what "Always allow" will remember (null: nothing, so
/// there is no such answer); <paramref name="Places"/> are the folders outside the project that made it ask, which "Always allow" grants.
/// <paramref name="RepeatedCalls"/> marks the request that the model made the same call that many times in a row and was told to stop:
/// it is answered with allow or deny only. <paramref name="InGit"/> marks a write inside a <c>.git</c> folder.
/// </summary>
public sealed record PermissionRequest(string Tool, JsonElement Input, string Reason, string? Remembers = null, IReadOnlyList<string>? Places = null, string? WorkingFolder = null, int? RepeatedCalls = null, bool InGit = false);
