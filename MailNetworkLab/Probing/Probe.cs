using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using DnsClient;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;
using MailNetworkLab.Network;
using MailNetworkLab.Servers;

namespace MailNetworkLab.Probing;

internal static class Probe
{
    public static async Task<Observation> RunAsync(Route route, Service service, string host, bool startTls,
        X509Certificate2? pin, int timeoutMs, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeoutMs);
        var ct = deadline.Token;
        var elapsed = Stopwatch.StartNew();
        var stage = "dns";
        var bytes = 0;
        string? tlsDetail = null;
        try
        {
            var dns = new LookupClient(new LookupClientOptions(new IPEndPoint(route.Address, route.Port(Service.Dns)))
            {
                Retries = 0, UseCache = false, ThrowDnsErrors = false, UseTcpFallback = false,
                Timeout = TimeSpan.FromMilliseconds(timeoutMs),
            });
            var answer = await dns.QueryAsync(host, QueryType.A, cancellationToken: ct).ConfigureAwait(false);
            var code = answer.Header.ResponseCode.ToString();
            var addresses = answer.Answers.ARecords().Select(record => record.Address).ToArray();
            if (answer.HasError || addresses.Length == 0)
            {
                return Result(code, "No usable address; TCP was not reached.");
            }

            if (addresses.Length != 1 || !addresses[0].Equals(route.Address))
            {
                return Result("unexpected-answer", string.Join(", ", addresses.Select(address => address.ToString())));
            }

            if (service == Service.Dns)
            {
                return Result("ok", addresses[0].ToString());
            }

            stage = "tcp";
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(route.Address, route.Port(service), ct).ConfigureAwait(false);
            if (service == Service.Http)
            {
                stage = "http";
                using var stream = new NetworkStream(socket);
                await stream.WriteAsync("GET / HTTP/1.1\r\nHost: mail.test\r\nConnection: close\r\n\r\n"u8.ToArray(), ct)
                    .ConfigureAwait(false);
                var status = await Fixtures.ReadLineAsync(stream, ct).ConfigureAwait(false);
                if (status is null)
                {
                    return Result("eof");
                }

                while (await Fixtures.ReadLineAsync(stream, ct).ConfigureAwait(false) is { Length: > 0 })
                {
                }

                stage = "http-body";
                var buffer = new byte[4096];
                int count;
                while ((count = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
                {
                    bytes += count;
                }

                return Result(status.StartsWith("HTTP/1.1 200 ", StringComparison.Ordinal) && bytes == 16384 ? "ok" : "unexpected-response", status);
            }

            var options = service is Service.SmtpTls or Service.ImapTls ? SecureSocketOptions.SslOnConnect
                : startTls ? SecureSocketOptions.StartTls : SecureSocketOptions.None;
            stage = options switch
            {
                SecureSocketOptions.StartTls => "starttls-or-mail-protocol",
                SecureSocketOptions.SslOnConnect => "tls-or-mail-greeting",
                _ => "mail-protocol",
            };
            var imap = service is Service.Imap or Service.ImapTls;
            using MailService client = imap ? new ImapClient() : new SmtpClient();
            client.ServerCertificateValidationCallback = (_, cert, _, errors) =>
            {
                var now = DateTime.UtcNow;
                var validTime = cert is X509Certificate2 x509 && now >= x509.NotBefore.ToUniversalTime() && now <= x509.NotAfter.ToUniversalTime();
                tlsDetail = !validTime ? "certificate expired or not yet valid" : pin is not null && !pin.Equals(cert)
                    ? "certificate differs from lab pin" : errors.ToString();
                return pin is null ? errors == SslPolicyErrors.None
                    : validTime && pin.Equals(cert) && (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0;
            };
            if (client is ImapClient imapClient)
            {
                await imapClient.ConnectAsync(socket, host, route.Port(service), options, ct).ConfigureAwait(false);
            }
            else
            {
                await ((SmtpClient)client).ConnectAsync(socket, host, route.Port(service), options, ct).ConfigureAwait(false);
            }

            return Result("ok", client.IsSecure ? client.SslProtocol.ToString() : null);
        }
        catch (Exception ex) when (!cancellation.IsCancellationRequested && ex is OperationCanceledException or
            DnsResponseException or SocketException or IOException or ProtocolException or CommandException or
            SslHandshakeException or NotSupportedException or TimeoutException)
        {
            return ex switch
            {
                SslHandshakeException => new(route.Label, "tls", tlsDetail is null && deadline.IsCancellationRequested ? "timeout" :
                    "handshake-failed", elapsed.ElapsedMilliseconds, tlsDetail, bytes),
                SocketException socket => Result(socket.SocketErrorCode.ToString()),
                OperationCanceledException or TimeoutException => Result("timeout"),
                DnsResponseException => Result(deadline.IsCancellationRequested || ex.InnerException is TimeoutException ? "timeout" : "dns-error"),
                _ => Result(ex.GetType().Name),
            };
        }

        Observation Result(string status, string? detail = null) =>
            new(route.Label, stage, status, elapsed.ElapsedMilliseconds, detail, bytes);
    }
}
