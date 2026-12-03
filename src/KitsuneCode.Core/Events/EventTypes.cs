using System.Text;

namespace KitsuneCode.Core.Events;

public static class EventTypes
{
    public static string Wire(this EventType type)
    {
        var name = type.ToString();
        var wire = new StringBuilder(name.Length + 2);
        foreach (char c in name)
        {
            if (char.IsUpper(c) && wire.Length > 0)
            {
                wire.Append('_');
            }

            wire.Append(char.ToLowerInvariant(c));
        }

        return wire.ToString();
    }
}
