namespace KitsuneCode.Core.Providers;

public enum ProviderErrorKind
{
    Connection,
    Server,
    RateLimited,
    StreamDropped,
    Auth,
    BadRequest,
    ContextOverflow,
    Config
}
