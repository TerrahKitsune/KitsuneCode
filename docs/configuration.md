# Configuration

Everything `kc` reads is in one folder: `%USERPROFILE%\.config\kitsunecode\` (`~/.config/kitsunecode/` on Linux).
Set the environment variable `KITSUNECODE_HOME` to use another folder.

| Path | Holds | Reference |
|---|---|---|
| `config.json` | General settings | This page |
| `mcp.json` | MCP servers | This page |
| `providers\<name>.json` | One provider and its models | [providers.md](providers.md) |
| `agents\<name>.json` | One agent | [agent-files.md](agent-files.md) |
| `skills\` | Skills, for agents that list this folder | [agent-files.md](agent-files.md#skills) |
| `sessions.db`, `logs\` | The sessions and their logs | |
| `cache\mcp\` | The tools each MCP server reported last, so they stay offered while it is down | [mcp.json](#servers-that-are-down) |
| `oauth\` | The sign-in of each MCP server that asked for one: its tokens, readable by you only | [mcp.json](#servers-that-ask-for-a-sign-in) |

The first run creates what is missing and never overwrites a file.

## Rules for every file

- **Unknown keys are errors.** A misspelt or removed setting stops `kc` at startup with the file, the key and the
  line, so a setting is never silently ignored.
- **`.json` or `.jsonc`.** `kc` manages `.json` files: `/providers` and `kc models` write them, and a write drops any
  comments. A `.jsonc` file is yours: `kc` reads it and refuses to change it. Both are read with comments and
  trailing commas allowed. Having both `name.json` and `name.jsonc` is an error.
- **Keys are camelCase** and case-sensitive.
- **Paths** may use `%USERPROFILE%`, which also means the home folder on Linux, or start with `~` for the same
  folder: `~/keys/hosted.key`. That goes for every path and command in these files: prompt and context files, skill
  folders, hook commands, MCP server commands and their arguments, secret files.

## Secrets

A config file never holds a secret, only a reference to one:

| Reference | Reads |
|---|---|
| `{env:NAME}` | The environment variable `NAME` |
| `{file:<path>}` | A file that holds only the secret. The path is absolute, or starts with `~` or `%USERPROFILE%` |

A key pasted into `/providers` is saved to `providers\<name>.key`, readable by the current user only, and the
provider file refers to it with `{file:…}`. A resolved value never appears in logs, the database, exports or
messages. An environment variable that the config reads a secret from is removed from the environment of
everything an agent starts: the shell, hooks and MCP servers.

## config.json

```json config.json
{
  "defaults": {
    "agent": "build",
    "model": "example/fast",
    "compactAt": 0.85
  },
  "shell": { "kind": "bash", "path": "C:\\Program Files\\Git\\bin\\bash.exe" },
  "retries": 3,
  "titles": "generated",
  "titleModel": "example/fast",
  "search": { "provider": "tavily", "apiKey": "{env:TAVILY_API_KEY}" }
}
```

| Key | Default | Meaning |
|---|---|---|
| `defaults.agent` | `build` | The agent a new session starts with |
| `defaults.model` | The first available model | The default model, as `provider/key`. It must exist and be enabled, or `kc` stops at startup |
| `defaults.compactAt` | `0.85` | The share of the context window at which the conversation is compacted. A model or an agent can override it |
| `shell.kind` | Detected at first run | `bash` or `powershell`: what the `bash` tool runs |
| `shell.path` | Detected at first run | The shell's program. On Windows the first run prefers Git Bash and falls back to Windows PowerShell |
| `retries` | `3` | How many times a model call is tried before the turn fails |
| `titles` | `first-prompt` | How a session gets its title: `first-prompt`, or `generated` for one extra model call after the first answer |
| `titleModel` | The session's model | The model for a generated title |
| `search` | None | The web search provider. Without it the `websearch` tool is not offered. The only provider is `tavily`, and `apiKey` is required |

Providers and models are not in this file. A `providers` or `models` key here is an error that points to the
provider files.

## mcp.json

MCP servers are defined once here. An agent uses a server by listing its tools; a server none of whose tools an
agent uses is not started for that agent.

A server is started by the first call to one of its tools. A server the session never calls is never started, and
a slow one holds up only the call that needs it. The exception is a server whose tools `kc` does not know yet (it
has not run before, or its file in `cache\mcp\` is gone): its tools can't be offered before it has reported them, so
it is started before the agent's turn, at the same time as the others like it. Until a server is called, `/mcp`
shows it as `not started` and the model sees the tools it reported last time. If they have changed since, the first
call brings the new ones (see [The prompt cache](#the-prompt-cache)).

```json mcp.json
{
  "servers": {
    "files": {
      "type": "stdio",
      "command": "npx",
      "args": ["-y", "example-mcp-server"],
      "env": { "EXAMPLE_TOKEN": "{env:EXAMPLE_TOKEN}" },
      "disabledTools": ["write_file"]
    },
    "remote": {
      "type": "http",
      "url": "https://mcp.example.com/mcp",
      "headers": { "Authorization": "Bearer {env:REMOTE_MCP_TOKEN}" },
      "timeoutMs": 60000
    }
  }
}
```

| Key | For | Meaning |
|---|---|---|
| `type` | Both | `stdio` (a program `kc` starts) or `http` |
| `command`, `args` | `stdio` | The program and its arguments. `command` is required. An argument may contain `{kc:folder}` and `{kc:scratchpad}` |
| `env` | `stdio` | Extra environment variables. A value may be a secret reference, and may contain `{kc:folder}` and `{kc:scratchpad}` |
| `url` | `http` | The server's address. Required |
| `headers` | `http` | Extra headers. A value may be a secret reference, or text that contains `{env:NAME}` or `{env:NAME:default}` |
| `timeoutMs` | Both | The time limit of one call, `300000` (five minutes) by default. The time a form the server shows stays open is not counted |
| `disabledTools` | Both | Tools the agent may not call, by the name the server gives them (`write_file`, not `mcp__files__write_file`). They stay in the tool definitions, and a call returns an error that tells the model not to call them again. `/mcp` sets it |

A server's tools are named `mcp__<server>__<tool>`, for example `mcp__files__read_file`. In a name, any character
other than a letter, a digit, `_` or `-` is written as `_`. A tool that already starts with the server's name and
an underscore does not get it twice: server `mint`'s `mint_bash` is `mcp__mint__bash`.

### The session's folders

In a stdio server's `args` and `env`, `{kc:folder}` is the session's working folder and `{kc:scratchpad}` its
scratchpad. Each session starts its own servers, so each gets its own folders. A server that limits its file access
to folders it is given can be pointed at both, for example chrome-devtools-mcp:

```json
"args": ["chrome-devtools-mcp@latest", "--filesystemRoot={kc:folder}", "--filesystemRoot={kc:scratchpad}"]
```

After `/cd`, a connected server whose `args` or `env` use `{kc:folder}` is connected again, so it gets the new
folder. `kc` does not offer MCP roots, which the MCP specification has deprecated.

### Servers that ask for a sign-in

An `http` server can require the MCP specification's sign-in (OAuth): it answers `kc`'s first request with a
`401` that points to its authorization server. Such a server needs no key in `mcp.json`; its `headers` are still
sent. `kc` registers itself with the authorization server, and you sign in once in the browser:

- **When.** The first time the server is needed in the window: `c` on it in `/mcp`, or a call to one of its tools.
  `kc` opens your browser and puts the link in the transcript (`<server>: sign in in your browser: <link>`), for
  when the browser can't be opened. The call waits while you sign in, for up to 5 minutes; Esc Esc stops it. A
  server whose tools `kc` has never seen offers none, so its first sign-in is always `c` in `/mcp`. `kc` opens only
  an `https` sign-in link (or `http` on this machine); any other link is not opened, and the sign-in is not finished.
- **Where the tokens go.** `oauth\<server>.json` in the config folder, readable by you only. It holds the tokens and
  the client `kc` registered, never in `mcp.json`, the session database or the logs. Later sessions use it and renew
  the token without the browser; sessions open at the same time share it. Changing the server's `url` makes `kc`
  ask for a new sign-in.
- **Signing out.** `s` on the server in `/mcp` deletes its `oauth` file, disconnects it and revokes the tokens where
  the authorization server offers that. `c` signs in again.
- **Where it can't be done.** A headless `kc run`, a sub-agent, the start of a server before a turn, `/mcp reconnect`
  and `kc command <id> mcp reconnect|connect` (even sent to a window) never open a browser; a saved sign-in is
  still used and renewed. The server is then `needs sign-in` (`needsSignIn` in `kc mcp --json`), before a turn the
  transcript says `<server> needs a sign-in: connect it in /mcp` (in a headless run: `<server> needs a sign-in,
  which can only be done in a kc window (c on <server> in /mcp)`), and a call to its tools returns the error under
  [Servers that are down](#servers-that-are-down).
- **Over SSH** the browser runs on another machine and can't reach the address `kc` listens on for the sign-in's
  answer (`http://127.0.0.1:<port>/callback`), so sign in from a `kc` window on the machine itself; the saved sign-in
  then works for every session there.

### Servers that are down

The tools an agent offers depend only on its agent file and on the tools its servers reported, never on whether a
server is up right now. Each time a server reports its tools, `kc` keeps the list in `cache\mcp\<server>.json`; a
server that is not connected (it has not been called yet, failed to start, stopped, or you disconnected it) goes on
offering the tools it reported last. A server that has never reported any tools offers none.

A call to a tool that can't run returns an error to the model rather than failing the turn:

- a tool of a server you disconnected: `<tool> is offline: the user disconnected the <server> server.` A
  disconnected server stays down until you connect it again.
- a tool in `disabledTools`: `<tool> was disabled by the user; don't call it again this session.`
- a tool of a server that is `off` for the agent: `<tool> is offline: the <server> server is off for this agent.`
  See [Tools and permissions](agent-files.md#tools-and-permissions).
- a tool of a server that needs a sign-in, where none can be done (headless, a sub-agent): `<tool> could not run:
  <server> needs the user to sign in, which can only be done in the window (/mcp).`
- a tool of a server whose sign-in you cancelled at the authorization server or did not finish in time: `<tool>
  could not run: the user did not finish signing in to <server>.` The next call starts a new sign-in.

A server that failed to start or whose process ended is started again by the next call to one of its tools. A
server that can't be started gives that call an error (`MCP server <server> could not be started: …`), and the call
after it tries again.

### The prompt cache

The tool definitions are part of every request, so a change to them makes the provider's prompt cache start over.
Disconnecting, a server going down and disabling a tool change nothing in them. They change only when a server
reports different tools (a new or removed tool, a changed description or parameters; the same tools with their keys
in another order count as unchanged), when you remove a server whose tools the agent uses (`/mcp` warns before it
does), and when you change an agent's tools with `/agent` (see
[Editing tools in the window](agent-files.md#editing-tools-in-the-window)). A server that reports different tools is named
in the transcript: `<server>: tool definitions changed; the prompt cache starts over`.

### `/mcp` in the window

`/mcp` lists the servers with their state and number of tools (`(cached)` when the tools come from the cache,
`signed in` when the server has a saved [sign-in](#servers-that-ask-for-a-sign-in)). Enter
opens a server's tools, where Enter shows the picked one in full (its description and parameters), and `e` and
`d` enable and disable it (saved as `disabledTools`). In the list, `c` connects or reconnects a server, or signs in
to one that is `needs sign-in`, `d` disconnects it for this session only, `s` signs out of a server at once (only
one that is signed in), `a` adds a server (its name, `stdio` or `http`, then the command line or the
URL) and `r` removes one. `env`, `headers` and `timeoutMs` are set
in the file by hand. `/mcp` can't be opened while a turn runs, and like `/providers` it refuses to change an
`mcp.jsonc`, or an `mcp.json` with comments. `/mcp reconnect <name>` reconnects a server without the menu, but never
signs in.
