# Configuration

Everything `kc` reads is in one folder: `%USERPROFILE%\.config\kitsunecode\` (`~/.config/kitsunecode/` on Linux).
Set the environment variable `KITSUNECODE_HOME` to use another folder.

| Path | Holds | Reference |
|---|---|---|
| `config.json` | General settings | This page |
| `mcp.json` | MCP servers | This page |
| `providers\<name>.json` | One provider and its models | [providers.md](providers.md) |
| `agents\<name>.json` | One agent | [agents.md](agents.md) |
| `skills\` | Skills, for agents that list this folder | [agents.md](agents.md#skills) |
| `sessions.db`, `logs\` | The sessions and their logs | |

The first run creates what is missing and never overwrites a file.

## Rules for every file

- **Unknown keys are errors.** A misspelt or removed setting stops `kc` at startup with the file, the key and the
  line, so a setting is never silently ignored.
- **`.json` or `.jsonc`.** `kc` manages `.json` files: `/providers` and `kc models` write them, and a write drops any
  comments. A `.jsonc` file is yours: `kc` reads it and refuses to change it. Both are read with comments and
  trailing commas allowed. Having both `name.json` and `name.jsonc` is an error.
- **Keys are camelCase** and case-sensitive.
- **Paths** may use `%USERPROFILE%`, which also means the home folder on Linux.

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

```json mcp.json
{
  "servers": {
    "files": {
      "type": "stdio",
      "command": "npx",
      "args": ["-y", "example-mcp-server"],
      "env": { "EXAMPLE_TOKEN": "{env:EXAMPLE_TOKEN}" }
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
| `command`, `args` | `stdio` | The program and its arguments. `command` is required |
| `env` | `stdio` | Extra environment variables. A value may be a secret reference |
| `url` | `http` | The server's address. Required |
| `headers` | `http` | Extra headers. A value may be a secret reference, or text that contains `{env:NAME}` or `{env:NAME:default}` |
| `timeoutMs` | Both | The time limit of one call, `300000` (five minutes) by default |

A server's tools are named `mcp__<server>__<tool>`, for example `mcp__files__read_file`. In a name, any character
other than a letter, a digit, `_` or `-` is written as `_`. `/mcp` in the window shows each server's state and
reconnects it.
