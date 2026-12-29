using System.CommandLine;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using MailNetworkLab.Network;
using MailNetworkLab.Probing;
using static MailNetworkLab.Commands.CommandOptions;
using static MailNetworkLab.Commands.LabEndpoints;

namespace MailNetworkLab.Commands;

/// <summary>Probes the clean and the impaired path and compares them.</summary>
internal static class CompareCommand
{
    private static readonly JsonSerializerOptions ReportJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static Command Create()
    {
        var mode = Default("--mode", Mode.Portable, "Use portable or packet topology.");
        var from = Default("--from", Side.A, "Initiating side.");
        var service = Default("--service", Service.Smtp, "Protocol fixture to probe.");
        var startTls = new Option<bool>("--starttls") { Description = "Require STARTTLS on the plaintext mail fixture." };
        var cert = new Option<FileInfo?>("--pin") { Description = "Baseline PEM certificate exported by the destination node." };
        var port = Port();
        var host = Default("--host", "blocked.test", "One of blocked.test, control.test and mail.test.");
        var timeout = Default("--timeout-ms", 3500, "Per-path deadline, 100–60000 milliseconds.");
        var command = new Command("compare", "Compare clean and impaired paths. JSON on stdout; exit 1 when the impaired probe fails or control is invalid.")
        {
            mode, from, service, startTls, cert, port, host, timeout,
        };
        command.SetAction(async (parse, ct) =>
        {
            var backend = parse.GetValue(mode);
            var side = parse.GetValue(from);
            var basePort = parse.GetValue(port);
            var deadline = parse.GetValue(timeout);
            var protocol = parse.GetValue(service);
            var name = parse.GetValue(host)!;
            var upgrade = parse.GetValue(startTls);
            if (deadline is < 100 or > 60000 || protocol == Service.All ||
                name is not ("blocked.test" or "control.test" or "mail.test") ||
                (upgrade && protocol is not (Service.Smtp or Service.Imap)))
            {
                throw new ArgumentException("Invalid host, timeout, service or STARTTLS mode.");
            }

            EnsureNamespace(backend, side, basePort);
            using var pin = parse.GetValue(cert) is { } file ? X509Certificate2.CreateFromPem(File.ReadAllText(file.FullName)) : null;
            var direction = From(side);
            var clean = await Probe.RunAsync(Topology.Get(backend, direction, true, basePort), protocol, name, upgrade, pin, deadline, ct).ConfigureAwait(false);
            var impaired = await Probe.RunAsync(Topology.Get(backend, direction, false, basePort), protocol, name, upgrade, pin, deadline, ct).ConfigureAwait(false);
            var verdict = clean.Status != "ok" ? "control-failed" : impaired.Status != "ok" ? "path-difference" : "both-reachable";
            var timingDeltaMs = clean.Status == "ok" && impaired.Status == "ok" ? (long?)(impaired.ElapsedMs - clean.ElapsedMs) : null;
            Console.WriteLine(JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, service = protocol.ToString(), host = name,
                verdict, timingDeltaMs, clean, impaired }, ReportJson));
            return verdict == "both-reachable" ? 0 : 1;
        });
        return command;
    }
}
