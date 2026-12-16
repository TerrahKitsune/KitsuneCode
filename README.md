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

You need the .NET 11 SDK or newer: [global.json](global.json) names the oldest that works and uses the newest
installed. kc itself runs on .NET 10.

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
| `/goal <text>` | Work until a reviewer says the text holds, over as many turns as it takes (see [Working towards a goal](#working-towards-a-goal)); `/goal` alone removes the goal |
| `/loop <interval> <prompt>` | Send the prompt once the interval has passed, and again that long after each turn it starts (see [Scheduled turns](#scheduled-turns)); `/loop` alone clears the schedule |
| `/cd` | Change the session's working folder |
| `/exit`, `/quit` | Quit |

Esc pressed twice stops the running turn.

### Working towards a goal

`/goal <text>` makes the session work until the reviewer of `/review` says `<text>` holds. The text is the first prompt. When a
turn ends, a reviewer checks the work against the text. On `incomplete` kc starts another turn with a message that carries
the goal and the reviewer's reason (a user message with source `goal`, so it survives a compaction or a restart), and so on,
with no cap on the rounds; the run limits still apply inside each turn. Each review is drawn as `/review`'s block. The
reviewer is the session's own agent, model and effort, as for `/review`; to use another model, switch with `/model` and then
run `/goal`.

The goal belongs to the session (the title line shows it, and so do `kc status` and `kc sessions`) and is saved with it. It
ends, and is removed, when:

- the reviewer answers `complete` or `impossible` (kc says "goal complete", or that the reviewer found it impossible);
- you send `/goal` alone (after the turn that is running, if one is), or `/clear`, which removes the goal with the conversation.

It stops and stays on the session when:

- you press Esc twice;
- the reviewer gives no answer (kc has already asked it once more), or the first turn after `/goal` ended without any tool
  call, which means something is wrong (the model believes it is finished): kc says "goal paused" and why;
- a turn ends at a run limit or with a full context, or the provider refuses it (rate limit, authentication, a bad request):
  "goal paused".

A prompt or `/continue` on a session with a goal runs a turn again, and the loop goes on from the end of that turn.

A turn or a review that fails on the connection, the server or the stream is not an end: kc waits (1 s, doubling up to 60 s, with no limit on
the attempts), says "connection lost, retrying in N s" and continues the turn (or runs the review again); Esc Esc stops the wait. `/goal <text>` is
accepted only between turns and replaces a goal the session already has. Messages you queue while it runs, also during a review, are handled as in
any turn. A child session (one another session started) has no goal. A goal is set from the window and with `kc command <id> goal`; a plain `kc run` (without `--cli-interactive`) runs one turn of a session that has one and does not review it.

### Scheduled turns

A session can run a turn later by itself, as if a prompt had been sent:

- **`/loop <interval> <prompt>`**: `<prompt>` is sent once `<interval>` has passed, and again `<interval>` after each turn it
  starts, until you stop it. The interval is a number of minutes (`/loop 5 check the logs`) or `30s`, `5m`, `1h`, from 1
  minute to 24 hours. A session has one loop: a new `/loop` replaces it and says what it replaced.
- **The model's wake-up**: an agent that lists the [`wakeup` tool](docs/agent-files.md#tools-and-permissions) can ask to be
  woken some seconds after its turn ends ("check the build in 10 minutes"), with a prompt for itself and a description of
  what it waits for. It fires once; the model has one wake-up at a time, and a new one replaces it.

A due time stays where it was set: a prompt you send meanwhile neither moves nor cancels a loop or a wake-up. Something
that comes due while a turn runs fires as soon as that turn ends. The scheduled turn starts with a marked user message
(`⏰ loop: check the logs`, `⏰ wake-up: the build to finish`; source `loop` or `wakeup`) that says where it came from.
While the window is idle with something scheduled, the status line counts down ("waiting for the build to finish · 4:12",
"loop: check the logs · 2:30") and the title line shows the next time ("next: 15:05").

The schedule belongs to the session and is saved with it, but it only counts down while a kc holds the session open: the
window (for the session it shows) or `kc run --cli-interactive`. Reopened later, a session whose entry came due meanwhile
runs it once, at once, with a notice ("overdue …, running now"); the times it missed are not made up. `/loop` alone
clears the whole schedule, your loop and the model's wake-up, and lists what it removed; so does `/clear`. Esc Esc stops
the running turn and leaves the schedule; `/undo`, `/compact`, `/cd` and switching model or agent leave it too.

`/loop` and `/goal` do not combine: each is refused on a session that has the other. The model's wake-up does work with a
goal: a worker turn that leaves a wake-up pending is not reviewed, the run ends (`scheduled`, exit code 7) and the session
waits, with the countdown, until the wake-up runs the goal loop again. A plain `kc run`, a child session and a sub-agent
never schedule anything.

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
