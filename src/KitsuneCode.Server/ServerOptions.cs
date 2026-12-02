using System.Net;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Server;

/// <summary>The command line of <c>kc-server</c>: where it listens and how callers prove who they are.</summary>
internal sealed record ServerOptions(IPEndPoint Listen, string? ApiKey, string KeySource)
{
    public const string Usage = """
        Usage:
          kc-server --listen <ip>:<port> --apikey <key | {env:NAME} | {file:path}>
          kc-server --listen <ip>:<port> --no-auth
        """;

    private static readonly string[] LoopbackHosts = ["localhost", "127.0.0.1", "[::1]"];

    public bool IsLoopback => IPAddress.IsLoopback(Listen.Address);

    /// <summary>The Host header values a request may carry: the listen address, and the loopback names.</summary>
    public string[] AllowedHosts => IsLoopback ? LoopbackHosts : [HostName(Listen.Address), .. LoopbackHosts];

    public static ServerOptions Parse(string[] args)
    {
        string? listen = null, apiKey = null;
        bool noAuth = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--listen":
                    listen = Value(args, ref i);
                    break;
                case "--apikey":
                    apiKey = Value(args, ref i);
                    break;
                case "--no-auth":
                    noAuth = true;
                    break;
                default: throw new ServerUsageException($"unknown argument {args[i]}.");
            }
        }

        var endpoint = ParseListen(listen ?? throw new ServerUsageException("--listen <ip>:<port> is needed."));
        if (apiKey is not null && noAuth)
        {
            throw new ServerUsageException("--apikey and --no-auth exclude each other.");
        }

        if (apiKey is null && !noAuth)
        {
            throw new ServerUsageException("give --apikey, or --no-auth to run without authentication.");
        }

        return noAuth
            ? new ServerOptions(endpoint, ApiKey: null, KeySource: "no authentication")
            : ResolveKey(endpoint, apiKey!);
    }

    /// <summary>What the server prints on stderr when it starts. Never the key itself.</summary>
    public IEnumerable<string> StartupLines()
    {
        yield return $"kc-server listening on http://{Listen} ({KeySource})";
        if (ApiKey is not null)
        {
            yield break;
        }

        yield return IsLoopback
            ? "Warning: no authentication. Any program on this machine can control your sessions."
            : $"WARNING: no authentication on {Listen}. Anyone who can reach this address can run commands as you.";
    }

    private static string Value(string[] args, ref int i) =>
        i + 1 < args.Length ? args[++i] : throw new ServerUsageException($"{args[i]} needs a value.");

    private static IPEndPoint ParseListen(string text)
    {
        if (!IPEndPoint.TryParse(text, out var endpoint) || endpoint.Port == 0)
        {
            throw new ServerUsageException($"--listen takes an IP address and a port, such as 127.0.0.1:8080; got {text}.");
        }

        // A wildcard address has no single Host name to check requests against.
        if (endpoint.Address.Equals(IPAddress.Any) || endpoint.Address.Equals(IPAddress.IPv6Any))
        {
            throw new ServerUsageException("--listen needs a specific address; 0.0.0.0 and [::] are not supported.");
        }

        return endpoint;
    }

    /// <summary>A <c>{env:…}</c> or <c>{file:…}</c> reference is read now; anything else is the key itself.</summary>
    private static ServerOptions ResolveKey(IPEndPoint endpoint, string apiKey)
    {
        if (SecretRef.TryParse(apiKey, out var secret))
        {
            return new ServerOptions(endpoint, secret!.Resolve(), $"key from {secret.Reference}");
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ServerUsageException("--apikey is empty.");
        }

        return new ServerOptions(endpoint, apiKey, "key from the command line");
    }

    private static string HostName(IPAddress address) =>
        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
}
