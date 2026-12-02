using System.Net;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Providers;

namespace KitsuneCode.Tests.Ui;

/// <summary>
/// The window's thread runs a synchronization context whose posts only run when it is free, so blocking it on a task whose continuation
/// was posted back to it is a deadlock (what froze /providers). Nothing in the window may wait on these calls; the model list may not
/// need the UI thread's context at all.
/// </summary>
public class UiBlockingTests
{
    private static readonly string[] Allowed =
    [
        "finished.Result.Finish",          // ChatWindow: after the run task is known to be complete
        "run.Result.Finish",               // ChatWindow.History: guarded by IsCompletedSuccessfully
        "controller.CurrentRun!.Wait(",    // SessionHost.Dispose: on quit, after the loop has ended
        "task.Result",                     // Dialogs.Wait: read only once task.IsCompletedSuccessfully
    ];

    [Fact]
    public void The_model_list_finishes_on_a_thread_whose_context_never_runs_posted_work()
    {
        var provider = new ProviderConfig { Type = ProviderType.OpenAI, BaseUrl = "http://cloud/v1" };
        var http = new HttpClient(new Fake(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{ "data": [ { "id": "a" } ] }""") }));
        ModelList? list = null;
        var context = new StuckContext();
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(context);

            // what the window did: block on the call right here
            list = ModelLister.ListAsync(http, provider, CancellationToken.None).GetAwaiter().GetResult();
        });
        thread.Start();

        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "the model list waited for its caller's context: a deadlock on the UI thread");
        Assert.Equal(["a"], list!.Ids);
        Assert.Equal(0, context.Posts);
    }

    [Fact]
    public async Task A_provider_that_never_answers_is_a_timeout_reason_not_a_hang()
    {
        var provider = new ProviderConfig { Type = ProviderType.OpenAI, BaseUrl = "http://cloud/v1" };
        using var gone = new CancellationTokenSource();
        var http = new HttpClient(new Hang());
        var task = ModelLister.ListAsync(http, provider, gone.Token);
        Assert.False(task.IsCompleted);
        gone.CancelAfter(TimeSpan.FromMilliseconds(100)); // the caller's own cancel (Esc) ends it as well
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void No_window_code_waits_synchronously_on_a_task_except_where_it_is_already_complete()
    {
        string? root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "KitsuneCode.sln")))
        {
            root = Path.GetDirectoryName(root);
        }

        if (root is null)
        {
            Assert.Skip("The source folder isn't next to the test run.");
        }

        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src", "KitsuneCode.Cli", "Ui"), "*.cs"))
        {
            var lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Replace("Dialogs.Wait(", "Dialogs.Show("); // the dialog helper that polls, not a blocking wait
                bool blocks = line.Contains(".GetAwaiter().GetResult()") || line.Contains(".Result") || line.Contains(".Wait(") || line.Contains(".WaitAny(") || line.Contains(".WaitAll(");
                if (blocks && !Allowed.Any(a => line.Contains(a)))
                {
                    offenders.Add($"{Path.GetFileName(file)}:{i + 1}: {line.Trim()}");
                }
            }
        }
        Assert.Empty(offenders);
    }

    /// <summary>A context that never runs what is posted to it, like a UI thread that is blocked.</summary>
    private sealed class StuckContext : SynchronizationContext
    {
        public int Posts;

        public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref Posts);
    }

    private sealed class Fake(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer());
    }

    private sealed class Hang : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage();
        }
    }
}
