# KitsuneCode

A coding-agent harness in .NET 10 (Terminal.Gui full-screen UI plus a headless CLI). The plan and feature spec
are in `plans/` (`plans/kitsune-code.md`, `plans/FEATURES.md`).

## Build and test
- `dotnet build KitsuneCode.sln --no-incremental`: 0 warnings, 0 errors (warnings are errors).
- `dotnet test`
- `prototypes/` holds throwaway experiments and is not part of the solution.

## Git
- Agents may commit freely on the current branch. Stage only the files your change touches.
- Never push.

## Secrets
Never read, print or log secret values (API key files, environment variables referenced as `{env:…}`). Config
files refer to secrets with `{file:…}` / `{env:…}` and never contain them.
