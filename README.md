# KitsuneCode

KitsuneCode is a coding-agent harness for the terminal, written in .NET 10. Its binary is `kc`. It gives a
language model a set of tools (read, write, edit, search, shell, web, MCP servers) and runs the loop between the
model and those tools, in a full-screen view or headless from the command line.

- **Any OpenAI- or Anthropic-format endpoint**: hosted APIs, or a local server such as llama.cpp.
- **Agents** are JSON files: a system prompt, a model, the tools the agent may use and a permission for each.
- **Sessions** are stored in SQLite, belong to a folder, and can be resumed, compacted, exported and moved.
- **Scriptable**: every running session can be read, steered and answered from another terminal with `kc`
  commands, so scripts and other agents can drive it.

Windows is the main platform. Linux works too; see [docs/linux.md](docs/linux.md).

**Status.** KitsuneCode is a personal project at version 0.1.0. It is used daily, but settings, commands and file
formats can still change between commits, and there are no releases: you build it yourself.

**Safety.** An agent runs commands and changes files on your machine with your rights. The permissions in an agent
file are a safety net against a model's mistakes, not a sandbox: an allowed `bash` or MCP tool can reach anything
you can. Read [Tools and permissions](docs/agent-files.md#tools-and-permissions) before you let an agent run
unattended.

## Build

You need the .NET 10 SDK (the version is pinned in [global.json](global.json)).

```powershell
dotnet build KitsuneCode.sln -c Release
```

The binary is `src\KitsuneCode.Cli\bin\Release\net10.0\kc.exe`. Put that folder on your `PATH` to run `kc` from
anywhere. A running `kc` locks the files in that folder, so close it before you rebuild.

To run the tests:

```powershell
dotnet test
```

## First run

Start `kc` in the folder you want to work in:

```powershell
kc
```

The first run creates the config folder `%USERPROFILE%\.config\kitsunecode\` (`~/.config/kitsunecode/` on Linux)
and never overwrites a file that is already there. With no provider configured, it walks you through adding one,
adding a model and setting it as the default before the session opens.

| Path | Holds |
|---|---|
| `config.json` | General settings: the default agent and model, the shell, retries |
| `providers\<name>.json` | One file per provider: its connection and its models |
| `agents\<name>.json` | One file per agent. `build`, `plan` and `coordinator` are created for you |
| `mcp.json` | MCP servers |
| `skills\` | Skills |
| `sessions.db` | The sessions |
| `logs\` | Logs |

A file ending in `.json` is managed by `kc`. Name it `.jsonc` to keep comments in it; `kc` then reads it and never
writes it. Unknown keys in a config file are an error, not ignored.

## Providers

A provider is one file in `providers\`, and the file's name is the provider's name. You can add one in the window
with `/providers`, or write the file yourself:

```json providers/example.json
{
  "connection": {
    "type": "openai",
    "baseUrl": "https://api.example.com/v1",
    "apiKey": "{env:EXAMPLE_API_KEY}"
  },
  "models": {
    "fast": {
      "id": "example-fast-1",
      "contextWindow": 200000,
      "maxOutputTokens": 32000,
      "vision": true
    }
  }
}
```

Saved as `providers\example.json`, this gives the model `example/fast`. A model's name is always `provider/key`.

| Type | For |
|---|---|
| `openai` | An endpoint that speaks the OpenAI chat format |
| `anthropic` | An endpoint that speaks the Anthropic messages format. `"cacheLifetime": "1h"` keeps the prompt cache for an hour |
| `single` | A server that serves one model, such as llama.cpp. It has no `models` table: `kc` asks the server what is loaded |
| `deepseek` | DeepSeek. It needs only the key, and `kc` shows the account balance |

Config files never hold a secret. `apiKey` is a reference: `{env:NAME}` for an environment variable or
`{file:<path>}` for a file that holds only the key.

To see what is configured:

```powershell
kc providers
```

## In the window

Type a prompt and press Enter. Typing `/` lists the commands; the ones you will use most are:

| Command | Does |
|---|---|
| `/help` | Lists the commands and keys |
| `/agent`, `/model`, `/effort` | Switch agent, model or reasoning effort; `/agent` alone also edits an agent's tools and their permissions, and creates an agent by copying one with a new name and colour; `/model` reads the config again first, so hand edits apply |
| `/new`, `/sessions`, `/resume` | Start, list or switch sessions |
| `/providers` | Manage providers and models |
| `/mcp` | Manage MCP servers: connect, disconnect, enable or disable tools, add, remove |
| `/compact`, `/clear`, `/undo` | Shrink, empty or step back the session |
| `/continue` | Carry on a turn that stopped (a dropped connection, a crash) without typing "continue" |
| `/review <text>` | Have a reviewer check whether the work in the session meets the text, and show its verdict and reason (see [Reviewing the work](#reviewing-the-work)) |
| `/cd` | Change the session's working folder |
| `/exit`, `/quit` | Quit |

Esc pressed twice stops the running turn.

### Reviewing the work

`/review <text>` starts a reviewer inside kc, like a sub-agent, that judges whether `<text>` holds for the work in the
session, for example `/review the login bug is fixed and the tests pass`. It runs between turns (it is refused while a
turn runs) and ends with one of four outcomes:

| Outcome | Means |
|---|---|
| `complete` | The text holds for the work |
| `incomplete` | It does not, or the reviewer could not show that it does |
| `impossible` | The agent and tools at hand have no way to do or to check what the text asks for |
| `no answer` | The model stopped without answering, even when asked once more (or the review hit a limit or failed); kc shows why and the last thing it wrote |

The reviewer is the session's agent with its tools and permission rules, on the session's current model and effort, so
to review with another model, switch with `/model` and then run `/review`. It starts with an empty context and its own
instructions, and can read what the agent did in the session. It cannot write or edit files (those two tools are left
out), and its instructions tell it to change nothing by any route; the shell and MCP tools stay, because checking the
work needs them (running the tests, opening a page). Nobody can be asked: a permission its rules would ask about is
declined.

The window shows a review as a block like a sub-agent call: its text and a running step count, then the verdict, with the
reason when the block is expanded (the same block is drawn when the session is resumed). The answer is also added to the
session's conversation as a note (`Review of "<text>": <verdict>: <reason>`, with the reason of a `no answer`), so the next
prompt you send is answered with it in view; a review you cancel adds nothing, and `/undo` takes the note back with its
turn. The reviewer's own messages are stored with the session (`/export` includes them).

An agent can review its own work too: add `"review": "allow"` to the `tools` of its agent file (the default agents do not
have it) and it gets a `review` tool that takes the text to check, usually the user's request, and returns the verdict and
reason as the tool result. The reviewer is the same one, and its steps count toward the run's limits. The call is a block
in the window like a sub-agent call, and no note is added to the conversation, since the tool result already holds the
answer. See [Tools and permissions](docs/agent-files.md#tools-and-permissions).

## From the command line

A headless run takes the prompt on standard input and prints the answer:

```powershell
"Summarise what this project does" | kc run --model example/fast
```

Sessions that are running, in a window or headless, can be driven from another terminal:

```powershell
kc sessions --live
```

```powershell
kc send <id> "Also update the tests" --wait
```

The console commands of the window work from there too, for example renaming a session or taking back its last turn:

```powershell
kc command <id> title "Fix the login bug"
```

`kc --help` lists every command and the exit codes, and `kc <command> --help` explains one. Most commands take
`--json`. The full reference is [docs/cli.md](docs/cli.md).

## More

- [docs/configuration.md](docs/configuration.md): the config folder, `config.json`, secrets and MCP servers.
- [docs/providers.md](docs/providers.md): provider types and model settings.
- [docs/agent-files.md](docs/agent-files.md): agents, permissions, commands, skills and hooks.
- [docs/cli.md](docs/cli.md): every command, its options and the exit codes.
- [docs/linux.md](docs/linux.md): running on Linux.
- [docs/export-format.md](docs/export-format.md): the format of an exported session.
- [AGENTS.md](AGENTS.md): rules for agents working on this repository.

## Licence

KitsuneCode is released under the [MIT licence](LICENSE).

The names, parameters and descriptions of the built-in tools were adapted from
[opencode](https://github.com/anomalyco/opencode), which is MIT-licensed. The texts they were adapted from, with
opencode's licence, are in [docs/opencode-tools-reference.md](docs/opencode-tools-reference.md).
