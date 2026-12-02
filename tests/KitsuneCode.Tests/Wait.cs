using System.Runtime.CompilerServices;

namespace KitsuneCode.Tests;

/// <summary>Waits for something to become true, and fails the test, saying what, when it doesn't in time: a poll loop that gives up quietly passes whatever happened.</summary>
internal static class Wait
{
    public static async Task UntilAsync(Func<bool> condition, CancellationToken cancellationToken, int seconds = 10, [CallerArgumentExpression(nameof(condition))] string? what = null)
    {
        var limit = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > limit)
            {
                throw new TimeoutException($"Gave up after {seconds} s waiting for: {what}");
            }

            await Task.Delay(25, cancellationToken);
        }
    }

    public static async Task UntilAsync(Func<Task<bool>> condition, CancellationToken cancellationToken, int seconds = 10, [CallerArgumentExpression(nameof(condition))] string? what = null)
    {
        var limit = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (!await condition())
        {
            if (DateTime.UtcNow > limit)
            {
                throw new TimeoutException($"Gave up after {seconds} s waiting for: {what}");
            }

            await Task.Delay(25, cancellationToken);
        }
    }
}
