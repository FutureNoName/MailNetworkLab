using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MailNetworkLab.Logging;
using MailNetworkLab.Scenarios;

namespace MailNetworkLab.Network;

/// <summary>
/// Opt-in loopback entrances for real mail software: a SOCKS5 front end (RFC 1928, CONNECT, no authentication)
/// for clients such as Delta Chat, and fixed TCP links for the hop between two local mail servers.
/// Applies the stream rules of the entrance's route. TLS stays end-to-end, so only transport behavior can be changed.
/// </summary>
internal sealed class Socks5Proxy
{
    /// <summary>Mail ports a client may reach by default. 443 is included because chatmail relays also serve IMAP/SMTP there.</summary>
    public static readonly IReadOnlySet<int> DefaultPorts = new HashSet<int> { 25, 143, 443, 465, 587, 993 };

    private readonly ScenarioSource _source;
    private readonly Journal _journal;
    private readonly IReadOnlySet<int> _ports;
    private readonly TimeSpan _connectTimeout;
    private readonly ConcurrentDictionary<long, Session> _sessions = new();
    private long _sequence;

    public Socks5Proxy(ScenarioSource source, Journal journal, IReadOnlySet<int> ports, TimeSpan connectTimeout)
    {
        _source = source;
        _journal = journal;
        _ports = ports;
        _connectTimeout = connectTimeout;
    }

    /// <summary>Maps a destination port to the scenario service. Unknown ports only match rules with service "all".</summary>
    public static Service ServiceFor(int port) => port switch
    {
        25 or 587 => Service.Smtp,
        465 => Service.SmtpTls,
        143 => Service.Imap,
        993 => Service.ImapTls,
        _ => Service.All,
    };

    /// <summary>Runs a single A → B SOCKS5 entrance.</summary>
    public Task RunAsync(TcpListener listener, CancellationToken cancellation) =>
        RunAsync([(listener, Entrance.Socks(Direction.Ab))], cancellation);

    /// <summary>Runs all entrances with one rule watcher.</summary>
    public async Task RunAsync(IReadOnlyList<(TcpListener Listener, Entrance Entrance)> entrances, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(entrances);
        var watcher = WatchAsync(cancellation);
        try
        {
            await Task.WhenAll(entrances.Select(e => AcceptAsync(e.Listener, e.Entrance, cancellation))).ConfigureAwait(false);
        }
        finally
        {
            await watcher.ConfigureAwait(false);
        }
    }

    private async Task AcceptAsync(TcpListener listener, Entrance entrance, CancellationToken cancellation)
    {
        using var slots = new SemaphoreSlim(64);
        var running = new ConcurrentDictionary<Task, byte>();
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                await slots.WaitAsync(cancellation).ConfigureAwait(false);
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cancellation).ConfigureAwait(false);
                }
                catch
                {
                    slots.Release();
                    throw;
                }

                var task = HandleAsync(client, entrance, Interlocked.Increment(ref _sequence), slots, cancellation);
                running[task] = 0;
                _ = task.ContinueWith(done => running.TryRemove(done, out _), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Normal stop.
        }
        finally
        {
            listener.Stop();
            await Task.WhenAll(running.Keys).ConfigureAwait(false);
        }
    }

    private async Task HandleAsync(TcpClient client, Entrance entrance, long id, SemaphoreSlim slots, CancellationToken cancellation)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var upstream = new TcpClient();
        var clock = Stopwatch.StartNew();
        var target = entrance.Target?.ToString() ?? "?";
        var service = entrance.Service ?? Service.All;
        var socks = entrance.Target is null;
        var route = new Route(entrance.Direction, false, IPAddress.Loopback, 0);
        Session? session = null;
        try
        {
            using (client)
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                handshake.CancelAfter(TimeSpan.FromSeconds(10));
                var request = socks
                    ? await ReadRequestAsync(stream, handshake.Token).ConfigureAwait(false)
                    : new ConnectRequest(null, entrance.Target!.Address, entrance.Target.Port);
                if (request is null)
                {
                    return;
                }

                (target, service) = (request.Value.Display, entrance.Service ?? ServiceFor(request.Value.Port));
                if (socks && !_ports.Contains(request.Value.Port))
                {
                    Log("port-not-allowed");
                    await ReplyAsync(stream, 0x02, handshake.Token).ConfigureAwait(false);
                    return;
                }

                var faults = new EffectiveFaults(_source.Read(), route, service, emulateConnect: true);
                session = new Session(Signature(faults), client, lifetime) { Route = route, Service = service };
                _sessions[id] = session;
                Log("accepted", string.Join(',', faults.Ids));
                if (request.Value.Host is not null && faults.Has(Fault.DnsTimeout))
                {
                    Log("name-no-reply");
                    await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token).ConfigureAwait(false);
                }

                if (request.Value.Host is not null && faults.Has(Fault.DnsNxdomain))
                {
                    Log("name-unresolved");
                    await ReplyAsync(stream, 0x04, handshake.Token).ConfigureAwait(false);
                    return;
                }

                if (faults.Has(Fault.SynReject))
                {
                    // Like a refused TCP connection: SOCKS reply 5; a link has no reply channel and is reset.
                    Log("connect-refused");
                    if (socks)
                    {
                        await ReplyAsync(stream, 0x05, handshake.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        Abort(client);
                    }

                    return;
                }

                if (faults.Has(Fault.SynDrop))
                {
                    // Like dropped SYN packets: no SOCKS reply, the client's connect attempt runs into its own timeout.
                    Log("connect-dropped");
                    await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token).ConfigureAwait(false);
                }

                if (faults.Has(Fault.Blackhole))
                {
                    // Looks connected to the client, but nothing reaches the server and nothing comes back.
                    if (socks)
                    {
                        await ReplyAsync(stream, 0x00, handshake.Token).ConfigureAwait(false);
                    }

                    Log("blackhole");
                    await stream.CopyToAsync(Stream.Null, 4096, lifetime.Token).ConfigureAwait(false);
                    return;
                }

                try
                {
                    using var connect = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    connect.CancelAfter(_connectTimeout);
                    if (request.Value.Host is { } host)
                    {
                        await upstream.ConnectAsync(host, request.Value.Port, connect.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await upstream.ConnectAsync(request.Value.Address!, request.Value.Port, connect.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException && !lifetime.IsCancellationRequested)
                {
                    Log("upstream-failed", ex is SocketException socket ? socket.SocketErrorCode.ToString() : "Timeout");
                    if (socks)
                    {
                        await ReplyAsync(stream, ex is SocketException { SocketErrorCode: SocketError.ConnectionRefused } ? (byte)0x05 : (byte)0x04,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    else
                    {
                        Abort(client); // A link has no reply channel; a reset looks like an unreachable server.
                    }

                    return;
                }

                upstream.NoDelay = true;
                if (socks)
                {
                    await ReplyAsync(stream, 0x00, handshake.Token).ConfigureAwait(false);
                }

                if (faults.Reset(id))
                {
                    Log("reset");
                    Abort(client);
                    return;
                }

                if (faults.Has(Fault.GracefulClose))
                {
                    Log("closed-after-connect");
                    client.Client.Shutdown(SocketShutdown.Send);
                    return;
                }

                Log("connected", upstream.Client.RemoteEndPoint?.ToString());
                using var shaped = new ShapedStream(stream, faults.For(Flow.Upload), faults.For(Flow.Download), phase => Log(phase));
                var server = upstream.GetStream();
                var onHello = faults.Has(Fault.TlsReset) ? Fault.TlsReset : faults.Has(Fault.TlsStall) ? Fault.TlsStall : (Fault?)null;
                var up = PumpAsync(shaped, server, session, true, lifetime.Token, onHello, () => Abort(client), phase => Log(phase));
                var down = PumpAsync(server, shaped, session, false, lifetime.Token);
                await Task.WhenAny(up, down).ConfigureAwait(false);
                await lifetime.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(Quiet(up), Quiet(down)).ConfigureAwait(false);
                Log(session.ForcedReset ? "reset-after-rule-change" : "closed",
                    FormattableString.Invariant($"up={session.Up} down={session.Down} ms={clock.ElapsedMilliseconds}"));
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            if (session?.ForcedReset == true)
            {
                Log("reset-after-rule-change", FormattableString.Invariant($"ms={clock.ElapsedMilliseconds}"));
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or ArgumentException or JsonException)
        {
            Log("session-ended", ex.GetType().Name);
        }
        finally
        {
            _sessions.TryRemove(id, out _);
            slots.Release();
        }

        void Log(string stage, string? detail = null) =>
            _journal.Record(entrance.JournalRoute, FormattableString.Invariant($"{service} {target} #{id}"), stage, detail);
    }

    /// <summary>
    /// Long-lived sessions (for example IMAP IDLE) would otherwise keep the rules they started with.
    /// A changed rule set for that service resets the session, so the client reconnects under the new rules.
    /// </summary>
    private async Task WatchAsync(CancellationToken cancellation)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            while (await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false))
            {
                Scenario scenario;
                try
                {
                    scenario = _source.Read();
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or JsonException or UnauthorizedAccessException)
                {
                    continue; // Keep the last valid state; the control command validates before saving.
                }

                foreach (var session in _sessions.Values)
                {
                    var current = Signature(new EffectiveFaults(scenario, session.Route, session.Service, emulateConnect: true));
                    if (!string.Equals(current, session.Signature, StringComparison.Ordinal) && !session.ForcedReset)
                    {
                        session.ForcedReset = true;
                        Abort(session.Client);
                        try
                        {
                            await session.Lifetime.CancelAsync().ConfigureAwait(false);
                        }
                        catch (ObjectDisposedException)
                        {
                            // The session ended concurrently.
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Normal stop.
        }
    }

    private static string Signature(EffectiveFaults faults) => string.Join(',', faults.Ids.Order(StringComparer.Ordinal));

    /// <param name="onHello">
    /// TLS interference as OONI describes it: <see cref="Fault.TlsReset"/> resets the connection right after the
    /// client's ClientHello, <see cref="Fault.TlsStall"/> swallows it so the handshake times out. Works for implicit
    /// TLS and after STARTTLS, because the ClientHello is recognized in the stream.
    /// </param>
    private static async Task PumpAsync(Stream from, Stream to, Session session, bool upload, CancellationToken cancellation,
        Fault? onHello = null, Action? abort = null, Action<string>? log = null)
    {
        var buffer = new byte[16384];
        int read;
        while ((read = await from.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
        {
            if (onHello is { } fault && IsClientHello(buffer.AsSpan(0, read)))
            {
                if (fault == Fault.TlsReset)
                {
                    log?.Invoke("tls-reset-after-clienthello");
                    abort?.Invoke();
                    return;
                }

                log?.Invoke("tls-stall-after-clienthello");
                while (await from.ReadAsync(buffer, cancellation).ConfigureAwait(false) > 0)
                {
                    // Discard until the client gives up.
                }

                return;
            }

            await to.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
            if (upload)
            {
                Interlocked.Add(ref session.Up, read);
            }
            else
            {
                Interlocked.Add(ref session.Down, read);
            }
        }
    }

    /// <summary>TLS record of type handshake (22), version 3.x, first message client_hello (1).</summary>
    internal static bool IsClientHello(ReadOnlySpan<byte> data) =>
        data.Length >= 6 && data[0] == 0x16 && data[1] == 0x03 && data[5] == 0x01;

    private static async Task Quiet(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            // The other direction ended the session.
        }
    }

    private static void Abort(TcpClient client)
    {
        try
        {
            client.LingerState = new LingerOption(true, 0);
            client.Client.Close();
        }
        catch (ObjectDisposedException)
        {
            // Already closed.
        }
    }

    /// <summary>
    /// How sessions reach the proxy. <see cref="Target"/> null means SOCKS5, where the client names the destination;
    /// otherwise every connection is forwarded to the fixed loopback target with a fixed service.
    /// </summary>
    internal sealed record Entrance(Direction Direction, IPEndPoint? Target, Service? Service)
    {
        public static Entrance Socks(Direction direction) => new(direction, null, null);

        public static Entrance Link(Direction direction, IPEndPoint target) => new(direction, target, Network.Service.Smtp);

        public string JournalRoute => (Direction == Direction.Ab ? "AB/" : "BA/") + (Target is null ? "proxy" : "link");
    }

    internal readonly record struct ConnectRequest(string? Host, IPAddress? Address, int Port)
    {
        public string Display => Host is not null
            ? FormattableString.Invariant($"{Host}:{Port}")
            : new IPEndPoint(Address!, Port).ToString();
    }

    /// <summary>Reads greeting and CONNECT request. Returns null after an error reply.</summary>
    internal static async Task<ConnectRequest?> ReadRequestAsync(Stream stream, CancellationToken cancellation)
    {
        var head = new byte[2];
        await stream.ReadExactlyAsync(head, cancellation).ConfigureAwait(false);
        if (head[0] != 5 || head[1] == 0)
        {
            return null;
        }

        var methods = new byte[head[1]];
        await stream.ReadExactlyAsync(methods, cancellation).ConfigureAwait(false);
        if (!methods.Contains((byte)0))
        {
            await stream.WriteAsync(new byte[] { 5, 0xFF }, cancellation).ConfigureAwait(false);
            return null;
        }

        await stream.WriteAsync(new byte[] { 5, 0 }, cancellation).ConfigureAwait(false);
        var request = new byte[4];
        await stream.ReadExactlyAsync(request, cancellation).ConfigureAwait(false);
        if (request[0] != 5 || request[2] != 0)
        {
            return null;
        }

        string? host = null;
        IPAddress? address = null;
        switch (request[3])
        {
            case 1:
            case 4:
                var raw = new byte[request[3] == 1 ? 4 : 16];
                await stream.ReadExactlyAsync(raw, cancellation).ConfigureAwait(false);
                address = new IPAddress(raw);
                break;
            case 3:
                var length = new byte[1];
                await stream.ReadExactlyAsync(length, cancellation).ConfigureAwait(false);
                var name = new byte[length[0]];
                await stream.ReadExactlyAsync(name, cancellation).ConfigureAwait(false);
                host = Encoding.ASCII.GetString(name);
                if (length[0] == 0 || Uri.CheckHostName(host) != UriHostNameType.Dns)
                {
                    await ReplyAsync(stream, 0x04, cancellation).ConfigureAwait(false);
                    return null;
                }

                break;
            default:
                await ReplyAsync(stream, 0x08, cancellation).ConfigureAwait(false);
                return null;
        }

        var port = new byte[2];
        await stream.ReadExactlyAsync(port, cancellation).ConfigureAwait(false);
        if (request[1] != 1)
        {
            await ReplyAsync(stream, 0x07, cancellation).ConfigureAwait(false); // Only CONNECT.
            return null;
        }

        return new ConnectRequest(host, address, BinaryPrimitives.ReadUInt16BigEndian(port));
    }

    /// <summary>Bound address is reported as 0.0.0.0:0; clients do not need it for CONNECT.</summary>
    private static Task ReplyAsync(Stream stream, byte code, CancellationToken cancellation) =>
        stream.WriteAsync(new byte[] { 5, code, 0, 1, 0, 0, 0, 0, 0, 0 }, cancellation).AsTask();

    private sealed class Session(string signature, TcpClient client, CancellationTokenSource lifetime)
    {
        public string Signature { get; } = signature;
        public TcpClient Client { get; } = client;
        public CancellationTokenSource Lifetime { get; } = lifetime;
        public required Route Route { get; init; }
        public required Service Service { get; init; }
        public bool ForcedReset { get; set; }
#pragma warning disable CA1051 // Interlocked counters.
        public long Up;
        public long Down;
#pragma warning restore CA1051
    }
}
