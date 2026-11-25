namespace KitsuneCode.Cli;

/// <summary><c>kc --help</c>: the commands and the exit codes.</summary>
static class Help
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
          kc export <id> [--out file.json]             kc compact <id>
          kc providers [--json]                        the providers, their models, which are enabled and the default
          kc models enable|disable <provider/key>      turn a model on or off (not the default; not in a .jsonc file)

        Running sessions (every command takes --json; the output then has a formatVersion):
          kc sessions --live [--all]                   live sessions of this folder (--all: every folder)
          kc status <id>                               one session's details
          kc read <id> [--last N] [--subagents]        the transcript, from the store (--subagents: with the sub-agent runs)
          kc stats <id>                                turns, steps, finishes, tool calls, tokens, compactions, kc messages, time
          kc send <id> [text] [--wait [--timeout 10m]] a message: steering while a turn runs, else it starts one
          kc wait <id> [--timeout 10m]                 until the turn ends or the session asks for input
                                                       wait and send --wait print the final answer on stdout (--json: the done
                                                       event instead; --quiet: nothing, only the exit code, read it with kc read)
          kc pending <id>                              what the session waits for, each with an id
          kc answer <id> <pending id> <answer>         allow | always | deny; decline | cancel | '{json}';
                                                       per question an option label, other:<text>, a|b for several
          kc agent <id> <name>   kc model <id> <provider/key>   kc effort <id> <level>   between turns only
          kc cancel <id>                               stop the running turn, like Esc Esc
          kc end <id>                                  end a kc run --cli-interactive session
          kc events <id>                               follow the live events as JSON lines

        Exit codes:
          0    done (a turn that finished; a command that worked)
          1    failure, a session that is not live, or a refused request
          2    usage error, or a session that is open in another kc
          3    a run limit was reached
          4    kc wait / kc send --wait: the session is waiting for input (see kc pending)
          5    kc wait / kc send --wait: the --timeout ran out
          6    the run ended with finish "context": the context is full and compaction can't make room
          130  the turn was cancelled (Esc Esc, kc cancel, Ctrl+C in kc run)
        """;
}
