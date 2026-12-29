using System.Net;
using System.Net.Sockets;
using System.Text;
using MailNetworkLab.Commands;
using MailNetworkLab.Logging;
using MailNetworkLab.Network;
using MailNetworkLab.Scenarios;

namespace MailNetworkLab.Tests;

public sealed class ProxyTests
{
    [Fact]
    public async Task ForwardsThenBlackholesAfterLiveToggleAndResetsOpenSession()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = await ProxyRig.StartAsync([new("cut", Fault.Blackhole, Direction.Ab, Enabled: false)], ct);

        using var open = await rig.ConnectAsync(ct);
        Assert.Equal(0, open.Reply);
        Assert.Equal("ping", await open.EchoAsync("ping", ct));

        rig.Save(rig.Scenario.Set("cut", true));
        // The open session is reset because its rule set changed.
        Assert.True(await open.ClosedWithinAsync(TimeSpan.FromSeconds(3), ct));

        using var cut = await rig.ConnectAsync(ct);
        Assert.Equal(0, cut.Reply); // A blackhole looks connected.
        Assert.Null(await cut.EchoAsync("ping", ct, TimeSpan.FromMilliseconds(400)));
        Assert.Contains("\"blackhole\"", rig.Journal, StringComparison.Ordinal);
        Assert.Contains("reset-after-rule-change", rig.Journal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsPortsOutsideTheAllowList()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = await ProxyRig.StartAsync([], ct);
        using var other = await rig.ConnectAsync(ct, port: 9);
        Assert.Equal(2, other.Reply);
    }

    [Fact]
    public async Task NameFailureAppliesOnlyToHostnameRequests()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = await ProxyRig.StartAsync([new("dns", Fault.DnsNxdomain, Direction.Ab)], ct);
        using var byName = await rig.ConnectAsync(ct, host: "localhost");
        Assert.Equal(4, byName.Reply);
        using var byAddress = await rig.ConnectAsync(ct);
        Assert.Equal(0, byAddress.Reply);
    }

    [Fact]
    public async Task SynRejectRefusesAndSynDropNeverAnswers()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = await ProxyRig.StartAsync([new("reject", Fault.SynReject, Direction.Ab)], ct);
        using (var refused = await rig.ConnectAsync(ct))
        {
            Assert.Equal(5, refused.Reply);
        }

        rig.Save(new Scenario(1, [new("drop", Fault.SynDrop, Direction.Ab)]));
        await Task.Delay(300, ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.ConnectAsync(deadline.Token));
        Assert.Contains("connect-dropped", rig.Journal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TlsResetHitsOnlyTheClientHello()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = await ProxyRig.StartAsync([new("tls", Fault.TlsReset, Direction.Ab)], ct);
        using var client = await rig.ConnectAsync(ct);
        Assert.Equal(0, client.Reply);
        Assert.Equal("EHLO", await client.EchoAsync("EHLO", ct)); // Plain text before STARTTLS passes.

        await client.WriteAsync(ClientHello, ct);
        Assert.True(await client.ClosedWithinAsync(TimeSpan.FromSeconds(3), ct));
        Assert.Contains("tls-reset-after-clienthello", rig.Journal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TlsStallSwallowsTheClientHello()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = await ProxyRig.StartAsync([new("tls", Fault.TlsStall, Direction.Ab, Service.All)], ct);
        using var client = await rig.ConnectAsync(ct);

        await client.WriteAsync(ClientHello, ct);
        Assert.False(await client.ClosedWithinAsync(TimeSpan.FromMilliseconds(400), ct)); // Nothing comes back, nothing closes.
        Assert.Contains("tls-stall-after-clienthello", rig.Journal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new byte[] { 0x16, 0x03, 0x01, 0x00, 0x30, 0x01 }, true)]
    [InlineData(new byte[] { 0x16, 0x03, 0x03, 0x00, 0x30, 0x02 }, false)] // ServerHello
    [InlineData(new byte[] { 0x45, 0x48, 0x4C, 0x4F, 0x0D, 0x0A }, false)] // "EHLO\r\n"
    public void RecognizesClientHello(byte[] data, bool expected) => Assert.Equal(expected, Socks5Proxy.IsClientHello(data));

    private static readonly byte[] ClientHello = [0x16, 0x03, 0x01, 0x00, 0x04, 0x01, 0x00, 0x00, 0x00];

    [Fact]
    public async Task LinksApplyOnlyTheirOwnRouteAndSmtpRules()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = await ProxyRig.StartAsync([new("relay-cut", Fault.Blackhole, Direction.Ab, Service.Smtp)], ct);

        using var ab = await rig.ConnectLinkAsync(Direction.Ab, ct);
        Assert.Null(await ab.EchoAsync("ping", ct, TimeSpan.FromMilliseconds(400)));

        using var ba = await rig.ConnectLinkAsync(Direction.Ba, ct);
        Assert.Equal("ping", await ba.EchoAsync("ping", ct));

        // The SOCKS client reaches a non-mail port, which only "all" rules match.
        using var socks = await rig.ConnectAsync(ct);
        Assert.Equal("ping", await socks.EchoAsync("ping", ct));
        Assert.Contains("\"AB/link\"", rig.Journal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ab:2601:2525", true)]
    [InlineData("BA:2602:2525", true)]
    [InlineData("ab:2601", false)]
    [InlineData("xy:2601:2525", false)]
    [InlineData("ab:2525:2525", false)]
    [InlineData("ab:0:2525", false)]
    public void ParsesForwardSpecifications(string value, bool valid)
    {
        if (valid)
        {
            var (listen, entrance) = ProxyCommand.ParseForward(value);
            Assert.True(IPAddress.IsLoopback(listen.Address));
            Assert.Equal(Service.Smtp, entrance.Service);
            Assert.Equal(2525, entrance.Target!.Port);
        }
        else
        {
            Assert.Throws<ArgumentException>(() => ProxyCommand.ParseForward(value));
        }
    }

    [Theory]
    [InlineData(465, "SmtpTls")]
    [InlineData(587, "Smtp")]
    [InlineData(993, "ImapTls")]
    [InlineData(443, "All")]
    public void MapsDestinationPortsToServices(int port, string service) =>
        Assert.Equal(Enum.Parse<Service>(service), Socks5Proxy.ServiceFor(port));

    private sealed class ProxyRig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop;
        private readonly TcpListener _echo;
        private readonly Task _echoTask;
        private readonly Task _proxyTask;
        private readonly StringWriter _journal;
        private readonly string _path;
        private readonly Dictionary<Direction, int> _links;

        private ProxyRig(string path, Scenario scenario, CancellationToken cancellation)
        {
            _path = path;
            Scenario = scenario;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            _journal = new StringWriter();
            _echo = new TcpListener(IPAddress.Loopback, 0);
            _echo.Start();
            EchoPort = ((IPEndPoint)_echo.LocalEndpoint).Port;
            _echoTask = EchoAsync(_echo, _stop.Token);
            var echo = new IPEndPoint(IPAddress.Loopback, EchoPort);
            var entrances = new[]
            {
                (Listen(), Socks5Proxy.Entrance.Socks(Direction.Ab)),
                (Listen(), Socks5Proxy.Entrance.Link(Direction.Ab, echo)),
                (Listen(), Socks5Proxy.Entrance.Link(Direction.Ba, echo)),
            };
            ProxyPort = Port(entrances[0].Item1);
            _links = new() { [Direction.Ab] = Port(entrances[1].Item1), [Direction.Ba] = Port(entrances[2].Item1) };
            var proxy = new Socks5Proxy(new ScenarioSource(path), new Journal(_journal), new HashSet<int> { EchoPort }, TimeSpan.FromSeconds(2));
            _proxyTask = proxy.RunAsync(entrances, _stop.Token);

            static TcpListener Listen()
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                return listener;
            }

            static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        public Scenario Scenario { get; private set; }
        public int EchoPort { get; }
        public int ProxyPort { get; }
        public string Journal => _journal.ToString();

        public static Task<ProxyRig> StartAsync(Rule[] rules, CancellationToken cancellation)
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
            var scenario = new Scenario(1, rules);
            ScenarioFile.Save(path, scenario);
            return Task.FromResult(new ProxyRig(path, scenario, cancellation));
        }

        public void Save(Scenario scenario)
        {
            Scenario = scenario;
            ScenarioFile.Save(_path, scenario);
        }

        public async Task<Client> ConnectAsync(CancellationToken cancellation, int? port = null, string? host = null)
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, ProxyPort, cancellation);
            var stream = tcp.GetStream();
            await stream.WriteAsync(new byte[] { 5, 1, 0 }, cancellation);
            var greeting = new byte[2];
            await stream.ReadExactlyAsync(greeting, cancellation);
            Assert.Equal(new byte[] { 5, 0 }, greeting);
            var target = (ushort)(port ?? EchoPort);
            byte[] address = host is null ? [1, 127, 0, 0, 1] : [3, (byte)host.Length, .. Encoding.ASCII.GetBytes(host)];
            await stream.WriteAsync((byte[])[5, 1, 0, .. address, (byte)(target >> 8), (byte)target], cancellation);
            var reply = new byte[10];
            await stream.ReadExactlyAsync(reply, cancellation);
            return new Client(tcp, reply[1]);
        }

        public async Task<Client> ConnectLinkAsync(Direction direction, CancellationToken cancellation)
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, _links[direction], cancellation);
            return new Client(tcp, 0);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _echo.Stop();
            await Task.WhenAll(_proxyTask, _echoTask);
            _stop.Dispose();
            File.Delete(_path);
        }

        private static async Task EchoAsync(TcpListener listener, CancellationToken cancellation)
        {
            var sessions = new List<Task>();
            try
            {
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync(cancellation);
                    sessions.Add(Task.Run(async () =>
                    {
                        using (client)
                        {
                            try
                            {
                                await client.GetStream().CopyToAsync(client.GetStream(), cancellation);
                            }
                            catch (Exception ex) when (ex is IOException or OperationCanceledException)
                            {
                                // Test teardown.
                            }
                        }
                    }, CancellationToken.None));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // Stopped.
            }

            await Task.WhenAll(sessions);
        }
    }

    private sealed class Client(TcpClient tcp, byte reply) : IDisposable
    {
        public byte Reply { get; } = reply;

        public async Task<string?> EchoAsync(string text, CancellationToken cancellation, TimeSpan? wait = null)
        {
            var stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(text), cancellation);
            var buffer = new byte[text.Length];
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(wait ?? TimeSpan.FromSeconds(3));
            try
            {
                await stream.ReadExactlyAsync(buffer, deadline.Token);
                return Encoding.ASCII.GetString(buffer);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                return null;
            }
        }

        public Task WriteAsync(byte[] data, CancellationToken cancellation) => tcp.GetStream().WriteAsync(data, cancellation).AsTask();

        public async Task<bool> ClosedWithinAsync(TimeSpan wait, CancellationToken cancellation)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(wait);
            try
            {
                return await tcp.GetStream().ReadAsync(new byte[1], deadline.Token) == 0;
            }
            catch (IOException)
            {
                return true; // Reset.
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                return false;
            }
        }

        public void Dispose() => tcp.Dispose();
    }
}
