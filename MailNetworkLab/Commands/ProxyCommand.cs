using System.CommandLine;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using MailNetworkLab.Logging;
using MailNetworkLab.Network;
using MailNetworkLab.Scenarios;
using static MailNetworkLab.Commands.CommandOptions;

namespace MailNetworkLab.Commands;

/// <summary>Applies the stream rules to real mail software such as Delta Chat.</summary>
internal static class ProxyCommand
{
    public static Command Create()
    {
        var state = State(required: true);
        var listen = Default("--listen", "127.0.0.1:25300", "Loopback address and port for SOCKS5 clients, e.g. Delta Chat.");
        var ports = new Option<int[]>("--allow-port")
        {
            Description = "Destination port the client may reach; repeatable. Default: 25, 143, 443, 465, 587, 993.",
            AllowMultipleArgumentsPerToken = true,
        };
        var connect = Default("--connect-timeout-ms", 15000, "Deadline for the proxy's own connection to the mail server, 100–60000 ms.");
        var listenB = new Option<string?>("--listen-b")
        {
            Description = "Optional second SOCKS5 entrance for side B's client; applies the B → A rules, e.g. 127.0.0.1:25301.",
        };
        var forwards = new Option<string[]>("--forward")
        {
            Description = "Server-to-server link route:listenPort:targetPort on loopback, e.g. ab:2601:2525; repeatable. Uses smtp rules.",
            AllowMultipleArgumentsPerToken = true,
        };
        var command = new Command("proxy", "Run loopback entrances that apply the stream rules to real mail software: SOCKS5 for clients, fixed links between local servers.")
        {
            state, listen, ports, connect, listenB, forwards,
        };
        command.SetAction(async (parse, ct) =>
        {
            if (!IPEndPoint.TryParse(parse.GetValue(listen)!, out var endpoint) || !IPAddress.IsLoopback(endpoint.Address) || endpoint.Port == 0)
            {
                throw new ArgumentException("--listen must be a loopback address with a port, e.g. 127.0.0.1:25300.");
            }

            var allowed = parse.GetValue(ports) is { Length: > 0 } custom ? custom.ToHashSet() : Socks5Proxy.DefaultPorts.ToHashSet();
            var timeout = parse.GetValue(connect);
            if (allowed.Any(port => port is < 1 or > 65535) || timeout is < 100 or > 60000)
            {
                throw new ArgumentException("Invalid --allow-port or --connect-timeout-ms.");
            }

            var entrances = new List<(IPEndPoint Listen, Socks5Proxy.Entrance Entrance)> { (endpoint, Socks5Proxy.Entrance.Socks(Direction.Ab)) };
            if (parse.GetValue(listenB) is { } b)
            {
                if (!IPEndPoint.TryParse(b, out var endpointB) || !IPAddress.IsLoopback(endpointB.Address) || endpointB.Port == 0)
                {
                    throw new ArgumentException("--listen-b must be a loopback address with a port, e.g. 127.0.0.1:25301.");
                }

                entrances.Add((endpointB, Socks5Proxy.Entrance.Socks(Direction.Ba)));
            }

            entrances.AddRange((parse.GetValue(forwards) ?? []).Select(ParseForward));
            var source = new ScenarioSource(parse.GetValue(state)!.FullName);
            _ = source.Read();
            var listeners = new List<(TcpListener, Socks5Proxy.Entrance)>();
            try
            {
                foreach (var (address, entrance) in entrances)
                {
                    var listener = new TcpListener(address) { ExclusiveAddressUse = true };
                    listener.Start(backlog: 32);
                    listeners.Add((listener, entrance));
                    Console.Error.WriteLine(entrance.Target is null
                        ? $"READY {entrance.JournalRoute} socks5://{listener.LocalEndpoint} → ports {string.Join(',', allowed.Order())}"
                        : $"READY {entrance.JournalRoute} {listener.LocalEndpoint} → {entrance.Target} (smtp rules)");
                }
            }
            catch
            {
                listeners.ForEach(l => l.Item1.Stop());
                throw;
            }

            Console.Error.WriteLine("JSONL journal on stdout; Ctrl+C stops.");
            var proxy = new Socks5Proxy(source, new Journal(Console.Out), allowed, TimeSpan.FromMilliseconds(timeout));
            await proxy.RunAsync(listeners, ct).ConfigureAwait(false);
        });
        return command;
    }

    /// <summary>Parses route:listenPort:targetPort, e.g. ab:2601:2525. Both ends are 127.0.0.1.</summary>
    internal static (IPEndPoint Listen, Socks5Proxy.Entrance Entrance) ParseForward(string value)
    {
        var parts = value.Split(':');
        if (parts.Length == 3 && parts[0].ToLowerInvariant() is "ab" or "ba"
            && int.TryParse(parts[1], CultureInfo.InvariantCulture, out var listen) && listen is > 0 and < 65536
            && int.TryParse(parts[2], CultureInfo.InvariantCulture, out var target) && target is > 0 and < 65536 && target != listen)
        {
            var direction = parts[0].Equals("ab", StringComparison.OrdinalIgnoreCase) ? Direction.Ab : Direction.Ba;
            return (new IPEndPoint(IPAddress.Loopback, listen), Socks5Proxy.Entrance.Link(direction, new IPEndPoint(IPAddress.Loopback, target)));
        }

        throw new ArgumentException($"--forward \"{value}\" must look like ab:2601:2525 (route:listenPort:targetPort).");
    }
}
