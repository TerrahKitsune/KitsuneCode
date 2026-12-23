# Agents

An agent is one JSON file: a system prompt, a model, and the tools the agent may use with a permission for each.
The model sees only what its agent gives it. Nothing is picked up from the project or your home folder unless the
agent says so.

- Agents in `agents\` are available by name: `/agent review`, `kc --agent review`, `kc run --agent review`.
- An agent file anywhere else is used by its path: `kc --agent C:\work\review.agent.json`. Relative paths inside
  such a file (prompt files, skill folders, hook scripts) are resolved from the file's own folder. In `agents\`,
  write those paths in full, or from the home folder with `%USERPROFILE%` or a leading `~`.
- A session keeps the agent it last used. If that agent's file has since been removed or renamed, opening the
  session in the window gives it the agent of the session open now, with a notice; `kc run --session` refuses it
  unless `--agent` names one.

The first run creates three agents: `build` (all built-in tools), `plan` (read-only) and `coordinator` (starts and
steers other sessions).

## Example

```json agents/review.json
{
  "name": "review",
  "description": "Reads the project and reports; changes nothing",
  "color": "#d7875f",
  "model": "example/fast",
  "reasoningEffort": "high",
  "systemPrompt": "You review code. Read before you judge, and refer to code as path:line.",
  "contextFiles": ["AGENTS.md"],
  "tools": {
    "read": "allow", "list": "allow", "glob": "allow", "grep": "allow",
    "webfetch": "ask",
    "question": "allow",
    "mcp__files__*": "allow",
    "mcp__files__delete_file": "deny"
  },
  "externalPaths": "deny",
  "commands": {
    "run_tests": {
      "description": "Run the tests of one project folder",
      "tool": "bash",
      "arguments": { "dir": { "type": "path", "description": "The project folder" } },
      "parameters": { "command": "dotnet test {@dir}" }
    }
  },
  "limits": { "maxWallTime": "45m", "maxToolCalls": 500, "maxSteps": 200 },
  "hooks": {
    "PreToolUse": [
      { "match": "mcp__files__*", "command": "pwsh C:/hooks/check.ps1", "timeoutMs": 5000 }
    ]
  }
}
```

## Settings

Only `name` is required.

| Key | Default | Meaning |
|---|---|---|
| `name` | Required | The agent's name. Two files with the same name are an error |
| `description` | | Shown in the agent picker |
| `color` | | The colour of the window frame and the agent's name, as `#rrggbb` |
| `showReasoning` | `false` | Show the model's reasoning as it arrives: the latest stays open and an earlier one closes when the next starts |
| `model` | The default model | The agent's model, as `provider/key` |
| `reasoningEffort` | The model's | The reasoning level, one of the model's `reasoningLevels` |
| `systemPrompt` | | The system prompt as text |
| `systemPromptFile` | | The system prompt from a file. Give one of the two, not both |
| `contextFiles` | None | Files from the working folder that are added to the system prompt when they exist, such as `AGENTS.md` |
| `environment` | `true` | End the system prompt with the date, working folder, system, model and git state |
| `tools` | None | The tools the agent may use; see [Tools and permissions](#tools-and-permissions) |
| `externalPaths` | `ask` | What happens when a file tool reaches outside the project: `allow`, `ask` or `deny` |
| `commands` | None | Tools of the agent's own; see [Commands](#commands) |
| `skills` | None | Skill folders; see [Skills](#skills) |
| `hooks` | None | External commands run on events; see [Hooks](#hooks) |
| `limits` | None | Run limits; see [Limits](#limits) |
| `repeatLimit` | `3` | Identical tool calls in a row before the next is refused. A [scheduled turn](../README.md#scheduled-turns) starts the count over. `0` turns the guard off |
| `textRepeatLimit` | `3` | How many times in a row a reply may say the same passage before it is stopped as a loop; see [Limits](#limits). `0` turns the guard off |
| `output.maxLines`, `output.maxBytes` | `2000`, `51200` | Where a tool's output is cut for the model. The full output is saved in the session's log folder |
| `compaction` | | See [Compaction](#compaction) |
| `onOutputLimit` | Stop | What happens when a reply reaches the model's output limit; see [Limits](#limits) |
| `shell` | From `config.json` | This agent's own shell, as `{ "kind": …, "path": … }` |
| `envRemove` | None | Environment variables removed from everything the agent starts |
| `delegateModels` | None | Models, besides its own, the agent may give to a sub-agent or a session it starts |
| `childPermissions` | None | For a coordinator: what it may allow the sessions it started, in the shape of `tools` |

## Tools and permissions

Each tool gets `"allow"`, `"ask"` or `"deny"`, and a whole MCP server can be `"off"`. **Only listed tools are offered
to the model**, so a tool that is missing behaves like one on `deny`. `/agent` edits this list in the window
([below](#editing-tools-in-the-window)).

| Tool | Does |
|---|---|
| `read`, `list`, `glob`, `grep` | Read a file, list a folder, find files, search in files |
| `write`, `edit` | Create or overwrite a file; replace text in a file |
| `bash` | Run a shell command |
| `webfetch` | Download a page as markdown or text |
| `websearch` | Search the web. Needs `search` in `config.json` |
| `question` | Ask the user a question with options |
| `subagent` | Hand a task to a sub-agent that runs inside the session |
| `review` | Have a reviewer check the agent's own work against a text and return its verdict and reason. Not in the default agents (see below) |
| `wakeup` | Schedule a turn for itself some seconds after the current one ends, to come back to a build or a deploy. Not in the default agents (see below) |
| `session_start`, `session_list`, `session_read`, `session_send`, `session_wait`, `session_answer`, `session_stop` | Start and steer other sessions, for a coordinator |
| `mcp__<server>__<tool>` | A tool of an MCP server from `mcp.json` |

- **`review` is opt-in.** The default agents do not have it and their prompts do not mention it. To let an agent
  review its own work, add `"review": "allow"` to its `tools`. The reviewer is the one of
  [`/review`](../README.md#reviewing-the-work): the session's agent and tools without `write` and `edit`, on the
  session's model and effort, with its steps and tool calls counted in the run's limits. The agent gets
  `<verdict>: <reason>` as the tool result; a review that ends without a verdict is an error result that says why.
  A child session, a sub-agent and the reviewer itself are never offered `review`, so reviews do not nest.
- **`wakeup` is opt-in** in the same way: add `"wakeup": "allow"` to an agent's `tools`. It takes `delay` (seconds,
  10 to 86400), `prompt` (the message the model gets when it wakes) and `description` (what it waits for, which kc
  shows). The countdown starts when the turn that called it ends, and turns in between (a prompt the user sends) do not
  move it; the wake-up then runs as a turn of its own (see
  [Scheduled turns](../README.md#scheduled-turns)). The model has one wake-up at a time: a new call replaces the pending
  one, and a delay out of range is an error result. It fires once; to keep checking, the model calls it again in the
  turn it starts. It is offered only where scheduled turns fire, the window and `kc run --cli-interactive`; a plain
  `kc run`, a child session and a sub-agent are never offered it.
- **`allow`** runs the call. **`ask`** prompts first: allow once, always allow (for the rest of the session), or
  deny. **`deny`** hides the tool.
- **Wildcards** work for MCP tools: `mcp__files__*` covers everything that server offers, now and later. The
  longest matching wildcard wins and an exact name beats any wildcard.
- **`off`** is only for a whole server, on its `mcp__<server>__*` key; anywhere else the agent fails to load. It beats
  every other entry for that server, exact names included: none of its tools are offered, and the server is not
  started for this agent, not even for a [command](#commands) that wraps one of its tools. A call to one of its tools
  anyway (from earlier in the conversation) gets `<tool> is offline: the <server> server is off for this agent.` The
  server's other entries stay in the file, so switching it back restores them.
- **Outside the project.** The file tools and the working folder of `bash` are checked against the project folder
  and the session's scratchpad. A path outside them follows `externalPaths`. Answering "always allow" there grants
  that folder to every tool for the rest of the session.
- **`bash` and MCP tools are not confined.** `kc` does not read a command's text for paths, so an allowed `bash`
  can reach anything you can. Keep it on `ask`, or on `deny` with [commands](#commands) for the routine work.
- **Writes under `.git`** always ask.
- **Unattended runs.** In a plain `kc run`, and in a sub-agent, nobody can answer. A call that would prompt is
  refused with a reason the model can act on, and the run carries on. An agent meant for unattended use has its
  working tools on `allow`.

Permissions are a safety net against a model's mistakes. They are not a sandbox.

### Editing tools in the window

`/agent` without a name lists the agents. Enter switches to the picked one; `c` copies it to a new agent (see
[Creating an agent in the window](#creating-an-agent-in-the-window)); `t` opens its tools: every built-in tool
of the session, then each server in `mcp.json` with the tools it reported (live or from the cache), then any other
wildcard you wrote by hand, which is shown but not changed here. Each row shows the value the agent really gets.

| Key | Does |
|---|---|
| `a`, `k`, `d` | `allow`, `ask` or `deny`. On a built-in tool `d` removes its entry (unlisted means deny), or writes `"deny"` when a wildcard you wrote would still allow it |
| `o` | On a server row: `off` |
| `i` | On a server's tool: `inherit`, which removes the tool's own entry so it follows the server row (or the wildcard named in brackets, as in `inherit (ask, mcp__files__*)`) |
| Esc | Back to the agent list |

A server row writes `mcp__<server>__*`; a server without one shows what a wildcard you wrote gives it, as
`inherit (allow, mcp__*)`, or `deny` when none matches. A tool's own `deny` is written, so it stays
denied whatever the server row says later. Each change is saved in the agent's file at once, and only its `tools` change.
A `.jsonc` agent file, or a `.json` one with comments, is not changed: edit it by hand. Everything else about an agent
is edited in its file. The menu can't be opened while a turn runs.

Changing an agent's tools changes the tool definitions it sends, so the provider's prompt cache starts over. For the
agent of the open session the tools screen says so, and on leaving it after a change the session takes the new tools
(keeping its model and reasoning effort) with a notice in the transcript. Other sessions take the change the next time
they load the agent.

`/mcp` and `/agent` do different things. `/mcp` manages the servers for every agent: connected or not, a tool enabled
or disabled; it never changes an agent's tool definitions. `/agent` decides which tools an agent has. A call is checked
in this order: the agent's server `off` (offline), the agent's permission (`deny` or unlisted: not offered), then a tool
disabled in `/mcp` and a disconnected server.

### Creating an agent in the window

In the `/agent` list, `c` copies the highlighted agent to a new one. kc asks for:

1. **A name**, filled in as `<agent>-copy`. A name is ASCII letters, digits, `-` and `_`, and no agent may have it already
   (in any case), nor may `agents\<name>.json` or `.jsonc` exist. A name that can't be used is said, and the prompt comes
   back with what you typed.
2. **A colour**, from a list with each row drawn in its colour: `Random` (first and preselected: a colour from the list
   that no other agent uses, shown in the row), a dozen colours that read well on a dark terminal, `Type a hex…` (a
   `#rrggbb` colour, checked as the loader checks `color`), or `None` (no colour).

Esc at either step cancels, and nothing is written. Then kc writes `agents\<name>.json`, reads the config again and
opens the new agent's tools screen; leaving it returns to the list with the new agent highlighted. The session stays on
its agent: switch with Enter.

The copy is the original file as written, every key in its place, with only `name` and `color` changed (`color` left out
for `None`). A `.jsonc` agent, or a `.json` one with comments, can be copied; the copy is a `.json` file, so the
comments are lost, as the name prompt says. A copy of an agent loaded with `--agent` from another folder has its
relative paths made absolute, as kc resolves them when it loads that file (`systemPromptFile`, `compaction.promptFile`,
`skills` folders and script paths in hook commands), so the copy in `agents\` works as the original does. Everything
else about the new agent, its system prompt included, is edited in its file.

## Commands

A command is a tool you define: it runs one existing tool with prepared parameters, and the model supplies only the
arguments you declared. This opens part of `bash` (or of an MCP tool) without opening the rest. A command is always
allowed, because writing it in the agent file is the approval, and the tool it wraps may itself be on `deny`.

In the example above, `run_tests` lets the model run `dotnet test` on a folder of its choosing and nothing else.

| Key | Meaning |
|---|---|
| `description` | What the model sees as the tool's description |
| `tool` | The tool it wraps: a file tool, `bash`, `webfetch`, or an MCP tool by its full name |
| `arguments` | The arguments the model gives, by name |
| `parameters` | The wrapped tool's parameters. `{@name}` is where the argument `name` goes |

An argument has a `type`, a `description`, and optionally a `default`; without a default it is required.

| Type | Meaning |
|---|---|
| `path` | A file or folder. Checked like a file tool's path, and quoted for the shell in a command that wraps `bash` |
| `shell` | Text passed to the shell as one word, never read as shell syntax |
| `number` | A number and nothing else |
| `string` | Any text, inserted as written. In a command that wraps `bash` this gives the model raw shell text |

For `string` and `number` in another language's text, `quote` is the symbol the value is wrapped in and `escape`
the text put in front of that symbol inside the value. For example `"quote": "'", "escape": "'"` turns `it's` into
`'it''s'` for SQL.

A malformed command does not stop the agent from loading: `kc` warns, naming the file and the command, and leaves
that command out.

## Skills

A skill is a folder with a `SKILL.md`: frontmatter with `name` and `description`, then the instructions. An agent
lists the folders it takes skills from:

```json
"skills": [
  "%USERPROFILE%/.config/kitsunecode/skills",
  { "folder": "C:/work/skills", "names": ["release-notes"] }
]
```

The model sees each skill's name and description and loads the full text with the `skill` tool, which the agent
gets without listing it. Skills from any other folder are never picked up.

## Hooks

A hook is an external command that runs on an event. It gets JSON on standard input and may answer with JSON on
standard output.

| Event | Runs | Can |
|---|---|---|
| `SessionStart` | When a session starts, is resumed or is compacted | Add context to the system prompt |
| `PreToolUse` | Before a tool call | Deny the call |
| `PostToolUse` | After a tool call that worked | Add text to the result |
| `PostToolUseFailure` | After a tool call that failed | Add text to the result |
| `PreCompact` | Before compaction | Supply the summary instructions |
| `PostCompact` | After compaction | Read the summary |
| `Stop` | When the model answers without calling a tool | Make the model continue |

Each hook has a `command`, an optional `match` (a pattern with `*` on the tool name, for the tool events) and a
`timeoutMs` (`60000` by default).

- **Input** always has `session_id`, `cwd`, `hook_event_name`, `timestamp`, `agent` and `model`. Tool events add
  `tool_name`, `tool_input` and `tool_use_id`.
- **Output** on exit code 0 is JSON, or nothing:
  - `{"hookSpecificOutput":{"hookEventName":"PostToolUse","additionalContext":"…"}}` adds context.
  - `{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"…"}}`
    denies a call.
  - `{"decision":"block","reason":"…"}` on `Stop` continues the turn with `reason` as the next message.
- **Exit code 2** blocks, with standard error as the reason.
- A `PreToolUse` hook that cannot start, times out or prints something that is not JSON blocks the call. For other
  events a failed hook is logged and ignored.

The format follows Claude Code's command hooks, so hooks written for it mostly work unchanged.

## Limits

`limits` ends a run cleanly when one is reached. None is set by default, and `kc run` can override each on its
command line.

| Key | Meaning |
|---|---|
| `maxWallTime` | The whole run, as a duration such as `45m`, `90s` or `1h30m` |
| `maxToolCalls` | Tool calls in one run |
| `maxSteps` | Model calls in one run |

`onOutputLimit` decides what happens when a reply is cut off at the model's output limit:

```json
"onOutputLimit": {
  "action": "retry",
  "message": "Output limit reached. Carry on directly and break the work into smaller pieces.",
  "maxRetries": 2
}
```

`action` is `stop` (the default) or `retry`, which sends `message` to the model so it carries on, at most
`maxRetries` times in a row.

`textRepeatLimit` stops a reply that is caught in a loop instead of letting it run to the output limit. While the
reasoning or the answer streams, `kc` checks whether it ends with the same passage, word for word, that many times
in a row, the repeats together being at least 2,000 characters. Such a reply is stopped and kept in the session
marked as incomplete, but not sent to the model again; the model is told why and asked once more. If the next reply
loops too, the run ends with the limit `textRepeatLimit`. A passage that changes a little each time is not caught.

## Compaction

When the conversation reaches a share of the model's context window, `kc` replaces the older part with a summary
written by the same model. Nothing is deleted from the stored session.

| Key | Default | Meaning |
|---|---|---|
| `compaction.at` | The model's, then `config.json` | The share of the context window that triggers it |
| `compaction.keepTurns` | `2` | The latest turns kept word for word |
| `compaction.keepSteps` | `6` | Steps kept word for word when compacting inside a turn |
| `compaction.prompt` | Built in | The instructions for the summary |
| `compaction.promptFile` | | The same from a file. Give one of the two, not both |
