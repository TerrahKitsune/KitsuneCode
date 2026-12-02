using Microsoft.AspNetCore.Authentication;

namespace KitsuneCode.Server.Security;

internal sealed class ApiKeyOptions : AuthenticationSchemeOptions
{
    public byte[] KeyHash { get; set; } = [];
}
