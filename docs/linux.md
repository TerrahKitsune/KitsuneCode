# Running kc on Linux

`kc` runs on Linux (for example over SSH); Windows remains the main platform. The config folder is
`~/.config/kitsunecode/`, and `%USERPROFILE%` in a configured path means the home folder, as a leading `~` does.

- **Shell:** the bash tool runs `bash -c` with the first `bash` on the `PATH` (split on `:`), else `/bin/bash`.
  PowerShell is never picked on Linux.
- **Paths:** any path starting with `/` is absolute and paths are case-sensitive. The Git Bash `/c/…` mapping and
  drive letters are Windows-only. `externalPaths` follows the same rules.
- **Image paste:** pasting an image from the clipboard is Windows-only; attach images with `@path` or by dropping the files on the terminal instead.
- **Copying over SSH:** in an SSH session, selecting text and `/copy` send the text to your own terminal's clipboard
  with the OSC 52 escape sequence, since the remote machine's clipboard is not the one you see. Windows Terminal,
  iTerm2, kitty and WezTerm accept it; PuTTY needs "Allow remote to set clipboard"; inside tmux set
  `set -g set-clipboard on`. The conhost window of a plain `powershell.exe` ignores it: run `ssh` in Windows Terminal.
- **Child processes:** Windows ends everything `kc` started with a job object. On Linux `kc` finds its children
  through `/proc` and kills their process trees when it exits, on SIGTERM and on SIGHUP (what an SSH disconnect
  sends). A timeout or cancel kills the command's tree.
  - A process that detaches on purpose (`setsid …`, or whose parent has already exited) is no longer a child and
    survives, so a background server started that way keeps running.
  - `kill -9` of `kc` cannot be cleaned up: its children are left running.
