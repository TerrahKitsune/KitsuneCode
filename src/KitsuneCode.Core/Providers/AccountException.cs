namespace KitsuneCode.Core.Providers;

/// <summary>Why an account could not be read; the message names no key.</summary>
public sealed class AccountException(string message, Exception? inner = null) : Exception(message, inner);
