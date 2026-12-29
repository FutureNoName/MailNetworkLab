using System.Net;
using System.Threading.Channels;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MailNetworkLab.Logging;
using MailNetworkLab.Network;
using MimeKit;

namespace MailNetworkLab.Servers;

internal sealed class MailRelay(Route destination, Journal journal)
{
    private readonly Channel<LabMail> _queue = Channel.CreateBounded<LabMail>(new BoundedChannelOptions(16) { SingleReader = true });
    private readonly object _submitGate = new();

    public Task SubmitAsync(Stream stream, CancellationToken cancellation) =>
        Fixtures.RunSubmissionAsync(stream, mail =>
        {
            lock (_submitGate)
            {
                var accepted = _queue.Writer.TryWrite(mail);
                if (accepted)
                {
                    journal.Record(destination.Label, "Mail", "queued", mail.Id.ToString("N"));
                }

                return accepted;
            }
        }, cancellation);

    public async Task RunAsync(CancellationToken cancellation)
    {
        try
        {
            await foreach (var mail in _queue.Reader.ReadAllAsync(cancellation).ConfigureAwait(false))
            {
                await DeliverAsync(mail, cancellation).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // The demo queue is intentionally volatile.
        }
    }

    private async Task DeliverAsync(LabMail mail, CancellationToken cancellation)
    {
        const int maxAttempts = 6;
        var id = mail.Id.ToString("N");
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            lock (_submitGate)
            {
                journal.Record(destination.Label, "Mail", "attempt", $"{id}:{attempt}");
            }
            try
            {
                await SendAsync(mail, destination.Address, destination.Port(Service.Smtp), deadline.Token).ConfigureAwait(false);
                journal.Record(destination.Label, "Mail", "delivered", id);
                return;
            }
            catch (SmtpCommandException ex) when ((int)ex.StatusCode is >= 500 and <= 599)
            {
                journal.Record(destination.Label, "Mail", "rejected", $"{id}:{(int)ex.StatusCode}");
                return;
            }
            catch (Exception ex) when (!cancellation.IsCancellationRequested &&
                ex is IOException or System.Net.Sockets.SocketException or ProtocolException or CommandException or OperationCanceledException)
            {
                journal.Record(destination.Label, "Mail", attempt == maxAttempts ? "expired" : "deferred", $"{id}:{ex.GetType().Name}");
            }

            if (attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellation).ConfigureAwait(false);
            }
        }
    }

    public static async Task SendAsync(LabMail mail, IPAddress ip, int port, CancellationToken cancellation)
    {
        var body = string.Join("\n", Enumerable.Range(0, (mail.Bytes + 71) / 72)
            .Select(i => new string('x', Math.Min(72, mail.Bytes - (i * 72)))));
        if (mail.Marked)
        {
            body += "\n" + LabMail.Marker;
        }

        using var message = new MimeMessage { Subject = "MailNetworkLab synthetic delivery", Body = new TextPart("plain") { Text = body } };
        message.From.Add(MailboxAddress.Parse("sender@mail.test"));
        message.To.Add(MailboxAddress.Parse("recipient@mail.test"));
        message.Headers.Add("X-Lab-Id", mail.Id.ToString("N"));
        using var client = new SmtpClient();
        await client.ConnectAsync(ip.ToString(), port, SecureSocketOptions.None, cancellation).ConfigureAwait(false);
        await client.SendAsync(message, cancellation).ConfigureAwait(false);
        // The remote 250 is the delivery boundary; a later QUIT failure cannot turn it into a retry.
        await client.DisconnectAsync(quit: false, CancellationToken.None).ConfigureAwait(false);
    }
}
