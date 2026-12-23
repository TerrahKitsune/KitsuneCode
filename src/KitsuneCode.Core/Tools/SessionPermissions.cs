using System.Text.Json;
using System.Text.Json.Nodes;

namespace KitsuneCode.Core.Tools;

/// <summary>What a session remembers about permissions: what "Always allow" granted, the repeat guard's count, and the grants it gives for its children.</summary>
public sealed class SessionPermissions(SessionPermissions? parent = null)
{
    private readonly Lock _repeatGate = new();
    private readonly HashSet<string> _repeatsAllowedFor = [];
    private string? _lastCall;
    private int _repeats;

    /// <summary>The grants of this session; a sub-agent sees its spawner's too.</summary>
    public PermissionGrants Grants { get; } = new(parent?.Grants);

    /// <summary>What a coordinator granted with "Always allow" for all of its children's requests.</summary>
    public PermissionGrants ChildGrants { get; } = new();

    /// <summary>Counts a call; returns how many identical calls in a row came before it.</summary>
    public int CountRepeat(string tool, JsonElement input)
    {
        string signature = tool + "\n" + (input.ValueKind == JsonValueKind.Undefined ? string.Empty : JsonNode.Parse(input.GetRawText())?.ToJsonString());
        lock (_repeatGate)
        {
            _repeats = signature == _lastCall ? _repeats + 1 : 0;
            _lastCall = signature;
            return _repeats;
        }
    }

    /// <summary>Starts the repeat guard over, as if the last call had not been made (the user allowed a repeated call, or a scheduled turn starts).</summary>
    public void ResetRepeats()
    {
        lock (_repeatGate)
        {
            _lastCall = null;
            _repeats = 0;
        }
    }

    /// <summary>
    /// Whether a coordinator may allow this repeated call of a child on its own: the first time for a given call it may, a second
    /// time it may not. Returns true (and remembers the call) for the first.
    /// </summary>
    public bool AllowRepeatOnce(string call)
    {
        lock (_repeatGate)
        {
            return _repeatsAllowedFor.Add(call);
        }
    }
}
