# The command line

`kc` with no command opens the full-screen window. Every other use is a command, and everything a person can do to
a running session in the window, a script or another agent can do with these commands.

`kc --help` lists the commands and exit codes. `kc <command> --help` (or `kc help <command>`) explains one command
and its options. `kc --version` prints the version.

| Command | Does |
|---|---|
| [`kc`](#the-window) | Open the window |
| [`kc run`](#kc-run) | Run one turn without the window |
| [`kc sessions`](#kc-sessions), [`kc projects`](#kc-projects) | List, delete and move stored sessions |
| [`kc export`](#kc-export), [`kc compact`](#kc-compact) | Export or compact a stored session |
| [`kc providers`](#kc-providers), [`kc models`](#kc-models) | List providers; turn models on and off |
| [`kc status`](#kc-status), [`kc read`](#kc-read), [`kc stats`](#kc-stats), [`kc events`](#kc-events) | Look at a session |
| [`kc send`](#kc-send), [`kc wait`](#kc-wait) | Talk to a live session and wait for it |
| [`kc mcp`](#kc-mcp), [`kc queue`](#kc-queue), [`kc unqueue`](#kc-unqueue) | A live session's MCP servers and queued messages |
| [`kc pending`](#kc-pending), [`kc answer`](#kc-answer) | See and answer what a session waits for |
| [`kc agent`](#kc-agent-kc-model-kc-effort), `kc model`, `kc effort` | Switch a live session's agent, model or reasoning level |
| [`kc command`](#kc-command) | Run a console command (`title`, `undo`, `compact` and more) of a live session |
| [`kc cancel`](#kc-cancel), [`kc end`](#kc-end) | Stop a turn; end an interactive run |

## Conventions

- **Session ids** look like `ses_01ab…`. `kc sessions` shows them, and `kc run` prints the id in its first event.
- **Live** means the session is open in a `kc` process now: a window or a run. Commands that act on a session
  (`send`, `wait`, `pending`, `answer`, `agent`, `model`, `effort`, `command`, `cancel`, `end`, `events`) need a live one.
  `status`, `read`, `stats`, `export` and `compact` work from the store.
- **One process per session.** A session that is open in one `kc` cannot be opened by another.
- **`--json`** is taken by every command that prints something. The output then has a `formatVersion`.
- **Options belong to their command.** An option a command does not take is a usage error (exit code 2), also when
  another command has it. The error is followed by that command's help.
- **Durations** are written like `45m`, `90s`, `2h` or `1h30m`.
- **Text on standard input.** A prompt or message is read from standard input as UTF-8, because shells mangle
  quotes in arguments.
- **Output is UTF-8.** Every command writes standard output and standard error as UTF-8, whatever the console's code
  page is.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Done: a turn that finished, or a command that worked |
| 1 | A failure, a session that is not live, or a refused request |
| 2 | A usage error, or a session that is open in another `kc` |
| 3 | A run limit was reached |
| 4 | `kc wait`, `kc send --wait`, `kc events --until-done` and the like: the session is waiting for input |
| 5 | The same: the `--timeout` ran out |
| 6 | The context is full and compaction cannot make room |
| 7 | A goal run ended because the model scheduled a wake-up: the session goes on by itself when it fires (see [`kc command`](#kc-command)) |
| 130 | The turn was cancelled |

## The window

```
kc [--continue | --session <id>] [--agent <name or .json file>] [--model <provider/key>] [--driver ansi|windows|dotnet]
```

| Option | Meaning |
|---|---|
| `--continue` | Open the latest session of the current folder |
| `--session <id>` | Open that session |
| `--agent <name or .json file>` | Start with that agent: a name from `agents\`, or the path of an agent file |
| `--model <provider/key>` | Start with that model |
| `--driver ansi\|windows\|dotnet` | The terminal driver, for a terminal the default does not suit |

Without `--continue` or `--session` it starts a new session in the current folder.

## kc run

```
kc run [options] < prompt.txt
kc run --cli-interactive [--idle-timeout 30m] [options] [< first-prompt.txt]
```

Runs one turn without the window. The prompt comes on standard input. Standard output is JSON lines, one event
per line: `session` first (with the id), then `user`, `reasoning`, `text`, `tool_start`, `tool_end`, `usage`, `compaction`
and `error` as they happen, and `done` last with the finish reason and totals. Diagnostics go to standard error.
The session is saved as it goes, so a killed run leaves its record.

| Option | Meaning |
|---|---|
| `--agent <name or .json file>` | The agent. Default: the configured default agent |
| `--model <provider/key>` | The model. Default: the agent's, then the default model |
| `--session <id>` | Add the turn to that session |
| `--continue` | Add the turn to the latest session of the working folder |
| `--cwd <dir>` | The working folder. Default: the current folder |
| `--max-wall-time <duration>` | Stop after this long |
| `--max-tool-calls <N>` | Stop after N tool calls |
| `--max-steps <N>` | Stop after N model calls |
| `--elicitation decline\|cancel` | The answer to an MCP server's form. Default: `decline` |
| `--cli-interactive` | Stay alive between turns; see below |
| `--idle-timeout <duration>` | With `--cli-interactive`: end after this long without a turn and with nothing scheduled (a loop or the model's wake-up keeps the run alive; see [Scheduled turns](../README.md#scheduled-turns)) |

The three limits override the agent's own `limits`.

**A plain run never waits.** Nobody can answer a prompt, so a tool call that would ask is refused with a reason the
model can act on, and the run carries on. An agent for unattended runs has its working tools on `allow`. While it
runs, the session is live: `kc send` steers it, `kc cancel` stops it and `kc events` follows it.

**`--cli-interactive`** keeps the process alive between turns. Asks are not refused: they wait as pending input for
`kc answer`. After a turn it waits for the next `kc send`, and it ends with `kc end`, Ctrl+C or SIGTERM. The first
prompt on standard input is optional. The session starts and writes its `session` line without waiting for standard
input to end, so a caller that keeps the pipe open still gets the id; a prompt written there is sent once the input
ends.

```powershell
"Run the tests and fix what fails" | kc run --agent build --max-wall-time 30m
```

## kc sessions

```
kc sessions [--folder <path> | --all] [--json]
kc sessions --live [--all] [--json]
kc sessions delete <id>
kc sessions move <id> <folder>
```

A session belongs to the exact folder it was started in. Without an option the command lists the current folder's
sessions.

| Option | Meaning |
|---|---|
| `--folder <path>` | The sessions of another folder |
| `--all` | The sessions of every folder |
| `--live` | Only the sessions that are open in a `kc` now, with pid, agent, model and state |

`delete` removes a session and its log folder, and is refused while the session is open in a `kc`. `move` gives a
session another working folder.

## kc projects

```
kc projects
kc projects move <old folder> <new folder>
```

Lists every folder that has sessions and marks the ones that no longer exist as missing. `move` points all
sessions of one folder at another, for a project that was moved or renamed.

## kc export

```
kc export <id> [--text] [--out file]
```

Writes one session as JSON, to standard output or to the file after `--out`. The format is described in
[export-format.md](export-format.md). With `--text` it writes the transcript as plain text instead, for a person to read:
each message with its text, and one line per tool call with the first lines of its output.

## kc compact

```
kc compact <id>
```

Compacts a stored session now and writes the same JSON-line events as `kc run`. For a live session (a window or a
`--cli-interactive` run), use [`kc command <id> compact`](#kc-command).

## kc providers

```
kc providers [--json]
```

Lists the providers with their type, address and file, and under each its models: the name to use, the model id,
and whether it is enabled or the default. A `single` provider shows what its server has loaded, and a provider
whose account `kc` can read shows its balance. See [providers.md](providers.md).

## kc models

```
kc models enable <provider/key>
kc models disable <provider/key>
```

Turns a model on or off. The default model cannot be disabled, and a provider file named `.jsonc` is never
changed.

## kc status

```
kc status <id> [--json]
```

One session's details, such as its agent, model, state and context use. It asks the running `kc` when the session
is live and reads the store otherwise. A session with a goal (see [`kc command`](#kc-command)) shows it, and `--json` has it as `goal`, null for a regular session; so does each entry of `kc sessions --json`.
A session with something scheduled (see [Scheduled turns](../README.md#scheduled-turns)) shows one line per entry, with its
kind, due time and description or prompt, and `kc sessions` marks it with `next: <time>`. `--json` has `schedule`, an array
of `{ "kind": "wakeup" | "loop", "description", "prompt", "interval", "due" }`: `description` is null for a loop,
`interval` is in seconds (the wake-up's delay or the loop's interval), and `due` is UTC (null while the turn a loop
started runs). It is empty when nothing is scheduled; each entry of `kc sessions --json` has it too.

## kc read

```
kc read <id> [--last N | --from <message id> [--last N] | --context] [--subagents] [--json]
```

Prints the stored history as events, one JSON object per line, in the format described under [Events](#events). The
first line is the `session` line (the session's last agent and model), then each message gives its `user` event, or its
`reasoning`, `text`, `tool_start`, `tool_end` or `compaction` events. A message's text comes as one event per part
and no line has an `eventId`. It reads the store, so it also works for a session that is not live. `--last N` gives
only the last N messages, and `--subagents` includes the runs of the session's sub-agents, their events marked with a
`subagentId`. `--json` is accepted and changes nothing. For a transcript to read, use [`kc export --text`](#kc-export).

`--from <message id>` gives only the events after that message, for a client that has everything up to it and wants
the rest (there is no `session` line then, and `--subagents` is not allowed). When the message is no longer in the
session (an `undo` or a `clear` took it away), or when `--last N` is given and more than N messages came after it, the
first line is a [`reset`](#events) event: drop what you have, and take what follows as the history, which after a
`clear` may be nothing. Without a `reset` the lines continue directly from the message.

Name a message you have in full. What changes in the named message afterwards is not sent again: the `tool_end` of
a call that was still running, or the rest of a reply that was still being written. A user message is always
complete. A reply is complete once you have seen what follows it: its `usage` event, a `tool_end` for each of its
`tool_start` events, or an event of a later message. A client that was cut off in the middle of a reply names the
message before it and drops what it has of the unfinished one; the catch-up then gives that reply whole.

`--context` prints what the model sees instead of the history, in the same format: after a compaction its
`compaction` event (with the summary) first, then the messages it kept and everything since, with no compacted-away
messages; without a compaction the whole session. It takes no other option. It reads the store, so it answers for a
session that is not live too.

## kc stats

```
kc stats <id> [--json]
```

Totals of a session: turns, steps, finish reasons, tool calls, tokens, compactions and time.

## kc events

```
kc events <id> [--from <message id> [--last N]] [--until-done [--timeout <duration>]]
```

Follows a live session's events as JSON lines, the same events `kc run` writes, until the session ends or you press
Ctrl+C. Stopping the follow never stops the turn; that is `kc cancel`. The last line of a stream that ends because the
session ended is a `closed` event, and `kc events` then exits with 0. A stream that ends without one (the session's
process was killed or crashed) is an error on standard error and exit code 1.

| Option | Meaning |
|---|---|
| `--from <message id>` | Start with the events after that message, as `kc read --from` gives them, all at once, then go on with the live ones on the same connection, with nothing lost or repeated between. A reply being written at that moment is in the first part as it stands, and the rest of its text follows as events. Name a message you have in full, as for [`kc read --from`](#kc-read) |
| `--last N` | With `--from`: never more than the last N messages; see `kc read` for the `reset` |
| `--until-done` | End where `kc wait` ends, with its exit codes: when the turn ends (its `done` event is the last line), when the session waits for input, or after `--timeout`; at once on an idle session |
| `--timeout <duration>` | With `--until-done`: give up after this long. The session carries on |

### Events

Every line that `kc run`, `kc events` and `kc read` print is one JSON object. `type` is always first, then the fields
of the event's own kind, then (for an event of a stored message) `messageId`, `seq`, `agent`, `model` and, for a
sub-agent's, `subagentId`, then `eventId` and `ts`.

| `type` | Fields of its own | Meaning |
|---|---|---|
| `session` | `id`, `agent`, `model`, `resumed` | The session; first line of a run and of `kc read` |
| `user` | `text`, `images`, `synthetic`, `source` | A user message as stored: a prompt, a queued message that joined the turn, or one `kc` wrote itself (`source`: `compaction`, `output limit`, `repeat`, `stop hook`, `working folder`, `review`, `goal`, `wakeup`, `loop`) |
| `reasoning`, `text` | `text` | The model's reasoning or answer. Live it arrives a little at a time, as several events with the same `messageId` whose `text` a client appends: the first piece at once, then what came in during each 100 ms as one event. In `kc read` each part is one event |
| `tool_start` | `callId`, `tool`, `input` | A tool call begins |
| `tool_end` | `callId`, `tool`, `status`, `output`, `truncated`, `ms`, `images` | Its result |
| `compaction` | `trigger`, `summary`, `keepFromSeq`, `promptSeq` | After it the model sees the summary and the messages from `keepFromSeq` on |
| `queued_sent` | `text` | A message sent during a turn joined the conversation |
| `review_started` | `id`, `text` | A review began (`id` is the run id its `subagent` progress events carry, `text` what it checks the work against); live only |
| `usage` | `prompt`, `cached`, `output`, `reasoning`, `finish`, `ms`, `cacheWrite`, `firstTokenMs`, `timings`, `purpose`, `model` | One model call; live only |
| `limit`, `error`, `subagent`, `notice` | | A run limit hit, a problem, a sub-agent's progress, something to show; live only |
| `done` | `finish`, `exit`, `totals` | The turn ended; live only |
| `command` | `name`, `argument`, `result`, `lastSeq` | A console command was carried out (`undo`, `clear`, `title`, `compact`, a skill, ...), from the window or over the pipe; live only. `lastSeq` is the `seq` of the session's last stored message once the command is done, 0 for a session with none: drop every entry of the chat log above it, so an `undo` takes back its turn and a `clear` everything |
| `state` | `status` | The status object (as `kc status --json` returns it, with `lastMessageId` and `lastSeq`) whenever the agent, model, reasoning effort, title, folder or the tools on offer change, and when the session goes between idle, running and waiting for input; live only |
| `pending` | `id`, `kind`, `since`, `details` | The session started waiting for an answer (the item `kc pending` lists); live only |
| `answered` | `id` | That input was answered, or dropped with its run; live only |
| `closed` | | The last line of every stream: this process no longer hosts the session (it exited, or the window opened another one); live only. A stream that ends without it broke |
| `reset` | | The first line of a catch-up (`kc read --from`, `kc events --from`) that does not join onto what the client has: drop everything and take what follows as the history. It has no `eventId` |

An event with a `messageId` is part of the stored conversation and is in `kc read`; an event without one is live only.
`messageId` is the message's id and `seq` its place in the session. `eventId` counts the events of the live stream of one
process up by one, so a gap means events were lost; it is absent in `kc read`. `ts` is the UTC time of the event.

## kc send

```
kc send <id> [text] [--image <file>]... [--wait [--timeout 10m] [--quiet] | --events [--timeout 10m]] [--json]
```

Sends a message to a live session. While a turn runs it is steering, picked up in that turn; otherwise it starts a
turn. Without `text` the message is read from standard input, and everything after `--` is text.

| Option | Meaning |
|---|---|
| `--image <file>` | Attach an image file (png, jpg, gif or webp), as an image attached in the window is; repeat for several. The file is copied into the session's log folder and the `user` event carries the reference. A model that can't see images refuses the message, and so does a file that is not an image |
| `--wait` | Wait until the turn ends or the session asks for input, as `kc wait` does |
| `--timeout <duration>` | With `--wait`: give up after this long. The session carries on |
| `--quiet` | With `--wait`: print nothing, only the exit code |
| `--json` | With `--wait`: print the `done` event, not the answer |
| `--events` | Print the events of the turn that takes the message as JSON lines, from the `user` event to `done`, instead of the answer. One connection, attached before the message is delivered, so nothing is missed. It excludes `--wait` and `--quiet`; `--timeout` applies; the exit code is `kc wait`'s. A refusal goes to standard error with exit 1 before any event |

## kc wait

```
kc wait <id> [--timeout 10m] [--quiet | --json]
```

Waits until the session's turn ends or it asks for input, then prints the final answer. Ctrl+C stops waiting and
does not touch the session. It exits with 0 when the turn finished, 3 for a run limit, 6 when the context is full,
7 when a goal waits for the model's wake-up, 130 when cancelled, 4 when the session waits for input and 5 when
`--timeout` ran out. A session that does not answer
at all is given up with an error: ten seconds after the timeout here, and two minutes after it for `kc send --wait`
and `kc command --wait`.

## kc pending

```
kc pending <id> [--json]
```

Lists what a session is waiting for, each with an id: a permission request, an MCP server's form, or a question.

## kc answer

```
kc answer <id> <pending id> <answer> [--events [--timeout <duration>]]
```

| Waiting for | Answers |
|---|---|
| A permission | `allow`, `always` (for the rest of the session) or `deny` |
| An MCP server's form | `'{"field":"value"}'` (also from standard input), `decline` or `cancel` |
| A question | One value per question: an option's label, `other:<text>`, or `a\|b` for several labels. `decline` declines |

The answer takes the same path as the dialog in the window, so that dialog closes. Whoever answers first wins.

With `--events` the command goes on to print the turn's events as JSON lines, as `kc send --events` does: one
connection, attached before the answer is given, so nothing between the answer and the follow is lost. The first
line is the `answered` event, and the result of the tool call that was waiting follows. It ends where `kc wait`
ends, with its exit codes: 4 when the session asks again, so a script answers and follows in a loop until another
code comes back. A plain `kc events --until-done` started while the session waits for input returns at once with 4
and prints nothing; use `--events` here to follow through an answer.

## kc agent, kc model, kc effort

```
kc agent <id> <name>
kc model <id> <provider/key>
kc effort <id> <level>
```

Switch a live session's agent, model or reasoning level, as `/agent`, `/model` and `/effort` do in the window. Only
between turns: they are refused while a turn runs.

## kc command

```
kc command <id> <command> [argument] [--wait [--timeout 10m] [--quiet] | --events [--timeout 10m]] [--json]
```

Runs a console command of a live session, as the slash command does in the window, with one difference: a command
never asks. The window confirms `/undo` and `/clear` first; `kc command` carries them out. The argument is everything
after the command name, so a title needs no quotes. After `--` everything is text, so an argument can start with `--`.

| Command | Does |
|---|---|
| `title <text>` | Rename the session |
| `cd [folder]` | Move the session's working folder; without a folder, print the current one |
| `undo` | Take back the last prompt and its turn; file changes are not reverted |
| `clear` | Delete all messages, keeping the id and title |
| `continue` | Carry on a turn that stopped, without a message |
| `compact` | Compact the context now |
| `review <text>` | Have a reviewer check the session's work against the text (see below) |
| `goal [text]` | Work until a reviewer says the text holds (see below); without text, remove the goal |
| `loop [interval prompt]` | Send the prompt once the interval has passed, and again that long after each turn it starts (see below); without arguments, clear the schedule |
| `agent <name>`, `model <provider/key>`, `effort <level>` | Switch agent, model or reasoning level, as `kc agent` and the others do |
| `mcp connect|reconnect|disconnect <server>` | Connect or disconnect an MCP server for this session only |
| `<skill> [text]` | The agent's skill of that name, then the text, as one message |

A built-in command wins over a skill of the same name. Editing the configuration (`/providers`, `/mcp` add and remove,
enabling MCP tools) is not a console command here.

While a turn runs only `title`, `cd` without a folder, `goal` without text, `loop` and a skill work (a skill steers the turn, as `kc send` does).
The others are refused and change nothing: wait for the turn with `kc wait`, or stop it with `kc cancel`, and try
again. A command that reaches a window while a dialog is open (a prompt, a picker, a confirmation) is refused too.

`compact`, `continue`, `review`, `goal` with text and a skill reply once the run has started; `kc wait` gives the outcome. A compaction
finishes as `compacted`, or as `nothing` when there was nothing to summarize. With `--wait` the command waits for the run itself,
as `kc send --wait` does (`--timeout` and `--quiet` apply), and with `--events` it prints the run's events as JSON
lines until its `done`, as `kc send --events` does. Both are for these commands only: on any other built-in command they are a usage
error (exit 2), and a name that is no skill of the agent is refused (exit 1); nothing is done.
Without `--json` the result text is printed. With it the output has the session's `status`, the `result` text and,
for `undo`, `undone` with the `prompt` that was taken back and the `changedFiles` of its turn. A refused command
exits with 1.

`review <text>` is `/review` of the window: an in-process reviewer, on the session's current model and effort, judges
whether the text holds for the work in the session. The text is required. It is refused while a turn runs. The reviewer
has the session's agent, tools and permission rules, without `write` and `edit`, and its instructions tell it to
change nothing by any route (the shell and MCP tools stay, as checking needs them); nobody can be asked, so a permission
its rules would ask about is declined. The run finishes as the reviewer's verdict: `complete`, `incomplete` or
`impossible` (exit code 0), or `no answer` (exit code 1) when the model stopped without answering even when asked once
more, or the review hit a limit or failed; a cancelled review finishes as `cancelled`. The answer goes into the session's
conversation as one synthetic user message (`source` `review`): `Review of "<text>": <verdict>: <reason>` (for `no answer`:
that the model failed to answer, and why), so the next prompt the model sees it; a cancelled review adds nothing. It is
the `user` event that `--events` (or `kc events`) carries, after a `review_started` event and the `subagent` progress
events of the run, just before the `done`; `--wait` prints no answer text for a review, since the session's own last
answer is not the review's. The reviewer's own messages are stored with the session as a sub-agent run, so `kc export`
includes them.

`goal <text>` is `/goal` of the window (see [Working towards a goal](../README.md#working-towards-a-goal)): it saves the
text as the session's goal, replacing one, and runs worker turns and reviews until the reviewer answers `complete` or
`impossible`, as one run. The text is the first prompt. It is refused while a turn runs, and `goal` without text removes
the goal (printing `goal removed`, or `no goal set`), which also ends a loop that is running after its current turn. A
prompt (`kc send`) or `continue` on a session with a goal runs the same loop, going on from the end of that turn.
`kc wait`, `kc events` and `--wait` / `--events` wait for the whole loop, not for each turn or review: the one `done` event
comes when the loop ends, and its `finish` is `complete` or `impossible` (exit code 0; the goal is gone), `no answer` or
`paused` (exit code 1; the goal stays), `scheduled` (exit code 7; a worker turn left the model's wake-up pending, so it was not
reviewed, and the wake-up's turn runs the loop again by itself: wait again), the finish of a turn that cannot go on (`limit` 3,
`context` 6, `error` 1), or `cancelled`. A turn or a review that fails on the connection or the server does not end the loop: kc waits, with a notice, and
continues the turn or runs the review again. `kc send` is accepted while the loop runs, also during a review. A child session refuses `goal`. Each round after the first starts with a synthetic user message (`source` `goal`) that carries the goal and
the reviewer's reason, and each review comes as for `review`. The `done` totals are those of the turns, not of the reviews.

`loop <interval> <prompt>` is `/loop` of the window (see [Scheduled turns](../README.md#scheduled-turns)): once the
interval has passed, and again that long after each turn it starts, the session runs a turn on the prompt, started by a
synthetic user message (`source` `loop`). Other turns, such as a prompt sent meanwhile, do not move its due time; when it
comes due during one, it runs as soon as that turn ends. The interval is a number of minutes or `30s`, `5m`, `1h`, from 1
minute to 24 hours; a value outside that is a refusal that names the range. It replaces the session's loop, saying which,
and works while a turn runs. `loop` alone clears the whole schedule, the loop and the model's wake-up (whose turns come with
`source` `wakeup`), and prints what it removed. Only a session that stays open between turns ticks: the window or
an interactive [`kc run`](#kc-run). A plain `kc run`, a child session and a session with a goal refuse `loop`, and a
session with a loop refuses `goal` with text.

`kc command` is refused from a process a tool started, as `kc answer`, `kc agent`, `kc model` and `kc effort` are, so
a model cannot change its own session through its shell tool.

```
kc command ses_01ab title "Fix the login bug"
kc command ses_01ab undo --json
```

## kc mcp

```
kc mcp <id> [--json]
```

The MCP servers of a live session, one line each: name, transport (`stdio` or `http`), state, number of tools and the
error of a failed server. The state is the running session's and is not stored, so a session that is not live is
refused. A server that waits for a [sign-in](configuration.md#servers-that-ask-for-a-sign-in) is `needs sign-in`. With
`--json`: `{"id", "servers": [{"name", "transport", "state", "toolCount", "error", "toolsFromCache"}]}`, where `state`
is the state's name in lower camel case (`needsSignIn` for one waiting for a sign-in). To reconnect a server use
`kc command <id> mcp reconnect <server>`. It never signs in, even sent to a window session: a saved sign-in is used,
and a server that needs one answers `'<server>' needs a sign-in, which can only be done in the window: c on
'<server>' in /mcp`.

## kc queue

```
kc queue <id> [--json]
```

The messages waiting for the running turn to take them as steering, oldest first, each with an id (`q1`, `q2`, ...)
that `kc unqueue` takes. Empty between turns. With `--json`: `{"id", "queued": [{"id", "text", "images"}]}`.

## kc unqueue

```
kc unqueue <id> <queued id> [--json]
```

Takes a message back out of the queue and prints it. A message the turn has taken already is no longer queued: the
command then fails with exit 1 and changes nothing.

## kc cancel

```
kc cancel <id> [--json]
```

Stops the running turn, like pressing Esc twice. A plain `kc run` then exits with code 130. A window and a
`kc run --cli-interactive` session stay open.

## kc end

```
kc end <id> [--json]
```

Ends a `kc run --cli-interactive` session. It exits with code 0.

## Driving a session from a script

Send a message and wait for the answer:

```powershell
kc send ses_01ab "Add a test for the parser" --wait --timeout 30m
```

Exit code 4 means the session stopped to ask something. See what it is, answer, and wait again:

```powershell
kc pending ses_01ab
```

```powershell
kc answer ses_01ab <pending id> allow
```

```powershell
kc wait ses_01ab --timeout 30m
```

A turn can stop for input more than once, so a script repeats the last three steps until `kc wait` exits with
something other than 4.

To start the session yourself and keep it for several turns, use `kc run --cli-interactive` in the background and
read the id from its first output line.
