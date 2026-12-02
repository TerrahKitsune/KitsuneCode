namespace KitsuneCode.Cli.Ui;

/// <summary>One row of the tools screen. <paramref name="Key"/> is the <c>tools</c> key the row writes (or, for a pattern, shows).</summary>
internal sealed record ToolRow(ToolRowKind Kind, string Name, string Value = "", string Key = "");
