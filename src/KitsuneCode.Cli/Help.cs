namespace KitsuneCode.Cli;

/// <summary><c>kc --help</c>: the commands and the exit codes.</summary>
internal static class Help
{
    public const string Text = """
        kc: the KitsuneCode agent harness.

        Commands:
          kc [--continue | --session <id>] [--agent <name or .json file>] [--model <provider/key>] [--driver ansi|windows|dotnet]   the full-screen view
          kc run [--agent <name or .json file>] [--model <provider/key>] [--session <id> | --continue] [--cwd <dir>] [--max-wall-time 45m]
                 [--max-tool-calls N] [--max-steps N] [--elicitation decline|cancel] < prompt.txt
          kc run --cli-interactive [--idle-timeout 30m] [the options above] [< first-prompt.txt]
                 headless, alive between turns; asks wait for kc answer; ends with kc end, Ctrl+C or SIGTERM
          kc sessions [--folder <path> | --all] [--json]   kc sessions delete <id>        kc sessions move <id> <folder>
          kc projects                                  kc projects move <old folder> <new folder>
          kc export <id> [--text] [--out file]         kc compact <id>
          kc providers [--json]                        the providers, their models, which are enabled and the default
          kc models enable|disable <provider/key>      turn a model on or off (not the default; not in a .jsonc file)

        Running sessions (every command takes --json; the output then has a formatVersion):
          kc sessions --live [--all]                   live sessions of this folder (--all: every folder)
          kc status <id>                               one session's details
          kc read <id> [--last N | --from <message id> | --context] [--subagents]   the stored events as JSON lines (--from: only those after a message;
                                                       --context: what the model sees; --subagents: with the sub-agent runs)
          kc stats <id>                                turns, steps, finishes, tool calls, tokens, compactions, kc messages, time
          kc send <id> [text] [--image <file>]... [--wait [--timeout 10m] | --events]   a message: steering while a turn runs, else it starts one
          kc wait <id> [--timeout 10m]                 until the turn ends or the session asks for input
                                                       wait and send --wait print the final answer on stdout (--json: the done
                                                       event instead; --quiet: nothing, only the exit code, read it with kc read)
          kc pending <id>                              what the session waits for, each with an id
          kc answer <id> <pending id> <answer>         allow | always | deny; decline | cancel | '{json}';
                                                       per question an option label, other:<text>, a|b for several
          kc agent <id> <name>   kc model <id> <provider/key>   kc effort <id> <level>   between turns only
          kc command <id> <command> [argument]         a console command: title, undo, continue, clear, compact, review, goal, loop, cd,
                                                       agent, model, effort, mcp, or a skill (kc command --help)
          kc mcp <id>                                  the session's MCP servers: state, tools, error
          kc queue <id>                                the messages waiting for the running turn
          kc unqueue <id> <queued id>                  take a queued message back
          kc cancel <id>                               stop the running turn, like Esc Esc
          kc end <id>                                  end a kc run --cli-interactive session
          kc events <id> [--from <message id>] [--until-done [--timeout 10m]]   follow the live events as JSON lines

        Exit codes:
          0    done (a turn that finished; a command that worked)
          1    failure, a session that is not live, or a refused request
          2    usage error, or a session that is open in another kc
          3    a run limit was reached
          4    kc wait / kc send --wait and the like: the session is waiting for input (see kc pending)
          5    kc wait / kc send --wait and the like: the --timeout ran out
          6    the run ended with finish "context": the context is full and compaction can't make room
          7    a goal run ended with finish "scheduled": the model set a wake-up, and the session goes on by itself
          130  the turn was cancelled (Esc Esc, kc cancel, Ctrl+C in kc run)

        kc <command> --help (or kc help <command>) explains one command and its options.
        """;

    private const string SwitchTopic = """
        kc agent <id> <name>
        kc model <id> <provider/key>
        kc effort <id> <level>

        Switch a live session's agent, model or reasoning level, like /agent, /model and /effort in the window.
        Only between turns: refused while a turn runs.

          --json    the result as JSON, with a formatVersion

        Example:
          kc model ses_01ab example/fast
        """;

    private static readonly Dictionary<string, string> Topics = new()
    {
        ["run"] = """
            kc run [options] < prompt.txt
            kc run --cli-interactive [--idle-timeout 30m] [options] [< first-prompt.txt]

            Run one turn without the window. The prompt is read from standard input. Standard output is JSON lines,
            one event per line: session (first, with the id), reasoning, text, tool_start, tool_end, usage,
            compaction, error and done (last, with the finish reason and totals). Diagnostics go to standard error.

            Nobody can answer a prompt in a plain run: a tool call that would ask is refused and the run carries on.

              --agent <name or .json file>   the agent (default: the configured default agent)
              --model <provider/key>         the model (default: the agent's, then the default model)
              --session <id>                 add the turn to this session
              --continue                     add the turn to the latest session of the working folder
              --cwd <dir>                    the working folder (default: the current folder)
              --max-wall-time <duration>     stop after this long, for example 45m, 90s or 1h30m
              --max-tool-calls <N>           stop after N tool calls
              --max-steps <N>                stop after N model calls
              --elicitation decline|cancel   the answer to an MCP server's form (default: decline)

              --cli-interactive              stay alive between turns: asks wait for kc answer, the next turn starts
                                             with kc send, and it ends with kc end, Ctrl+C or SIGTERM
              --idle-timeout <duration>      with --cli-interactive: end after this long without a turn and with
                                             nothing scheduled (a /loop or the model's wake-up keeps it alive)

            Exit codes: 0 finished, 1 failure, 2 usage error or the session is open in another kc, 3 a run limit was
            reached, 6 the context is full, 130 cancelled.

            Example (PowerShell):
              "Run the tests and fix what fails" | kc run --agent build --max-wall-time 30m
            """,
        ["sessions"] = """
            kc sessions [--folder <path> | --all] [--json]
            kc sessions --live [--all] [--json]
            kc sessions delete <id>
            kc sessions move <id> <folder>

            List, delete or move stored sessions. A session belongs to the folder it was started in.

              (no option)       the sessions of the current folder
              --folder <path>   the sessions of another folder
              --all             the sessions of every folder
              --live            only the sessions that are open in a kc now, with pid, agent, model and state
              --json            the list as JSON, with a formatVersion

              delete <id>            delete a session and its log folder; refused while it is open in a kc
              move <id> <folder>     give a session another working folder

            Example:
              kc sessions --live --all
            """,
        ["projects"] = """
            kc projects
            kc projects move <old folder> <new folder>

            List every folder that has sessions, marking folders that no longer exist as missing. move points all
            sessions of one folder at another, for a project that was moved or renamed.

            Example:
              kc projects move C:\old\repo C:\new\repo
            """,
        ["export"] = """
            kc export <id> [--text] [--out file]

            Write one session as JSON: its messages with their parts, the agent configurations it used and the usage
            of every model call. Without --out it goes to standard output. The format is in docs/export-format.md.
            With --text it writes the transcript as plain text instead, for a person to read.

            Example:
              kc export ses_01ab --out session.json
              kc export ses_01ab --text
            """,
        ["compact"] = """
            kc compact <id>

            Compact a stored session now: the older part of the conversation is replaced by a summary in what is sent
            to the model. Nothing is deleted from the session. Writes the same JSON-line events as kc run. For a
            live session (a window or a kc run --cli-interactive), use kc command <id> compact.
            """,
        ["providers"] = """
            kc providers [--json]

            List the providers with their type, address and file, and under each its models: the name to use
            (provider/key), the model id, and whether it is enabled or the default. A single provider shows the model
            its server has loaded. A provider whose account kc can read also shows its balance.

              --json    the same as JSON, with a formatVersion

            Providers are added and removed in the window with /providers, or by editing providers\<name>.json.
            """,
        ["models"] = """
            kc models enable <provider/key>
            kc models disable <provider/key>

            Turn a model on or off. A disabled model keeps its entry but cannot be picked. The default model cannot
            be disabled, and a provider file named .jsonc is never changed.

            Example:
              kc models disable example/old
            """,
        ["status"] = """
            kc status <id> [--json]

            One session's details, such as its agent, model, state (idle, running or waiting for input) and context
            use. Read from the running kc when the session is live, otherwise from the store.
            """,
        ["read"] = """
            kc read <id> [--last N | --from <message id> [--last N] | --context] [--subagents] [--json]

            Print a session's stored history as events, one JSON object per line: a session line, then each message as
            its user message, reasoning, text, tool_start, tool_end and compaction events, the same events kc events
            streams. It reads the store, so it also works for a session that is not live. For a transcript to read,
            use kc export --text.

              --last <N>     only the last N messages
              --from <id>    only the events after that message, for a client that has everything up to it (no session
                             line). When the message is gone (an undo or a clear took it away), or more than --last N
                             messages came after it, the first line is a reset event: drop what you have and take what
                             follows as the history. Name a message you have in full: a tool result or text added
                             to the named message afterwards is not sent again. After being cut off in the middle
                             of a reply, name the message before it and drop the unfinished one
              --context      what the model sees instead of the history: after a compaction its summary first, then the
                             messages it kept and everything since (no other option)
              --subagents    include the runs of its sub-agents (their events carry a subagentId)
              --json         accepted, and changes nothing
            """,
        ["stats"] = """
            kc stats <id> [--json]

            Totals of a session: turns, steps, finish reasons, tool calls, tokens, compactions and time.
            """,
        ["send"] = """
            kc send <id> [text] [--image <file>]... [--wait [--timeout 10m] [--quiet] | --events [--timeout 10m]] [--json]

            Send a message to a live session. While a turn runs it is steering, picked up in that turn; otherwise it
            starts a turn. Without text the message is read from standard input. Everything after -- is text, for a
            message that starts with a dash.

              --image <file>         attach an image file (png, jpg, gif or webp), as an image attached in the window; repeat for
                                     several. A model that can't see images refuses the message
              --wait                 wait until the turn ends or the session asks for input, like kc wait
              --timeout <duration>   with --wait: give up after this long (exit code 5); the session carries on
              --quiet                with --wait: print nothing, only the exit code
              --json                 with --wait: the done event, not the answer
              --events               print the turn's events as JSON lines, from the user event to done, on one connection
                                     attached before the message is delivered; not with --wait or --quiet; a refusal goes
                                     to standard error with exit 1 before any event

            Exit codes with --wait or --events: 0 finished, 1 failure or not live, 3 a run limit, 4 waiting for input (see
            kc pending), 5 the timeout ran out, 6 the context is full, 7 a goal waits for the model's wake-up,
            130 cancelled.

            Example:
              kc send ses_01ab "Also update the tests" --wait --timeout 20m
            """,
        ["wait"] = """
            kc wait <id> [--timeout 10m] [--quiet | --json]

            Wait until the session's turn ends or it asks for input, then print the final answer. A turn can stop for
            input several times, so a script loops: wait, and on exit code 4 use kc pending and kc answer.
            Ctrl+C stops waiting and does not touch the session.

              --timeout <duration>   give up after this long (exit code 5)
              --quiet                print nothing, only the exit code
              --json                 the done event, not the answer

            Exit codes: 0 finished, 1 failure or not live, 3 a run limit, 4 waiting for input, 5 the timeout ran
            out, 6 the context is full, 7 a goal waits for the model's wake-up, 130 cancelled.
            """,
        ["pending"] = """
            kc pending <id> [--json]

            List what a session is waiting for, each with an id for kc answer: a permission request (the tool and
            its input), an MCP server's form (message and fields) or a question (the questions and their options).
            """,
        ["answer"] = """
            kc answer <id> <pending id> <answer> [--events [--timeout 10m]]

            Answer something a session waits for (see kc pending). The answer depends on what it is:

              a permission    allow | always | deny            always: for the rest of the session
              a form          '{"field":"value"}' | decline | cancel      the JSON may come from standard input
              a question      one value per question: an option's label, other:<text>, or a|b for several
                              labels; decline declines

            The dialog in the window closes when the answer arrives. Whoever answers first wins.

              --events        go on to print the turn's events as JSON lines, attached before the answer is given,
                              from the answered event until the turn ends or asks again (exit code 4), as
                              kc send --events does; --timeout as for kc wait

            Example:
              kc answer ses_01ab p1 allow
              kc answer ses_01ab p1 allow --events
            """,
        ["command"] = """
            kc command <id> <command> [argument] [--wait [--timeout 10m] [--quiet] | --events [--timeout 10m]] [--json]

            Run a console command of a live session, as the slash command does in the window, but without asking:
            the window confirms /undo and /clear, kc command carries them out. The argument is everything after the
            command name. Without --json it prints the result; with it, the session's status, the result text and for
            undo the prompt taken back and the files its turn changed. A refused command changes nothing and exits 1.
            Not available to a process a tool started.

              title <text>             rename the session (works during a turn)
              cd [folder]              move the session's working folder; alone it prints the current one (works during a turn)
              undo                     take back the last prompt and its turn
              clear                    delete all messages, keeping the id and title
              continue                 carry on a turn that stopped, without a message
              compact                  compact the context now
              review <text>            have a reviewer check the session's work against the text; it answers complete,
                                       incomplete, impossible or no answer, with a reason (a user message, source review, in the conversation)
              goal [text]              work until a reviewer says the text holds, as one run of worker turns and reviews (complete or impossible
                                       ends it, the goal is then removed); alone it removes the goal (works during a turn)
              loop [interval prompt]   send the prompt that long from now, then after each turn it starts (minutes, or 30s,
                                       5m, 1h; 1m to 24h), replacing the loop; alone it clears the schedule (works during a turn)
              agent <name>             switch agent
              model <provider/key>     switch model
              effort <level>           set the reasoning level
              mcp connect|reconnect|disconnect <server>   for this session only
              <skill> [text]           the agent's skill of that name, then the text, as one message; steers a running turn

            Only title, cd without a folder, goal without text, loop and a skill work while a turn runs; the others are refused: wait for the
            turn (kc wait) or stop it (kc cancel) first. compact, continue, review, goal with text and a skill reply once the run has started;
            kc wait gives the outcome (a compaction finishes as compacted or nothing, a review as its verdict: complete,
            incomplete, impossible or no answer; a goal when its loop ends: complete, impossible, paused,
            no answer, scheduled or the finish of a turn that cannot go on); --wait does the waiting and --events
            prints the run's events until its done, as kc send does, for these commands only (a usage error on another
            built-in command). A command that reaches a window
            while a dialog is open is refused. A built-in command wins over a skill of the same name. After --
            everything is text, so an argument can start with --.

            Examples:
              kc command ses_01ab title "Fix the login bug"
              kc command ses_01ab undo --json
              kc command ses_01ab mcp reconnect docs
            """,
        ["agent"] = SwitchTopic,
        ["model"] = SwitchTopic,
        ["effort"] = SwitchTopic,
        ["mcp"] = """
            kc mcp <id> [--json]

            The MCP servers of a live session, one line each: name, transport (stdio or http), state (connected, failed,
            ...), number of tools and the error of a failed one. The state is the running session's; it is not stored.
            To reconnect a server: kc command <id> mcp reconnect <server>.
            """,
        ["queue"] = """
            kc queue <id> [--json]

            The messages waiting for the running turn to take them as steering, oldest first, each with an id (q1, q2, ...),
            its text and its images. Empty between turns.
            """,
        ["unqueue"] = """
            kc unqueue <id> <queued id> [--json]

            Take a message back out of the queue (the id is in kc queue) and print it. A message the turn has taken already
            is no longer queued: the command then fails with exit 1.
            """,
        ["cancel"] = """
            kc cancel <id> [--json]

            Stop a session's running turn, like pressing Esc twice. A plain kc run then exits with code 130; a window
            and a kc run --cli-interactive session stay open.
            """,
        ["end"] = """
            kc end <id> [--json]

            End a kc run --cli-interactive session. It exits with code 0 and the session is released.
            """,
        ["events"] = """
            kc events <id> [--from <message id> [--last N]] [--until-done [--timeout 10m]]

            Follow a live session's events as JSON lines, the same events kc run writes, until the session ends (the
            last line is then a closed event) or you press Ctrl+C. Stopping the follow does not stop the turn: that is
            kc cancel. A stream that ends without a closed event (the session's process was killed) is exit code 1.

              --from <id>      first the events after that message, as kc read --from gives them (with its reset), then
                               the live ones on the same connection, with nothing lost or repeated between
              --last <N>       with --from: never more than the last N messages
              --until-done     end where kc wait ends, with its exit codes: the turn ended (done is the last line), the
                               session waits for input (4), or the timeout ran out (5); at once on an idle session
              --timeout <d>    with --until-done: give up after this long
            """,
    };

    public static IReadOnlyCollection<string> Commands => Topics.Keys;

    /// <summary>The help of one command, for <c>kc &lt;command&gt; --help</c> and <c>kc help &lt;command&gt;</c>; null when there is none.</summary>
    public static string? For(string command) => Topics.TryGetValue(command, out var topic) ? topic : null;

    /// <summary>The command whose help the arguments ask for, or null when they ask for none.</summary>
    public static string? RequestedTopic(string[] args) => args switch
    {
        ["help", var command] => command,
        [var command, "--help" or "-h"] when !command.StartsWith('-') => command,
        _ => null,
    };
}
