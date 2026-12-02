namespace KitsuneCode.Core.Tools;

/// <summary>Asks the user about a call whose permission is <c>ask</c>.</summary>
public interface IPermissionPrompt
{
    /// <summary>Whether anyone can answer: false when nobody is attached, so a call that would ask is refused instead.</summary>
    bool CanAsk => true;

    Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken);
}
