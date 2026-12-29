using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MailNetworkLab.Network;
using MailNetworkLab.Scenarios;

namespace MailNetworkLab.Servers;

internal static class Fixtures
{
    private static readonly byte[] HttpBody = Enumerable.Repeat((byte)'x', 16 * 1024).ToArray();

    public static async Task RunAsync(Stream stream, Service service, EffectiveFaults faults, X509Certificate2 certificate,
        Action<string, string?> log, CancellationToken cancellation)
    {
        if (service == Service.Http)
        {
            await RunHttpAsync(stream, faults, log, cancellation).ConfigureAwait(false);
            return;
        }

        var smtp = service is Service.Smtp or Service.SmtpTls;
        var implicitTls = service is Service.SmtpTls or Service.ImapTls;
        using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
        if (implicitTls)
        {
            await HandshakeAsync(tls, faults, certificate, log, cancellation).ConfigureAwait(false);
        }

        if (smtp)
        {
            await RunSmtpAsync(stream, tls, implicitTls, faults, certificate, log, receive: null, cancellation).ConfigureAwait(false);
        }
        else
        {
            await RunImapAsync(stream, tls, implicitTls, faults, certificate, log, cancellation).ConfigureAwait(false);
        }
    }

    private static Task HandshakeAsync(SslStream tls, EffectiveFaults faults, X509Certificate2 certificate,
        Action<string, string?> log, CancellationToken cancellation) =>
        tls.AuthenticateAsServerAsync(async (_, hello, _, token) =>
        {
            if (faults.Has(Fault.TlsName) && string.Equals(hello.ServerName, "blocked.test", StringComparison.OrdinalIgnoreCase))
            {
                log("tls-name-rejected", "blocked.test");
                throw new LocalTlsFixtureException();
            }

            if (faults.Has(Fault.TlsReset))
            {
                log("tls-reset", null);
                throw new LocalTlsFixtureException();
            }

            if (faults.Has(Fault.TlsStall))
            {
                log("tls-stall", null);
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }

            var selection = faults.Has(Fault.ExpiredCertificate) ? "expired" :
                faults.Has(Fault.UnexpectedCertificate) ? "alternate" : "baseline";
            log("tls-certificate-selected", selection);
            return new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
#pragma warning disable CA5397 // Deliberate TLS 1.2 cap for this isolated test fixture only.
                EnabledSslProtocols = faults.Has(Fault.Tls12Only) ? SslProtocols.Tls12 : SslProtocols.None,
#pragma warning restore CA5397
            };
        }, state: null, cancellation);

    internal static Task RunSubmissionAsync(Stream raw, Func<LabMail, bool> receive, CancellationToken cancellation) =>
        RunSmtpAsync(raw, null, false, null, null, static (_, _) => { }, receive, cancellation);

    private static async Task RunSmtpAsync(Stream raw, SslStream? tls, bool secure, EffectiveFaults? faults,
        X509Certificate2? certificate, Action<string, string?> log, Func<LabMail, bool>? receive, CancellationToken cancellation)
    {
        Stream wire = secure ? tls! : raw;
        if (faults?.Has(Fault.MailReject) == true)
        {
            log("mail-rejected", "421");
            await ReplyAsync(wire, "421 4.7.0 Lab policy rejection", cancellation).ConfigureAwait(false);
            return;
        }

        await ReplyAsync(wire, "220 mail.test ESMTP MailNetworkLab", cancellation).ConfigureAwait(false);
        var hasSender = false;
        var hasRecipient = false;
        var offerTls = tls is not null && faults?.Has(Fault.StartTlsUnavailable) != true;
        for (var i = 0; i < 64 && await ReadLineAsync(wire, cancellation).ConfigureAwait(false) is { } line; i++)
        {
            var verb = line.Split(' ', 2)[0].ToUpperInvariant();
            string reply;
            switch (verb)
            {
                case "EHLO":
                    if (!secure && faults?.Has(Fault.StartTlsUnavailable) == true)
                    {
                        log("starttls-not-advertised", null);
                    }

                    reply = !secure && offerTls
                        ? "250-mail.test\r\n250-STARTTLS\r\n250 SIZE 65536"
                        : "250-mail.test\r\n250 SIZE 65536";
                    break;
                case "HELO":
                case "NOOP":
                    reply = "250 mail.test";
                    break;
                case "STARTTLS" when !secure && offerTls:
                    await ReplyAsync(wire, "220 Ready to start TLS", cancellation).ConfigureAwait(false);
                    await HandshakeAsync(tls!, faults!, certificate!, log, cancellation).ConfigureAwait(false);
                    wire = tls!;
                    secure = true;
                    hasSender = hasRecipient = false;
                    continue;
                case "MAIL" when line.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase):
                    hasSender = true;
                    hasRecipient = false;
                    reply = "250 2.1.0 Sender accepted by fixture";
                    break;
                case "RCPT" when hasSender && line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase):
                    hasRecipient = true;
                    reply = "250 2.1.5 Recipient accepted by fixture";
                    break;
                case "DATA" when hasRecipient:
                    await ReplyAsync(wire, "354 End with <CRLF>.<CRLF>; synthetic mail only", cancellation).ConfigureAwait(false);
                    var mail = await ReadMessageAsync(wire, cancellation).ConfigureAwait(false);
                    if (mail is null)
                    {
                        await ReplyAsync(wire, "550 5.7.0 Expected bounded synthetic lab mail with a valid X-Lab-Id", cancellation).ConfigureAwait(false);
                        return;
                    }

                    hasSender = hasRecipient = false;
                    if (receive is null && mail.Marked && faults?.Has(Fault.MailKeywordReject) == true)
                    {
                        log("keyword-rejected", mail.Id.ToString("N"));
                        reply = "550 5.7.1 Synthetic marker rejected by local fixture";
                    }
                    else if (receive is null && faults?.Has(Fault.MailAcceptedDiscard) == true)
                    {
                        log("accepted-discarded", mail.Id.ToString("N"));
                        reply = "250 2.0.0 Accepted";
                    }
                    else if (receive is null)
                    {
                        log("received", mail.Id.ToString("N"));
                        reply = "250 2.0.0 Recorded in the local inbox journal";
                    }
                    else
                    {
                        reply = receive(mail) ? "250 2.0.0 Queued" : "451 4.3.2 Local lab queue full";
                    }

                    break;
                case "RSET":
                    hasSender = hasRecipient = false;
                    reply = "250 Reset";
                    break;
                case "QUIT":
                    await ReplyAsync(wire, "221 2.0.0 Bye", cancellation).ConfigureAwait(false);
                    return;
                default:
                    reply = "502 5.5.1 Command unavailable in lab";
                    break;
            }

            await ReplyAsync(wire, reply, cancellation).ConfigureAwait(false);
        }
    }

    private static async Task<LabMail?> ReadMessageAsync(Stream wire, CancellationToken cancellation)
    {
        var remaining = 65536;
        var id = Guid.Empty;
        var payload = 0;
        var marked = false;
        var headers = true;
        while (remaining > 0 && await ReadLineAsync(wire, cancellation).ConfigureAwait(false) is { } line)
        {
            if (line == ".")
            {
                return id == Guid.Empty ? null : new LabMail(id, Math.Clamp(payload, 1, LabMail.MaxPayload), marked);
            }

            if (headers && line.StartsWith("X-Lab-Id: ", StringComparison.OrdinalIgnoreCase))
            {
                _ = Guid.TryParseExact(line.AsSpan(10).Trim(), "N", out id);
            }
            else if (headers && line.Length == 0)
            {
                headers = false;
            }
            else if (!headers)
            {
                marked |= line.Contains(LabMail.Marker, StringComparison.Ordinal);
                if (line != LabMail.Marker)
                {
                    payload += line.Length;
                }
            }

            remaining -= line.Length + 2;
        }

        return null;
    }

    private static async Task RunImapAsync(Stream raw, SslStream tls, bool secure, EffectiveFaults faults,
        X509Certificate2 certificate, Action<string, string?> log, CancellationToken cancellation)
    {
        Stream wire = secure ? tls : raw;
        if (faults.Has(Fault.MailReject))
        {
            log("mail-rejected", "BYE");
            await ReplyAsync(wire, "* BYE Lab policy rejection", cancellation).ConfigureAwait(false);
            return;
        }

        const string capabilities = "IMAP4rev1 LOGINDISABLED";
        await ReplyAsync(wire, "* OK MailNetworkLab IMAP4rev1", cancellation).ConfigureAwait(false);
        for (var i = 0; i < 64 && await ReadLineAsync(wire, cancellation).ConfigureAwait(false) is { } line; i++)
        {
            var parts = line.Split(' ', 3);
            if (parts.Length < 2 || parts[0].Length is < 1 or > 32 || !parts[0].All(char.IsAsciiLetterOrDigit))
            {
                await ReplyAsync(wire, "* BAD Expected a tagged command", cancellation).ConfigureAwait(false);
                continue;
            }

            var tag = parts[0];
            var canUpgrade = !secure && !faults.Has(Fault.StartTlsUnavailable);
            switch (parts[1].ToUpperInvariant())
            {
                case "CAPABILITY":
                    if (!secure && !canUpgrade)
                    {
                        log("starttls-not-advertised", null);
                    }

                    await ReplyAsync(wire, $"* CAPABILITY {capabilities}{(canUpgrade ? " STARTTLS" : "")}\r\n{tag} OK CAPABILITY completed", cancellation)
                        .ConfigureAwait(false);
                    break;
                case "STARTTLS" when canUpgrade:
                    await ReplyAsync(wire, $"{tag} OK Begin TLS", cancellation).ConfigureAwait(false);
                    await HandshakeAsync(tls, faults, certificate, log, cancellation).ConfigureAwait(false);
                    wire = tls;
                    secure = true;
                    break;
                case "NOOP":
                    await ReplyAsync(wire, $"{tag} OK NOOP completed", cancellation).ConfigureAwait(false);
                    break;
                case "LOGOUT":
                    await ReplyAsync(wire, $"* BYE Logging out\r\n{tag} OK LOGOUT completed", cancellation).ConfigureAwait(false);
                    return;
                default:
                    await ReplyAsync(wire, $"{tag} NO Command unavailable in lab", cancellation).ConfigureAwait(false);
                    break;
            }
        }
    }

    private static async Task RunHttpAsync(Stream stream, EffectiveFaults faults, Action<string, string?> log,
        CancellationToken cancellation)
    {
        if (await ReadLineAsync(stream, cancellation).ConfigureAwait(false) is not { } request)
        {
            return;
        }

        for (var i = 0; i < 32; i++)
        {
            var header = await ReadLineAsync(stream, cancellation).ConfigureAwait(false);
            if (header is null)
            {
                return;
            }

            if (header.Length == 0)
            {
                var blocked = faults.Has(Fault.HttpBlock) ||
                    (faults.Has(Fault.HttpRedirect) && request.StartsWith("GET /lab-notice ", StringComparison.Ordinal));
                var redirected = !blocked && faults.Has(Fault.HttpRedirect);
                if (blocked || redirected)
                {
                    log(blocked ? "http-block" : "http-redirect", blocked ? "451" : "302");
                }

                var body = blocked ? "Blocked by the local MailNetworkLab fixture.\n"u8.ToArray() : redirected ? [] : HttpBody;
                var status = blocked ? "451 Unavailable For Legal Reasons" : redirected ? "302 Found" : "200 OK";
                var redirect = redirected ? "Location: /lab-notice\r\n" : "";
                await ReplyAsync(stream, FormattableString.Invariant(
                    $"HTTP/1.1 {status}\r\n{redirect}Content-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n"),
                    cancellation).ConfigureAwait(false);
                await stream.WriteAsync(body, cancellation).ConfigureAwait(false);
                return;
            }
        }
    }

    private static Task ReplyAsync(Stream stream, string line, CancellationToken cancellation) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"), cancellation).AsTask();

    internal static async Task<string?> ReadLineAsync(Stream stream, CancellationToken cancellation)
    {
        var line = new StringBuilder();
        var next = new byte[1];
        // No read-ahead: don't consume bytes from the TLS handshake at a STARTTLS boundary.
        while (line.Length < 4096 && await stream.ReadAsync(next.AsMemory(), cancellation).ConfigureAwait(false) == 1)
        {
            if (next[0] == '\n')
            {
                return line.ToString().TrimEnd('\r');
            }

            line.Append((char)next[0]);
        }

        return null;
    }
}
