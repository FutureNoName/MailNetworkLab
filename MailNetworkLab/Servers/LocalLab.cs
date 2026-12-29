using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using MailNetworkLab.Logging;
using MailNetworkLab.Network;
using MailNetworkLab.Scenarios;

namespace MailNetworkLab.Servers;

internal sealed class LocalLab : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime;
    private readonly CertificateSet _certificates = new();
    private readonly List<Task> _workers = [];
    private readonly ScenarioSource _source;
    private readonly Journal _journal;
    private readonly ConcurrentDictionary<(Route Route, Service Service), long> _holdStarted = new();

    private LocalLab(ScenarioSource source, Journal journal, CancellationToken cancellation)
    {
        _source = source;
        _journal = journal;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    }

    public X509Certificate2 BaselineCertificate => _certificates.Baseline;

    public static async Task<LocalLab> StartAsync(IReadOnlyList<Route> routes, ScenarioSource source, Journal journal,
        IReadOnlyList<(int Port, Route Destination)> submissions, CancellationToken cancellation)
    {
        _ = source.Read();
        var lab = new LocalLab(source, journal, cancellation);
        try
        {
            foreach (var route in routes)
            {
                foreach (var service in Enum.GetValues<Service>().Where(service => service != Service.All))
                {
                    if (service == Service.Dns)
                    {
                        lab.BindDns(route);
                    }
                    else
                    {
                        lab.Listen(route.Address, route.Port(service), (client, id, ct) =>
                            lab.RunFixtureAsync(client, id, route, service, ct));
                    }
                }
            }

            foreach (var (port, destination) in submissions)
            {
                var relay = new MailRelay(destination, journal);
                lab._workers.Add(relay.RunAsync(lab._lifetime.Token));
                lab.Listen(IPAddress.Loopback, port, (client, _, ct) => relay.SubmitAsync(client.GetStream(), ct));
            }

            return lab;
        }
        catch
        {
            await lab.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(_workers).ConfigureAwait(false);
        }
        finally
        {
            _certificates.Dispose();
            _lifetime.Dispose();
        }
    }

    private void Listen(IPAddress address, int port, Func<TcpClient, long, CancellationToken, Task> handle)
    {
        var listener = new TcpListener(address, port) { ExclusiveAddressUse = true };
        listener.Start(backlog: 32);
        _workers.Add(RunTcpAsync(listener, handle, _lifetime.Token));
    }

    private async Task RunTcpAsync(TcpListener listener, Func<TcpClient, long, CancellationToken, Task> handle,
        CancellationToken cancellation)
    {
        long sequence = 0;
        try
        {
            // Fixed worker count bounds open sessions without leaving detached tasks at teardown.
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => WorkerAsync())).ConfigureAwait(false);
        }
        finally
        {
            listener.Stop();
        }

        async Task WorkerAsync()
        {
            try
            {
                while (!cancellation.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(cancellation).ConfigureAwait(false);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    deadline.CancelAfter(TimeSpan.FromSeconds(40));
                    try
                    {
                        client.NoDelay = true;
                        await handle(client, Interlocked.Increment(ref sequence), deadline.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                    {
                        // Normal stop or stalled session reached the lab deadline.
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or
                        LocalTlsFixtureException or ArgumentException or JsonException)
                    {
                        _journal.Record(listener.LocalEndpoint.ToString()!, "tcp", "session-ended", ex.GetType().Name);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // Normal stop.
            }
        }
    }

    private async Task RunFixtureAsync(TcpClient client, long id, Route route, Service service, CancellationToken cancellation)
    {
        var faults = new EffectiveFaults(route.Control ? Scenario.Clean : _source.Read(), route, service);
        var label = service.ToString();
        Log("accepted", string.Join(',', faults.Ids));
        if (faults.Reset(id))
        {
            client.LingerState = new LingerOption(true, 0);
            Log("reset");
            return;
        }

        if (faults.Has(Fault.GracefulClose))
        {
            Log("closed-before-greeting");
            client.Client.Shutdown(SocketShutdown.Send);
            return;
        }

        var network = client.GetStream();
        var holdKey = (route, service);
        var holdDuration = faults.Longest(Fault.ResidualHold);
        var holding = holdDuration != 0 && _holdStarted.TryGetValue(holdKey, out var started) &&
            Stopwatch.GetElapsedTime(started).TotalMilliseconds < holdDuration;
        if (holding || faults.Has(Fault.Blackhole))
        {
            Log(holding ? "residual-hold" : "blackhole");
            await network.CopyToAsync(Stream.Null, 4096, cancellation).ConfigureAwait(false);
            return;
        }

        using var shaped = new ShapedStream(network, faults.For(Flow.Upload), faults.For(Flow.Download), phase => Log(phase));
        var cert = faults.Has(Fault.ExpiredCertificate) ? _certificates.Expired
            : faults.Has(Fault.UnexpectedCertificate) ? _certificates.Alternate : _certificates.Baseline;
        await Fixtures.RunAsync(shaped, service, faults, cert, (stage, detail) =>
        {
            if (stage == "keyword-rejected" && holdDuration != 0)
            {
                _holdStarted[holdKey] = Stopwatch.GetTimestamp();
            }

            Log(stage, detail);
        }, cancellation)
            .ConfigureAwait(false);
        return;

        void Log(string stage, string? detail = null) => _journal.Record(route.Label, label, stage, detail);
    }

    private void BindDns(Route route)
    {
        var udp = new UdpClient(new IPEndPoint(route.Address, route.Port(Service.Dns)));
        _workers.Add(RunDnsAsync(udp, route, _lifetime.Token));
    }

    private async Task RunDnsAsync(UdpClient udp, Route route, CancellationToken cancellation)
    {
        using (udp)
        {
            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    var request = await udp.ReceiveAsync(cancellation).ConfigureAwait(false);
                    var faults = new EffectiveFaults(route.Control ? Scenario.Clean : _source.Read(), route, Service.Dns);
                    var response = DnsFixture.Answer(request.Buffer, faults, route.Address);
                    _journal.Record(route.Label, "Dns", response is null ? "no-response" : "response", string.Join(',', faults.Ids));
                    if (response is not null)
                    {
                        await udp.SendAsync(response, request.RemoteEndPoint, cancellation).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ex is SocketException or IOException or JsonException or ArgumentException)
                {
                    _journal.Record(route.Label, "Dns", "request-ended", ex.GetType().Name);
                }
            }
        }
    }

    private sealed class CertificateSet : IDisposable
    {
        public X509Certificate2 Baseline { get; } = Create("Baseline");
        public X509Certificate2 Alternate { get; } = Create("Alternate");
        public X509Certificate2 Expired { get; } = Create("Expired", expired: true);

        public void Dispose()
        {
            Baseline.Dispose();
            Alternate.Dispose();
            Expired.Dispose();
        }

        private static X509Certificate2 Create(string label, bool expired = false)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest($"CN=MailNetworkLab {label}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            foreach (var host in new[] { "localhost", "mail.test", "control.test", "blocked.test" })
            {
                san.AddDnsName(host);
            }

            request.CertificateExtensions.Add(san.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            var now = DateTimeOffset.UtcNow;
            using var certificate = request.CreateSelfSigned(now.AddDays(-5), expired ? now.AddDays(-1) : now.AddDays(1));
            // Schannel (Windows) cannot serve TLS with the ephemeral key of a freshly created certificate; a PFX round trip fixes that.
            return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), password: null);
        }
    }
}
