using System.CommandLine;
using System.Net;
using MailNetworkLab.Network;
using MailNetworkLab.Servers;
using static MailNetworkLab.Commands.CommandOptions;
using static MailNetworkLab.Commands.LabEndpoints;

namespace MailNetworkLab.Commands;

/// <summary>Submits synthetic mail to a local relay.</summary>
internal static class SendCommand
{
    public static Command Create()
    {
        var mode = Default("--mode", Mode.Portable, "Use portable or packet topology.");
        var from = Default("--from", Side.A, "Submitting relay.");
        var port = Port();
        var bytes = Default("--bytes", 1024, "Synthetic payload; 1–32768 bytes.");
        var marked = new Option<bool>("--marked") { Description = "Include the fixed synthetic marker used by mailKeywordReject." };
        var command = new Command("send", "Submit synthetic mail to the selected local relay; prints the correlation ID.") { mode, from, port, bytes, marked };
        command.SetAction(async (parse, ct) =>
        {
            var side = parse.GetValue(from);
            var basePort = parse.GetValue(port);
            EnsureNamespace(parse.GetValue(mode), side, basePort);
            var length = parse.GetValue(bytes);
            if (length is < 1 or > LabMail.MaxPayload)
            {
                throw new ArgumentException("Payload must be 1–32768 bytes.");
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var mail = new LabMail(Guid.NewGuid(), length, parse.GetValue(marked));
            await MailRelay.SendAsync(mail, IPAddress.Loopback, basePort + 40 + (int)side, deadline.Token).ConfigureAwait(false);
            Console.WriteLine(mail.Id.ToString("N"));
        });
        return command;
    }
}
