using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Core.Agent;

public sealed partial class AgentSession
{
    /// <summary>The usage <see cref="UsageRecord.Purpose"/> of the title call.</summary>
    public const string TitlePurpose = "title";

    private const string TitleSystemPrompt = "You write short titles for conversations.";
    private const string TitleInstruction = "Summarise this conversation as a title of at most six words. Reply with the title only, no quotes and no full stop.";
    private const int TitleClip = 2000;

    private bool _titleAttempted;
    private CancellationTokenSource? _titleCancel;

    /// <summary>The title call in flight, or a completed task; for tests and for waiting before exit.</summary>
    public Task TitleTask { get; private set; } = Task.CompletedTask;

    /// <summary>Sets the title the user chose (<c>/title</c>) and stores it. A title call still in flight leaves it alone.</summary>
    public void Rename(string title)
    {
        Info.Title = title;
        _services.Store.UpdateSession(Info);
        RaiseChanged();
    }

    private static string Clip(string text) => text.Length <= TitleClip ? text : text[..TitleClip];

    /// <summary>The first line of the model's answer without quotes, markdown marks or a closing full stop, at most 60 characters.</summary>
    private static string CleanTitle(string text)
    {
        string line = text.Trim().Split('\n')[0].Trim().Trim('"', '\'', '`', '*', '#', ' ').TrimEnd('.');
        return line.Length <= 60 ? line : line[..57] + "...";
    }

    /// <summary>
    /// After the first answer of a session, makes one extra model call for a short title (config <c>titles:
    /// generated</c>, front ends that opt in). The call is recorded in usage, kept out of the conversation, and a
    /// title the user has set meanwhile is left alone. Failure keeps the first-prompt title.
    /// </summary>
    private void StartTitleGeneration(string finish)
    {
        if (IsSubAgent || !_services.GenerateTitles || _services.Config.App.Titles != TitleMode.Generated || _titleAttempted || finish != "stop")
        {
            return;
        }

        var prompts = _messages.Where(m => m.Role == Role.User && !m.Synthetic).ToList();
        var answer = _messages.LastOrDefault(m => m.Role == Role.Assistant && m.Text.Length > 0);
        if (prompts.Count != 1 || answer is null)
        {
            return;
        }

        _titleAttempted = true;
        _titleCancel = new CancellationTokenSource();
        var token = _titleCancel.Token;
        string firstPromptTitle = TitleFrom(prompts[0].Text), prompt = prompts[0].Text, reply = answer.Text;
        TitleTask = Task.Run(() => GenerateTitleAsync(firstPromptTitle, prompt, reply, token), CancellationToken.None);
    }

    private async Task GenerateTitleAsync(string firstPromptTitle, string prompt, string reply, CancellationToken cancellationToken)
    {
        try
        {
            var config = _services.Config;
            string alias = config.App.TitleModel ?? Model.Name;
            bool own = config.App.SameModel(alias, Model.Name);

            // A single provider's title model is asked for: nothing else may have asked its server in this process.
            if (!own && config.App.SingleProviderOf(alias) is { } provider)
            {
                await SingleModel.ProbeAsync(config.App, _services.Providers, provider, cancellationToken);
            }

            var modelConfig = own ? ModelConfig : config.Model(alias);
            if (modelConfig.IsOffline)
            {
                Log.Write($"the title model's server ({modelConfig.Provider}) does not answer; the first-prompt title stays");
                return;
            }
            var model = own ? Model : RefOf(alias, modelConfig);
            var message = new Message
            {
                SessionId = Id, Role = Role.User, AgentHash = Agent.Snapshot.Hash, Model = model, Synthetic = true,
                Parts = { new TextPart { Text = $"User: {Clip(prompt)}\n\nAssistant: {Clip(reply)}\n\n{TitleInstruction}" } },
            };
            var request = new ChatRequest(model, modelConfig, TitleSystemPrompt, [message], [], null);
            var (text, _, finished, timer) = await SummarizeAsync(request, cancellationToken, modelConfig.Provider, maxAttempts: 1);
            _services.Store.AddUsage(UsageOf(finished, timer, model, purpose: TitlePurpose));
            string title = CleanTitle(text);
            if (title.Length == 0 || Info.Title != firstPromptTitle || cancellationToken.IsCancellationRequested)
            {
                return; // a session that has closed is not written to
            }

            Info.Title = title;
            _services.Store.UpdateSession(Info);
            RaiseChanged();
            Log.Write($"generated title: {title}");
        }
        catch (Exception e)
        {
            Log.Write("title generation failed; the first-prompt title stays", e);
        }
    }
}
