using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Sessions;

namespace KitsuneCode.Cli.Headless;

/// <summary>
/// Starts the children of the session tools as <c>kc run --cli-interactive --parent</c> processes of this process, so on
/// Windows they inherit its job and end with it, and anywhere they end by themselves when the parent session is gone.
/// The child's stdout and stderr are read and dropped (a pipe nobody reads would stop it); a child that dies before it
/// names its session is reported with what it wrote to stderr.
/// </summary>
internal sealed class KcChildLauncher(Action<ProcessStartInfo>? configure = null) : IChildLauncher
{
    /// <summary>A child that has had no turn for this long ends; a message to it starts it again where it was.</summary>
    public const string IdleTimeout = "30m";

    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    private readonly Dictionary<string, Process> _children = [];

    public bool IsRunning(string sessionId)
    {
        lock (_children)
        {
            return _children.TryGetValue(sessionId, out var process) && !process.HasExited;
        }
    }

    public async Task<string> StartAsync(ChildStart start, CancellationToken cancellationToken)
    {
        var (file, prefix) = Self();
        var info = new ProcessStartInfo(file)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            WorkingDirectory = Directory.Exists(start.Folder) ? start.Folder : Directory.GetCurrentDirectory(),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in prefix)
        {
            info.ArgumentList.Add(arg);
        }

        foreach (var arg in new[] { "run", "--cli-interactive", "--idle-timeout", IdleTimeout, "--parent", start.ParentId })
        {
            info.ArgumentList.Add(arg);
        }

        if (start.ResumeId is { } resume)
        {
            info.ArgumentList.Add("--session");
            info.ArgumentList.Add(resume);
        }
        else
        {
            info.ArgumentList.Add("--cwd");
            info.ArgumentList.Add(start.Folder);
        }
        if (start.Agent is { Length: > 0 } agent)
        {
            info.ArgumentList.Add("--agent");
            info.ArgumentList.Add(agent);
        }
        if (start.Model is { Length: > 0 } model)
        {
            info.ArgumentList.Add("--model");
            info.ArgumentList.Add(model);
        }
        if (start.Title is { Length: > 0 } title)
        {
            info.ArgumentList.Add("--title");
            info.ArgumentList.Add(title);
        }

        configure?.Invoke(info);
        var process = Process.Start(info) ?? throw new SessionException("The child process could not be started.");
        process.StandardInput.Close();
        var stderr = new StringBuilder();
        _ = Task.Run(
            async () =>
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                {
                    lock (stderr)
                    {
                        stderr.AppendLine(line);
                    }
                }
            },
            CancellationToken.None);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(StartTimeout);
        var otherLines = new StringBuilder();
        try
        {
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                var json = ParseOrNull(line);
                if (json?["type"]?.GetValue<string>() != "session")
                {
                    otherLines.AppendLine(line);
                    continue;
                }
                string id = json["id"]!.GetValue<string>();
                process.EnableRaisingEvents = true;
                process.Exited += (_, _) => Forget(id, process);
                lock (_children)
                {
                    _children[id] = process;
                }

                if (process.HasExited)
                {
                    Forget(id, process); // it ended before the handler was attached
                }

                _ = Task.Run(
                    async () =>
                    {
                        while (await process.StandardOutput.ReadLineAsync() is not null)
                        {
                        }
                    },
                    CancellationToken.None);
                return id;
            }
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new SessionException($"The child did not name its session within {StartTimeout.TotalSeconds:0} s.");
        }
        await process.WaitForExitAsync(cancellationToken);
        string why;
        lock (stderr)
        {
            why = (stderr.ToString() + otherLines).Trim();
        }

        throw new SessionException($"The child process ended before it started a session (exit {process.ExitCode}){(why.Length > 0 ? ": " + why : ".")}");
    }

    private static JsonNode? ParseOrNull(string line)
    {
        try
        {
            return JsonNode.Parse(line);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>This program as a command: <c>kc.exe</c> itself, or <c>dotnet kc.dll</c> when it runs that way.</summary>
    private static (string File, string[] Prefix) Self()
    {
        string self = Environment.ProcessPath ?? throw new SessionException("This process's own path is not known, so it can't start a child.");
        if (!Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return (self, []);
        }

        string dll = Assembly.GetEntryAssembly()?.Location ?? throw new SessionException("This program's own path is not known, so it can't start a child.");
        return (self, [dll]);
    }

    /// <summary>A child that has ended is no longer tracked.</summary>
    private void Forget(string id, Process process)
    {
        lock (_children)
        {
            if (!_children.TryGetValue(id, out var tracked) || !ReferenceEquals(tracked, process))
            {
                return;
            }

            _children.Remove(id);
        }
    }
}
