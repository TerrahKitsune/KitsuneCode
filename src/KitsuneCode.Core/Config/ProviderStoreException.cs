namespace KitsuneCode.Core.Config;

/// <summary>A change to the providers or models that can't be made; the message goes to the user as it is.</summary>
public sealed class ProviderStoreException(string message) : Exception(message);
