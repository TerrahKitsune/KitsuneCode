namespace KitsuneCode.Core.Providers;

/// <summary>Reads a vendor account. Apart from the chat code: a provider type with an account endpoint has one; the others have none.</summary>
public interface IAccountReader
{
    /// <summary>Throws <see cref="AccountException"/> when the account can't be read.</summary>
    Task<AccountBalance> ReadAsync(CancellationToken cancellationToken);
}
