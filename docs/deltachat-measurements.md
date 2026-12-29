# Delta Chat measurements

One run of `examples/deltachat-mailserver.json` on 2026-12-03 (Ubuntu 26.04, deltachat-rpc-server 2.69.0, Postfix 3.10.6, Dovecot 2.4.2, lab retry settings from `mailserver/postfix-main.cf`). Accounts `alice@ru.lab` → `bob@fr.lab`, joined with SecureJoin; Bob connected directly unless stated. Times are seconds after the message was handed to Delta Chat, measured by EmergencyKit `lab-test` with 250 ms polling. They show behavior in this setup, not fixed properties of Delta Chat.

For recovery runs the rule was switched off during the measurement. The off time is taken from the proxy journal (`reset-after-rule-change`) or from the control log; "≈" marks an estimate from the script timing.

| Rule | Hop | Rule off at | Accepted by server | Arrived at Bob | What happened |
| --- | --- | --- | --- | --- | --- |
| none (clean) | – | – | 0.27 | 0.78 | Baseline. |
| `a-send-slow` (5 s delay) | Alice → provider | – | 10.11 | 10.87 | The delay applies once per direction, so 2 × 5 s. |
| `a-send-throttle` (512 B/s) | Alice → provider | – | 7.63 | 8.14 | TLS handshake plus the encrypted message, a few KB. |
| `a-flaky` (every 2nd connection reset) | Alice → provider | – | run 1: none within 60; run 2: 30.32 | run 1: 144; run 2: 30.83 | One failed attempt costs about 30 s or more; which attempt is hit varies. |
| `a-send-reset` | Alice → provider | ≈ 42 | 77.30 | 78.05 | Attempts at +0, +0 and +30 were reset; the next came at +77. |
| `a-send-cut` (blackhole) | Alice → provider | 45.2 | 75.18 | 75.69 | The one attempt hung until the rule change reset it; Delta Chat retried about 30 s later. |
| `relay-ab-slow` (8 s delay) | ru.lab → fr.lab | – | 0.27 | 16.68 | Alice sees "sent" at once; only arrival is late (2 × 8 s). |
| `relay-ab-reset` | ru.lab → fr.lab | ≈ 43 | 0.26 | 76.94 | Postfix attempts at +0, +16 and +36 were reset; +76 succeeded. |
| `relay-ab-cut` (blackhole) | ru.lab → fr.lab | ≈ 43 | 0.26 | 63.87 | Postfix waited 30 s for the greeting, deferred, retried at +64. |
| `relay-ba-cut` | fr.lab → ru.lab | – | 0.26 | 0.77 | The return path does not affect A → B; it blocks replies and read receipts. |
| `a-receive-cut` | Alice's IMAP | – | 0.27 | 0.77 | Alice shows "connecting" (2000), but sending still works. |
| `b-receive-cut` (Bob via `--listen-b`) | Bob's IMAP | 44.9 | 0.27 | 44.94 | Arrival right after the rule change, because the IDLE session reconnects. |
| `a-shutdown` (all A → B, incl. link) | every A → B hop | ≈ 31 | 60.32 | 60.82 | "Connecting" until +30, then connected; sent about 30 s later. |

All 14 messages arrived at Bob end-to-end encrypted (`showPadlock: true`), including the one that timed out in the first `a-flaky` run. No message was marked as failed (state 24): Delta Chat kept retrying in every disruption.
