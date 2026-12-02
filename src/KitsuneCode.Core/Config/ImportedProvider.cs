namespace KitsuneCode.Core.Config;

/// <summary>A provider of an opencode config, mapped to kc's shape. Its <c>apiKey</c> is never read: the user gives the key.</summary>
public sealed record ImportedProvider(string Name, ProviderType Type, string BaseUrl, IReadOnlyList<ModelEntryWithKey> Models);
