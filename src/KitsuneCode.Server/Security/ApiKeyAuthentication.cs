using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;

namespace KitsuneCode.Server.Security;

internal static class ApiKeyAuthentication
{
    /// <summary>Every endpoint requires the key, including ones added later, unless it opts out explicitly.</summary>
    public static IServiceCollection AddApiKeyAuthentication(this IServiceCollection services, string apiKey)
    {
        services.AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
            .AddScheme<ApiKeyOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName,
                options => options.KeyHash = SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)));
        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder(ApiKeyAuthenticationHandler.SchemeName).RequireAuthenticatedUser().Build());
        return services;
    }
}
