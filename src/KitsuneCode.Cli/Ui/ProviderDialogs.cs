using KitsuneCode.Core.Config;
using KitsuneCode.Core.Providers;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace KitsuneCode.Cli.Ui;

/// <summary>
/// <c>/providers</c>: the providers, and per provider its models in three groups (enabled, disabled, the rest of what the provider
/// lists), with add, remove, enable and disable (a <c>single</c> provider has no models to manage: opening it says what its server has
/// loaded); and the first-run walk through add provider, add model and set default. Everything is
/// written through <see cref="ProviderStore"/>, so the rules it keeps (only <c>.json</c> files, never the default model) hold here too.
/// </summary>
internal sealed class ProviderDialogs(IApplication app, KitsunePaths paths, HttpClient http, Action<string> say, Action changed)
{
    private const string AddRow = "+ Add a provider";
    private const string AddModelRow = "+ Add a model by id";
    private static readonly Dictionary<char, string> ProviderKeys = new() { ['a'] = "add", ['r'] = "remove", ['i'] = "import" };
    private static readonly Dictionary<char, string> ModelKeys = new() { ['a'] = "add", ['r'] = "remove", ['e'] = "enable", ['d'] = "disable", ['l'] = "list" };

    private readonly ProviderStore _store = new(paths);

    // ---- /providers
    public void Menu()
    {
        int selected = 0;
        while (true)
        {
            var app_ = ConfigLoader.Load(paths).App;
            var names = app_.Providers.Keys.Order(StringComparer.Ordinal).ToList();
            var rows = names.Select(n => $"{n,-16} {ProviderConfig.TypeName(app_.Providers[n].Type),-10} {app_.Providers[n].Address}  ({Path.GetFileName(app_.ProviderFiles[n])}{(app_.ProviderFiles[n].EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase) ? ", read only" : string.Empty)}, {(app_.Providers[n].Type == ProviderType.Single ? "the model it has loaded" : $"{app_.Models.Count(m => m.Value.Provider == n)} models")})")
                .Append(AddRow).ToList();
            var pick = Dialogs.Pick(app, "Providers", "Enter opens a provider · a adds one · i imports from an opencode config · r removes the picked one · Esc closes", rows, ProviderKeys, selected);
            if (pick is not var (action, index))
            {
                return;
            }

            selected = index;
            if (action == "import")
            {
                Import();
                continue;
            }
            if (index == names.Count || action == "add")
            {
                AddProvider();
                continue;
            }
            if (action == "remove")
            {
                if (Dialogs.Confirm(app, "Remove provider", $"Remove {names[index]} and its models? A key file kc wrote for it goes too.", "Remove"))
                {
                    Try(() => _store.RemoveProvider(names[index]));
                }

                continue;
            }
            if (app_.Providers[names[index]].Type == ProviderType.Single)
            {
                ShowLoadedModel(names[index]);
            }
            else
            {
                ProviderMenu(names[index]);
            }
        }
    }

    /// <summary>Adds a provider: its name, type, base URL and key; then shows its model list at once, so the user sees that the connection works.</summary>
    public string? AddProvider()
    {
        string? name = Dialogs.Ask(app, "Add provider", "Name (the file providers/<name>.json):");
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        int? type = Dialogs.Choose(app, "Add provider", "The provider's API format (single: one OpenAI-compatible server and the one model it has loaded, such as llama.cpp; deepseek: DeepSeek's own address, with the account's balance):", "openai", "anthropic", "single", "deepseek");
        if (type is null)
        {
            return null;
        }

        var kind = type switch { 1 => ProviderType.Anthropic, 2 => ProviderType.Single, 3 => ProviderType.DeepSeek, _ => ProviderType.OpenAI };

        // A vendor type knows its address: only the key is asked.
        string? baseUrl = kind == ProviderType.DeepSeek ? string.Empty : Dialogs.Ask(app, "Add provider", kind == ProviderType.Anthropic ? "Base URL (blank for Anthropic's):" : "Base URL (for example http://127.0.0.1:9931/v1):");
        if (baseUrl is null)
        {
            return null;
        }

        if (!AskKey(out var reference, out var pasted))
        {
            return null;
        }

        if (!Try(() => _store.AddProvider(name.Trim(), kind, baseUrl.Trim(), reference, pasted)))
        {
            return null;
        }

        say($"Added provider {name.Trim()}.");
        if (kind == ProviderType.Single)
        {
            ShowLoadedModel(name.Trim());
        }
        else
        {
            ShowList(name.Trim());
        }

        return name.Trim();
    }

    /// <summary>
    /// Adds a model. The id is filled in from the list, and the key defaults to the id. Only what neither the
    /// provider's list nor the llama.cpp server says is asked for; with nothing left to ask there is no form. What the list says is written
    /// into the entry, since nothing asks for it again; what a llama.cpp server reports is left out of it, so the entry follows the loaded
    /// model. The notice says what was taken and from where.
    /// </summary>
    /// <param name="provider">The provider the model is added to.</param>
    /// <param name="listedId">An id picked from the provider's list, used as it is; null to ask for one ("add by id").</param>
    /// <param name="prefill">What the id prompt starts with when it is asked.</param>
    /// <param name="list">The provider's list, for what it says about the model.</param>
    public string? AddModel(string provider, string? listedId, string? prefill = null, ModelList? list = null)
    {
        string? id = listedId ?? Dialogs.Ask(app, "Add model", "The model's id on the provider:", prefill ?? string.Empty);
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        id = id.Trim();

        // The key is the id; it is asked for only when the provider's file already has it (another provider's model of that key is no clash).
        string? key = id;
        while (ConfigLoader.Load(paths).App.Models.ContainsKey(AppConfig.ModelName(provider, key)))
        {
            key = Dialogs.Ask(app, "Add model", $"The key '{key}' is used by a model of {provider}. Another key:", key);
            if (string.IsNullOrWhiteSpace(key))
            {
                return null;
            }

            key = key.Trim();
        }
        var listed = list?.Details?.GetValueOrDefault(id);

        // The server is asked only when the list left something unknown.
        var fromList = KnownModel.Of(listed, null);
        var known = fromList.Unknown.Count > 0 ? KnownModel.Of(listed, Probe(provider)) : fromList;
        if (AskModelForm(id, known) is not { } entry)
        {
            return null;
        }

        if (!Try(() => _store.AddModel(provider, key, entry)))
        {
            return null;
        }

        string name = AppConfig.ModelName(provider, key);
        say(known.Notice(name));
        return name;
    }

    // ---- first run

    /// <summary>
    /// No providers (or no usable model): add a provider, add a model to it and make it the default. False when the user gave up, after
    /// which the window can't start a session.
    /// </summary>
    public bool Bootstrap()
    {
        say("No provider is set up yet. Let's add one: a provider, then a model, which becomes the default.");
        while (true)
        {
            string? provider = ConfigLoader.Load(paths).App.Providers.Keys.FirstOrDefault() ?? AddProvider();
            if (provider is null)
            {
                return false;
            }

            // A single provider's one model is there without adding it.
            if (ConfigLoader.Load(paths).App.Providers[provider].Type == ProviderType.Single)
            {
                return true;
            }

            var list = FetchList(provider);
            string? key = AddModel(provider, null, list.Ids?.FirstOrDefault(), list);
            if (key is null)
            {
                if (Dialogs.Confirm(app, "No model yet", "Try adding the model again?", "Again"))
                {
                    continue;
                }

                return false;
            }
            return Try(() => _store.SetDefaultModel(key)) && ConfigLoader.Load(paths).App.DefaultModelName == key;
        }
    }

    /// <summary>
    /// One form for the fields <paramref name="known"/> has no answer for, among: context window, output limit, vision, reasoning levels and
    /// their default. Values are checked as <see cref="ModelForm"/> says and the errors are shown next to their fields. Everything is optional.
    /// With every field known there is no form. Null when cancelled.
    /// </summary>
    internal ModelEntry? AskModelForm(string id, KnownModel known)
    {
        if (known.Unknown.Count == 0)
        {
            return known.Check(id, new Dictionary<ModelField, string>()).Entry;
        }

        var names = new Dictionary<ModelField, string>
        {
            [ModelField.Context] = "Context window (tokens)", [ModelField.Output] = "Output limit (tokens)", [ModelField.Vision] = "Takes images (yes / no)",
            [ModelField.Levels] = "Reasoning levels (a,b,c)", [ModelField.Effort] = "Default level",
        };
        var keys = new Dictionary<ModelField, string>
        {
            [ModelField.Context] = ModelForm.Context, [ModelField.Output] = ModelForm.Output, [ModelField.Vision] = ModelForm.Vision,
            [ModelField.Levels] = ModelForm.Levels, [ModelField.Effort] = ModelForm.Effort,
        };
        var asked = known.Unknown;
        ModelEntry? result = null;
        using var dialog = new Dialog { Title = $"Add model {id}", Width = Dim.Percent(85), Height = 3 + (asked.Count * 2) + Dialogs.ChromeRows };
        dialog.Add(new Label { Text = "What the provider doesn't say. All optional: blank keeps what kc detects, or the default.", X = 0, Y = 0, Width = Dim.Fill(), Height = 1, HotKeySpecifier = NoHotKey.Specifier });
        var fields = new TextField[asked.Count];
        var errors = new Label[asked.Count];
        for (int i = 0; i < asked.Count; i++)
        {
            int y = 2 + (i * 2);
            dialog.Add(new Label { Text = names[asked[i]], X = 0, Y = y, Width = Dim.Fill(), Height = 1, HotKeySpecifier = NoHotKey.Specifier });
            fields[i] = new TextField { X = 3, Y = y + 1, Width = 24, Text = string.Empty };
            errors[i] = new Label { Text = string.Empty, X = 30, Y = y + 1, Width = Dim.Fill(), Height = 1, HotKeySpecifier = NoHotKey.Specifier };
            dialog.Add(fields[i], errors[i]);
            Dialogs.Bracket(dialog, fields[i]);
        }
        var add = new Button { Text = "Add", IsDefault = true };
        add.Accepting += (_, e) =>
        {
            e.Handled = true;
            var check = known.Check(id, asked.Select((field, i) => (field, fields[i].Text)).ToDictionary(p => p.field, p => p.Text));
            for (int i = 0; i < asked.Count; i++)
            {
                errors[i].Text = check.Errors.GetValueOrDefault(keys[asked[i]], string.Empty);
            }

            if (!check.Valid)
            {
                return;
            }

            result = check.Entry;
            dialog.RequestStop();
        };
        var cancel = new Button { Text = "Cancel" };
        cancel.Accepting += (_, e) =>
        {
            e.Handled = true;
            dialog.RequestStop();
        };

        // Enter presses the button that was added last, whatever IsDefault says.
        dialog.AddButton(cancel);
        dialog.AddButton(add);
        Dialogs.Run(app, dialog, fields);
        return result;
    }

    /// <summary>Runs a change; what the store refuses (a <c>.jsonc</c> file, the default model) is told to the user, not thrown.</summary>
    private bool Try(Action change)
    {
        try
        {
            change();
            changed();
            return true;
        }
        catch (ProviderStoreException e)
        {
            say(e.Message);
        }
        catch (ConfigException e)
        {
            say(e.Message);
        }
        catch (IOException e)
        {
            say($"Could not write the file: {e.Message}");
        }
        return false;
    }

    /// <summary>What a <c>single</c> provider's server has loaded, asked now (a bounded wait; Esc cancels it).</summary>
    private void ShowLoadedModel(string provider)
    {
        var app_ = ConfigLoader.Load(paths).App;
        var (finished, model) = Dialogs.Wait(
            app,
            provider,
            "Asking the server what it has loaded… (Esc cancels)",
            ct => SingleModel.ProbeAsync(app_, new ProviderFactory(app_, http), provider, ct));
        if (!finished || model is null)
        {
            return;
        }

        say(model.IsOffline
            ? $"{provider}'s server ({app_.Providers[provider].BaseUrl}) does not answer. Its model is whatever the server has loaded once it runs."
            : $"{provider} has {model.Key} loaded: it is used as {model.FullName}.");
    }

    /// <summary>The key, asked as add provider asks it: a reference, or the key itself to be saved to <c>providers/&lt;name&gt;.key</c>; blank for none. False when cancelled.</summary>
    private bool AskKey(out string? reference, out string? pasted)
    {
        reference = pasted = null;
        string? key = Dialogs.Ask(app, "API key", "API key, or a {file:path} / {env:NAME} reference; blank for none. A pasted key is saved to providers/<name>.key and shown nowhere:", secret: true);
        if (key is null)
        {
            return false;
        }

        key = key.Trim();
        if (SecretRef.TryParse(key, out _))
        {
            reference = key;
        }
        else if (key.Length > 0)
        {
            pasted = key;
        }

        return true;
    }

    // ---- import from opencode

    /// <summary>
    /// <c>i</c> in the providers list: reads an opencode config (<c>opencode.json</c> / <c>.jsonc</c>) and offers each provider kc can speak, with
    /// all its models. The file's own <c>apiKey</c> is never used: the key is asked for as in add provider.
    /// </summary>
    private void Import()
    {
        string? path = Dialogs.Ask(app, "Import providers", "File path (opencode config format: opencode.json / .jsonc):");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        OpencodeImportPlan plan;
        try
        {
            plan = OpencodeImport.Parse(File.ReadAllText(OpencodeImport.CleanPath(path)));
        }
        catch (OpencodeImportException e)
        {
            say(e.Message);
            return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            say($"Could not read the file: {e.Message}");
            return;
        }

        var summary = plan.Skipped.Select(s => $"Skipped {s}").ToList();
        foreach (var provider in plan.Providers)
        {
            string name = provider.Name;
            while (true)
            {
                string kind = ProviderConfig.TypeName(provider.Type);
                int? choice = Dialogs.Choose(app, "Import provider", $"{name}\n{kind}  {provider.BaseUrl}\n{provider.Models.Count} models", "Import", "Rename", "Skip");
                if (choice is null or 2)
                {
                    summary.Add($"Skipped {name}: not imported.");
                    break;
                }
                if (choice == 1)
                {
                    if (Dialogs.Ask(app, "Import provider", "Name (the file providers/<name>.json):", name) is { Length: > 0 } renamed)
                    {
                        name = renamed.Trim();
                    }

                    continue;
                }
                if (KitsunePaths.Existing(paths.ProvidersDir, name) is { } existing)
                {
                    say($"{Path.GetFileName(existing)} exists already; nothing is overwritten. Rename the provider or skip it.");
                    continue;
                }
                if (!AskKey(out var reference, out var pasted))
                {
                    summary.Add($"Skipped {name}: no key given, not imported.");
                    break;
                }
                OpencodeImportResult? result = null;
                if (Try(() => result = OpencodeImport.Apply(_store, provider, name, reference, pasted)))
                {
                    summary.Add($"Added {name}: {result!.Added.Count} models, all disabled: enable the ones you want with e.");
                }
                else
                {
                    summary.Add($"Could not import {name}.");
                }

                break;
            }
        }
        summary.Add("Reasoning options aren't imported (they don't map onto kc's levels): set them by hand with /providers or in the file.");
        say(string.Join("\n", summary));
    }

    // ---- one provider's models
    private void ProviderMenu(string name)
    {
        var list = FetchList(name);
        int selected = 0;
        while (true)
        {
            var current = ConfigLoader.Load(paths).App;
            if (!current.Providers.ContainsKey(name))
            {
                return;
            }

            var mine = current.Models.Where(m => m.Value.Provider == name).OrderBy(m => m.Key, StringComparer.Ordinal).ToList();
            var rows = new List<(string Text, string? Key, string? Id)>();
            rows.AddRange(mine.Where(m => !m.Value.Disabled).Select(m => ($"enabled   {m.Key,-22} {m.Value.Id}{(current.DefaultModelName == m.Key ? "  (default)" : string.Empty)}", (string?)m.Key, (string?)null)));
            rows.AddRange(mine.Where(m => m.Value.Disabled).Select(m => ($"disabled  {m.Key,-22} {m.Value.Id}", (string?)m.Key, (string?)null)));
            var configuredIds = mine.Select(m => m.Value.Id).ToHashSet();
            rows.AddRange((list.Ids ?? []).Where(id => !configuredIds.Contains(id)).Select(id => ($"listed    {id}", (string?)null, (string?)id)));
            rows.Add((AddModelRow, null, null));
            string help = list.Ids is null
                ? $"{name} doesn't list models ({list.Problem}); add by id. a adds · r removes · e enables · d disables · l lists again · Esc closes"
                : $"{name}: configured models, then the rest of its list. a adds the picked one · r removes · e enables · d disables · l lists again · Esc closes";
            var pick = Dialogs.Pick(app, $"Models of {name}", help, [.. rows.Select(r => r.Text)], ModelKeys, selected);
            if (pick is not var (action, index))
            {
                return;
            }

            selected = index;
            var (_, key, id) = rows[index];
            switch (action)
            {
                case "list":
                    list = FetchList(name);
                    break;
                case "add" or "open" when key is null:
                    AddModel(name, id, list: list);
                    break;
                case "remove" when key is not null:
                    if (Dialogs.Confirm(app, "Remove model", $"Remove the model {key}?", "Remove"))
                    {
                        Try(() => _store.RemoveModel(key));
                    }

                    break;
                case "disable" when key is not null:
                    Try(() => _store.SetDisabled(key, true));
                    break;
                case "enable" when key is not null:
                    Try(() => _store.SetDisabled(key, false));
                    break;
            }
        }
    }

    /// <summary>The provider's model list, fetched off the UI thread with a "listing models…" dialog; Esc cancels it.</summary>
    private ModelList FetchList(string provider)
    {
        var config = ConfigLoader.Load(paths).App.Providers[provider];
        var (finished, list) = Dialogs.Wait(app, provider, "Listing models… (Esc cancels)", ct => ModelLister.ListAsync(http, config, ct));
        return finished && list is not null ? list : new ModelList(null, "cancelled");
    }

    private void ShowList(string provider)
    {
        var list = FetchList(provider);
        say(list.Ids is null ? $"{provider} doesn't list models ({list.Problem}). Add them by id." : $"{provider} lists {list.Ids.Count} models.");
    }

    /// <summary>What the provider's server says about its loaded model (llama.cpp's <c>/props</c>); null when it says nothing. Asked off the UI thread, 5 s at most.</summary>
    private LoadedModelInfo? Probe(string provider)
    {
        var config = ConfigLoader.Load(paths);
        if (!config.App.Providers[provider].ReportsLoadedModel || new ProviderFactory(() => config.App, http).For(provider) is not ILoadedModelLookup lookup)
        {
            return null;
        }

        var (finished, info) = Dialogs.Wait(app, provider, "Asking the server what it has loaded… (Esc skips)", async ct =>
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                return await lookup.LoadedModelAsync(timeout.Token, askSlots: true).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                return null;
            }
        });
        return finished ? info : null;
    }
}
