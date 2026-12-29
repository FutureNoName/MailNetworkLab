using System.CommandLine;
using MailNetworkLab.Logging;
using MailNetworkLab.Network;
using MailNetworkLab.Scenarios;
using MailNetworkLab.Servers;
using static MailNetworkLab.Commands.CommandOptions;
using static MailNetworkLab.Commands.LabEndpoints;

namespace MailNetworkLab.Commands;

/// <summary>Starts the simulated mail, DNS and HTTP servers.</summary>
internal static class ServeCommand
{
    public static Command Create()
    {
        var state = State();
        var mode = Default("--mode", Mode.Portable, "Portable or isolated packet topology.");
        var node = Default("--node", Side.A, "Packet mode: which endpoint namespace this process is running in.");
        var port = Port();
        var prefix = new Option<string?>("--cert-out") { Description = "Write a public lab certificate to a new PEM file." };
        var command = new Command("serve", "Start the SMTP, IMAP, DNS, HTTP and submission fixtures.")
        {
            state, mode, node, port, prefix,
        };
        command.SetAction(async (parse, ct) =>
        {
            var backend = parse.GetValue(mode);
            var side = parse.GetValue(node);
            var basePort = parse.GetValue(port);
            EnsureNamespace(backend, side, basePort);
            var source = new ScenarioSource(parse.GetValue(state)?.FullName);
            if (backend == Mode.Portable && source.Read().Active.Any(rule => ScenarioFile.IsPacket(rule.Kind)))
            {
                Console.Error.WriteLine("Packet faults are inert in portable mode; use the Linux packet launcher.");
            }

            var routes = Enum.GetValues<Direction>()
                .Where(direction => backend == Mode.Portable || Destination(direction) == side)
                .SelectMany(direction => new[] { Topology.Get(backend, direction, false, basePort), Topology.Get(backend, direction, true, basePort) })
                .ToArray();
            var submissions = Enum.GetValues<Side>().Where(end => backend == Mode.Portable || side == end)
                .Select(end => (basePort + 40 + (int)end, Topology.Get(backend, From(end), false, basePort))).ToArray();
            await using var lab = await LocalLab.StartAsync(routes, source, new Journal(Console.Out), submissions, ct).ConfigureAwait(false);
            if (parse.GetValue(prefix) is { } file)
            {
                await using var writer = new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
                await writer.WriteLineAsync(lab.BaselineCertificate.ExportCertificatePem().AsMemory(), ct).ConfigureAwait(false);
            }

            Console.Error.WriteLine($"READY {backend} {side} (JSONL journal on stdout; Ctrl+C stops)");
            foreach (var route in routes)
            {
                Console.Error.WriteLine($"{route.Label,-10} {route.Address}:{route.BasePort}–{route.BasePort + 5}");
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        });
        return command;
    }
}
