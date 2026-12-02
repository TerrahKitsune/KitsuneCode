namespace KitsuneCode.Core.Tools;

/// <summary>Headless mode: nobody can answer, so <c>ask</c> counts as deny.</summary>
public sealed class DenyingPermissionPrompt : IPermissionPrompt
{
    public bool CanAsk => false;

    public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(PermissionAnswer.Deny);
}
