using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using MailNetworkLab.Logging;
using MailNetworkLab.Network;
using MailNetworkLab.Probing;
using MailNetworkLab.Scenarios;
using MailNetworkLab.Servers;

namespace MailNetworkLab.Tests;

public sealed class LoopbackTests
{
    [Fact]
    public async Task DnsMasksTlsThenLiveToggleExposesTlsRejection()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = await Rig.StartAsync([
            new("dns", Fault.DnsNxdomain, Direction.Ab),
            new("tls", Fault.TlsName, Direction.Ab),
        ], ct);
        var clean = await rig.ProbeAsync(Direction.Ab, true, Service.SmtpTls, ct);
        Assert.Equal("ok", clean.Status);
        var masked = await rig.ProbeAsync(Direction.Ab, false, Service.SmtpTls, ct);
        Assert.Equal("dns", masked.Stage);
        Assert.NotEqual("ok", masked.Status);

        rig.Toggle("dns", false);
        var unmasked = await rig.ProbeAsync(Direction.Ab, false, Service.SmtpTls, ct);
        Assert.Equal("tls", unmasked.Stage);
        Assert.Equal("handshake-failed", unmasked.Status);
        Assert.Equal("ok", (await rig.ProbeAsync(Direction.Ba, false, Service.SmtpTls, ct)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothMailProtocolsSupportStartTls(bool imap)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = await Rig.StartAsync([], ct);
        var result = await rig.ProbeAsync(Direction.Ab, false, imap ? Service.Imap : Service.Smtp, ct, startTls: true);
        Assert.Equal("ok", result.Status);
        Assert.StartsWith("Tls", result.Detail);
    }

    [Fact]
    public async Task StartTlsPolicyLeavesPlaintextAndControlReachable()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = await Rig.StartAsync([new("no-upgrade", Fault.StartTlsUnavailable, Direction.Ab)], ct);
        Assert.Equal("ok", (await rig.ProbeAsync(Direction.Ab, false, Service.Smtp, ct)).Status);
        Assert.Equal("ok", (await rig.ProbeAsync(Direction.Ab, true, Service.Smtp, ct, startTls: true)).Status);
        Assert.Equal("NotSupportedException", (await rig.ProbeAsync(Direction.Ab, false, Service.Smtp, ct, startTls: true)).Status);
    }

    [Fact]
    public async Task FaultsStackAndProbeCountsBytesBeforeStall()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = await Rig.StartAsync([
            new("delay", Fault.Delay, Direction.Ab, Service.Http, Flow.Download, 20),
            new("rate", Fault.Throttle, Direction.Ab, Service.Http, Flow.Download, 4096),
            new("stall", Fault.Stall, Direction.Ab, Service.Http, Flow.Download, 512),
        ], ct);
        var faulty = await rig.ProbeAsync(Direction.Ab, false, Service.Http, ct, timeout: 1200);
        Assert.Equal(("http-body", "timeout"), (faulty.Stage, faulty.Status));
        Assert.InRange(faulty.Bytes, 1, 511);
        var clean = await rig.ProbeAsync(Direction.Ab, true, Service.Http, ct);
        Assert.Equal(16384, clean.Bytes);
    }

    [Fact]
    public async Task SubmissionIsDeferredThenActuallyReceivedAfterRecovery()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = await Rig.StartAsync([new("cut", Fault.Blackhole, Direction.Ab, Service.Smtp)], ct);
        var mail = new LabMail(Guid.NewGuid(), 1024);
        var id = mail.Id.ToString("N");
        await MailRelay.SendAsync(mail, IPAddress.Loopback, rig.BasePort + 40, ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        await rig.WaitForAsync("deferred", id, limit.Token);
        Assert.DoesNotContain("received", rig.Stages(id));
        rig.Toggle("cut", false);
        await rig.WaitForAsync("delivered", id, limit.Token);
        var stages = rig.Stages(id);
        Assert.Contains("queued", stages);
        Assert.Contains("received", stages);
        Assert.True(Array.IndexOf(stages, "received") < Array.IndexOf(stages, "delivered"));
    }

    [Fact]
    public async Task SyntheticMarkerCanRejectAndTemporarilyHoldNewSessions()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = await Rig.StartAsync([
            new("keyword", Fault.MailKeywordReject, Direction.Ab, Service.Smtp),
            new("hold", Fault.ResidualHold, Direction.Ab, Service.Smtp, Value: 6000),
        ], ct);
        var mail = new LabMail(Guid.NewGuid(), 128, Marked: true);
        var id = mail.Id.ToString("N");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        await MailRelay.SendAsync(mail, IPAddress.Loopback, rig.BasePort + 40, limit.Token);
        await rig.WaitForAsync("rejected", id, limit.Token);
        Assert.Contains("keyword-rejected", rig.Stages(id));
        Assert.DoesNotContain("received", rig.Stages(id));
        Assert.Equal("timeout", (await rig.ProbeAsync(Direction.Ab, false, Service.Smtp, ct, timeout: 500)).Status);
        Assert.Equal("ok", (await rig.ProbeAsync(Direction.Ab, true, Service.Smtp, ct)).Status);
        rig.Toggle("hold", false);
        Assert.Equal("ok", (await rig.ProbeAsync(Direction.Ab, false, Service.Smtp, ct)).Status);
    }

    [Fact]
    public async Task MailAcceptanceDoesNotProveInboxReceipt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = await Rig.StartAsync([new("discard", Fault.MailAcceptedDiscard, Direction.Ab, Service.Smtp)], ct);
        var mail = new LabMail(Guid.NewGuid(), 128);
        var id = mail.Id.ToString("N");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        await MailRelay.SendAsync(mail, IPAddress.Loopback, rig.BasePort + 40, limit.Token);
        await rig.WaitForAsync("delivered", id, limit.Token);
        Assert.Contains("accepted-discarded", rig.Stages(id));
        Assert.DoesNotContain("received", rig.Stages(id));
    }

    private sealed class Rig(string directory, int basePort, LocalLab server, StringWriter log) : IAsyncDisposable
    {
        public int BasePort { get; } = basePort;

        public static async Task<Rig> StartAsync(Rule[] rules, CancellationToken ct)
        {
            var temp = Directory.CreateTempSubdirectory("mailnetworklab-");
            var path = Path.Combine(temp.FullName, "scenario.json");
            ScenarioFile.Save(path, new Scenario(1, rules));
            var source = new ScenarioSource(path);
            for (var attempt = 0; attempt < 16; attempt++)
            {
                var port = Random.Shared.Next(30000, 61000);
                var routes = Enum.GetValues<Direction>().SelectMany(direction =>
                    new[] { Topology.Get(Mode.Portable, direction, false, port), Topology.Get(Mode.Portable, direction, true, port) }).ToArray();
                var writer = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
                try
                {
                    var server = await LocalLab.StartAsync(routes, source, new Journal(writer),
                        [(port + 40, routes[0]), (port + 41, routes[2])], ct);
                    return new Rig(temp.FullName, port, server, writer);
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
                {
                    writer.Dispose();
                }
            }

            temp.Delete(recursive: true);
            throw new InvalidOperationException("No loopback port range available.");
        }

        public void Toggle(string id, bool enabled)
        {
            var path = Path.Combine(directory, "scenario.json");
            ScenarioFile.Save(path, new ScenarioSource(path).Read().Set(id, enabled));
        }

        public Task<Observation> ProbeAsync(Direction direction, bool control, Service service, CancellationToken ct,
            bool startTls = false, int timeout = 3500) =>
            Probe.RunAsync(Topology.Get(Mode.Portable, direction, control, BasePort), service, "blocked.test",
                startTls, server.BaselineCertificate, timeout, ct);

        public string[] Stages(string id)
        {
            var raw = log.ToString();
            return raw.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(line => line.Contains(id, StringComparison.Ordinal))
                .Select(ReadStage).ToArray();

            static string ReadStage(string line)
            {
                using var json = JsonDocument.Parse(line);
                return json.RootElement.GetProperty("stage").GetString()!;
            }
        }

        public async Task WaitForAsync(string stage, string id, CancellationToken ct)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
            while (!Stages(id).Contains(stage) && await timer.WaitForNextTickAsync(ct))
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await server.DisposeAsync();
            log.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }
}
