# MailNetworkLab

MailNetworkLab is a standalone .NET 10 / Visual Studio 2026 test environment for EmailPinger. It creates two local sides, each with a clean path and a test path. Toggle and stack known faults, then compare the symptoms your pinger reports with the lab’s journal. No changes to EmailPinger are required.

## Layout

```text
MailNetworkLab.slnx
MailNetworkLab/          application
  Commands/              one class per command
  Scenarios/             rules and the state file
  Network/               routes, topology, shaped streams, SOCKS5 proxy
  Servers/               simulated mail, DNS and HTTP servers, relay
  Probing/               the comparison probe
  Logging/               JSONL journal
MailNetworkLab.Tests/
docs/  examples/  mailserver/  scripts/
```

## Start on Windows or Linux

From this project’s root, open three terminals. Use `Copy-Item` instead of `cp` if your shell does not provide `cp`. In Visual Studio, open `MailNetworkLab.slnx`, or use these commands:

```sh
# Terminal 1: a disposable scenario and the fixture server.
dotnet build -c Release
mkdir run
cp examples/portable.json run/state.json
dotnet MailNetworkLab/bin/Release/net10.0/MailNetworkLab.dll serve --state run/state.json --cert-out run/lab.pem > run/fixtures.jsonl

# Terminal 2: control panel. Type `list`, `on name-missing`, `off name-missing`, etc.
dotnet MailNetworkLab/bin/Release/net10.0/MailNetworkLab.dll control --state run/state.json

# Terminal 3: compare clean and impaired HTTP transfers in both directions.
dotnet MailNetworkLab/bin/Release/net10.0/MailNetworkLab.dll compare --service http --from a
dotnet MailNetworkLab/bin/Release/net10.0/MailNetworkLab.dll compare --service http --from b
```

The example already stacks `slow-down` and `limit-down` on the A → B download. Turn on `stop-body` to stall after 512 wire bytes and see how many **body** bytes reached the probe. Try `on name-missing` and `on tls-name` together, then compare with `--service smtpTls --pin run/lab.pem`. The DNS failure prevents TCP or TLS from being tested until you switch `name-missing` off. The baseline PEM is generated each time and can be pinned by the lab probe or EmailPinger; do not install it into your system trust store. Use a new PEM filename on restart or remove the old one first.

### Toggle and replay

| Action | Meaning |
|---|---|
| `list`, `on ID`, `off ID` | Inspect or change the current rule stack. |
| `set ID VALUE` | Update a rule’s numeric value without changing its on/off state. |
| `pause`, `resume` | Temporarily bypass every rule without changing its saved on/off state. |
| `reset` | Switch off all existing rules. The rule definitions remain. |
| `save PATH`, `quit` | Save a scenario copy; leave the control terminal without stopping the fixtures. |
| `control --state run/state.json --id ID --enabled false` | Script a toggle. |
| `control --state run/state.json --id ID --value VALUE` | Script a value change; optionally also pass `--enabled`. |
| `control --state run/state.json --timeline` | Replay the scenario’s `atMs` entries relative to command start. |

The live state file is JSON. Start with one of the examples and add rules there as needed; IDs are unique and the file is validated. Use one writer at a time: do not edit or replay a timeline while another operator is changing the file. In portable mode, a change applies to a **new TCP session** or the **next DNS query**. It does not rewrite an existing connection.

For example, `set slow-down 500` changes the first-byte delay on the next A → B HTTP test connection. Re-run the same probe without restarting `serve`. Invalid values are rejected before the state file is replaced.

### Run EmailPinger or test a message

```sh
# Give EmailPinger an absolute config path. Keep -c ZZ to select only lab entries.
dotnet run --project /absolute/path/to/EmailPinger/EmailPinger.Cli -- \
  --config /absolute/path/to/MailNetworkLab/examples/emailpinger-portable.json -c ZZ -r 0 -t 2 -v

# A synthetic local submission. Use --from b to send in the opposite direction.
dotnet MailNetworkLab/bin/Release/net10.0/MailNetworkLab.dll send --from a --bytes 1024
```

With `mail-cut` enabled, `send` still prints a correlation ID. Find `queued` and `deferred` for that ID in `fixtures.jsonl`, then switch `mail-cut` off and look for the destination’s `received` event and the source’s `delivered` event. The relay retries up to six times, using a three-second attempt deadline and a one-second retry interval. This is a volatile queue and an inbox journal, not an IMAP mailbox or a full mail server. No accounts, real messages or external mail routes are involved.

For a content-policy test, turn on `keyword-reject`, then run `dotnet MailNetworkLab/bin/Release/net10.0/MailNetworkLab.dll send --from a --marked`. The marker is fixed and synthetic. Compare `keyword-rejected` with an unmarked message. Enable `residual-hold` as well to have the local fixture temporarily stop replying to subsequent SMTP connections after the trigger. Alternatively, `accept-discard` returns SMTP acceptance but does not produce an inbox receipt; use the correlation ID to distinguish those events.

The EmailPinger configurations intentionally use IP addresses and plaintext SMTP. They exercise pinger reachability and timeout behavior without changing OS DNS or certificate validation. Use MailNetworkLab’s `compare` for the fixture DNS path and pinned TLS; EmailPinger’s system resolver does not automatically query this fixture.

With the EmailPinger update, `analyze` can also query the lab's DNS explicitly and show ranked explanations:

```powershell
dotnet run --project ../EmailPinger/EmailPinger.Cli -- analyze --host blocked.test --port 25250 --dns 127.0.0.1:25254 --control-port 25270 --control-dns 127.0.0.1:25274
```

Try `on name-missing` or `on dns-redirect` between runs. The analyzer sees DNS answers and connection results only, not which rule you configured. See [Survey coverage](docs/survey-coverage.md) for what each scenario tests and where its realism stops.

## Delta Chat with local mail servers

This chain lets a message from one Delta Chat account to another pass through rules on every hop, without any internet server:

```text
Alice (Delta Chat) ──SOCKS5 AB/proxy──▶ ru.lab submission :465 ──AB/link :2601──▶ fr.lab inbound :2525 ──▶ Dovecot ◀──IMAPS :993── Bob (Delta Chat)
                                                                                                                   (direct, or BA/proxy :25301)
```

One Postfix and one Dovecot on loopback play both providers, `ru.lab` (side A) and `fr.lab` (side B). Mail between the domains is routed to the lab links instead of being resolved via DNS/MX, so the server-to-server hop can be disrupted separately. Clients use implicit TLS (465/993) with a self-signed lab certificate; the link uses plain SMTP like server-to-server port 25.

```sh
# Linux VM or a dedicated WSL2 distribution: the script replaces /etc/postfix/main.cf and master.cf (backups: *.before-mnl).
sudo apt-get install postfix dovecot-imapd dovecot-lmtpd    # choose "No configuration" for Postfix
sudo mailserver/setup-linux.sh                              # users alice@ru.lab and bob@fr.lab; MNL_PASSWORD overrides the password

cp examples/deltachat-mailserver.json run/ms-state.json
dotnet MailNetworkLab/bin/Release/net10.0/MailNetworkLab.dll proxy --state run/ms-state.json \
  --listen-b 127.0.0.1:25301 --forward ab:2601:2525 --forward ba:2602:2525 > run/ms-proxy.jsonl
dotnet MailNetworkLab/bin/Release/net10.0/MailNetworkLab.dll control --state run/ms-state.json   # second terminal
```

EmergencyKit then creates and connects the two accounts (`lab-setup`) and measures a message (`lab-test`); see its README. To watch in Delta Chat Desktop instead, log in manually with the same server data: host `127.0.0.1`, IMAP 993 SSL, SMTP 465 SSL, "accept invalid certificates", and proxy `socks5://127.0.0.1:25300` for side A ([Delta Chat proxy support](https://rs.delta.chat/deltachat/net/proxy/index.html)).

Which rules hit which hop is decided by route and service:

| Hop | Entrance | Route | Service |
| --- | --- | --- | --- |
| Alice ↔ her provider | SOCKS5 `--listen` | `ab` | `smtpTls` (465), `imapTls` (993) |
| ru.lab → fr.lab | `--forward ab:2601:2525` | `ab` | `smtp` |
| fr.lab → ru.lab (replies, receipts) | `--forward ba:2602:2525` | `ba` | `smtp` |
| Bob ↔ his provider (optional) | SOCKS5 `--listen-b` | `ba` | `smtpTls`, `imapTls` |

A rule without a service, such as `a-shutdown`, matches every hop of its route. [Delta Chat measurements](docs/deltachat-measurements.md) shows what each example rule did in a real run.

Notes:

- Toggling a rule resets the open sessions it affects (`reset-after-rule-change` in the journal), so an IMAP IDLE connection reconnects under the new rules. This does not make Delta Chat resend at once: after a failed SMTP attempt it waited about 30 s before trying again.
- Postfix retry times are shortened for the lab (`queue_run_delay`, `minimal_backoff_time` 10 s, `maximal_backoff_time` 60 s in `mailserver/postfix-main.cf`). Real providers usually retry after minutes, so link outages last longer in practice.
- `blackhole` accepts the TCP connection and discards data. Postfix waits up to `smtp_helo_timeout` (30 s) for the greeting before deferring.
- Only stream rules apply here (delay, throttle, stall, `reset`, `intermittent`, `gracefulClose`, `blackhole`, plus `dnsNxdomain`/`dnsTimeout` for SOCKS hostname requests). Packet and content rules need the fixtures or packet mode.
- Connect and TLS rules are emulated at the SOCKS5 entrance, so the failure lands at the step OONI would classify it under ([Web Connectivity spec](https://github.com/ooni/spec/blob/master/nettests/ts-017-web-connectivity.md)): `synReject` answers the SOCKS connect with "connection refused" (reply 5, `tcp_ip`), `synDrop` never answers it (timeout at connect, `tcp_ip`), `tlsReset` resets the connection right after the client's TLS ClientHello, `tlsStall` forwards nothing after it (both TLS, OONI `http-failure`). On `--forward` links `synReject` resets and `synDrop` holds the accepted connection, since a plain TCP listener cannot refuse after accepting. `blackhole` by contrast completes the SOCKS connect and then discards data, so a client sees silence after a successful connect. Example rules: `a-tcp-drop`, `a-tcp-reject`, `a-tls-reset`, `a-tls-stall`.
- All entrances listen on loopback only. SOCKS clients may reach ports 25, 143, 443, 465, 587 and 993 (`--allow-port` changes this); links always target 127.0.0.1.
- The SOCKS proxy also works with real providers: Delta Chat then forwards to the servers it asks for, TLS stays end-to-end, and chatmail servers may switch to port 443 if only 465/993 are blocked.

## Packet mode on Linux

Use a local Linux VM or an environment that supports unprivileged user/network namespaces and `veth`. Windows can run the portable mode directly; packet mode requires Linux. Start with `iproute2` and `util-linux`; packet shaping additionally requires kernel `sch_netem`, SYN filtering needs `nftables`, and optional captures need a compatible `tcpdump`. Keep the tool and pinger inside the lab for packet measurements rather than forwarding the test ports to the host ([Linux network namespaces](https://man7.org/linux/man-pages/man7/network_namespaces.7.html), [NetEm manual](https://www.man7.org/linux//man-pages/man8/tc-netem.8.html)).

```sh
# Terminal 1: add --capture if tcpdump is available.
mkdir -p run
cp examples/packet.json run/packet-state.json
bash scripts/packet-lab.sh up run/packet-state.json run/packet-run

# Terminal 2: run probes inside the side that initiates the connection.
bash scripts/packet-lab.sh exec run/packet-run A dotnet \
  MailNetworkLab/bin/Release/net10.0/MailNetworkLab.dll compare --mode packet --from a
bash scripts/packet-lab.sh exec run/packet-run B dotnet \
  MailNetworkLab/bin/Release/net10.0/MailNetworkLab.dll compare --mode packet --from b

# Terminal 3: toggle cut-link, then compare again before and after enabling it.
dotnet MailNetworkLab/bin/Release/net10.0/MailNetworkLab.dll control --state run/packet-state.json
```

Use a new run directory for each start. To test EmailPinger inside Side A, build it first outside the namespace, then use `packet-lab.sh exec run/packet-run A dotnet /absolute/path/to/EmailPinger.dll --config /absolute/path/to/examples/emailpinger-packet-a.json -c ZZ -r 0 -t 2`. Stop the lab with Ctrl+C in the launcher. Each run can record `A.jsonl`, `B.jsonl`, `packet.log` and, with `--capture`, separate PCAPs at both ends of the affected and control paths.

Packet mode uses an isolated router namespace with no uplink or default route: it does not touch the host’s network or disconnect the machine. Capture support varies by `tcpdump` build; the launcher reports tool failures instead of marking a capture as successful ([tcpdump user-namespace issue](https://github.com/the-tcpdump-group/tcpdump/issues/1394)).

## Interpret and verify results

- `both-reachable`: both paths completed. A timing difference is evidence to investigate, not automatically throttling. Repeat timing measurements; startup and shared-host scheduling can skew them.
- `path-difference`: the control completed and the test path differed. Check the `stage`, `status`, duration and byte count. A failure at one stage says nothing about later stages.
- `control-failed`: the comparison cannot establish a path-specific effect. Check the fixture, the selected namespace, or the pin first. `compare` returns `0` for `both-reachable`, `1` for either other verdict, and `2` for setup errors.

Run `dotnet test -c Release` for rule and loopback tests. On Linux, `bash scripts/smoke-packet.sh` checks both paths and directions, disables the test link and withdraws a private route while the control stays up, then restores them. Use `bash scripts/smoke-packet.sh --full` on a kernel with NetEm, `nftables`, and `tcpdump` to also check packet shaping, SYN drop/reject and capture.

See [Design notes](docs/design.md) for the rule reference, precedence and intentional limits.
