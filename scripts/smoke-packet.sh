#!/usr/bin/env bash
set -euo pipefail
project=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
dotnet=${DOTNET:-dotnet}
app=${LAB_DLL:-"$project/MailNetworkLab/bin/Release/net10.0/MailNetworkLab.dll"}
tmp=$(mktemp -d)
pid=
cleanup() {
  if [[ -n "$pid" ]]; then
    kill -TERM "$pid" 2>/dev/null || true
    wait "$pid" 2>/dev/null || true
  fi
  if [[ ! -e "$tmp/passed" ]]; then
    for log in "$tmp/up.log" "$tmp/run/"*.stderr "$tmp/"*.json; do
      [[ ! -f "$log" ]] || { printf '\n%s\n' "$log"; tail -35 "$log"; }
    done
  fi
  rm -rf -- "$tmp"
}
trap cleanup EXIT
cp "$project/examples/packet.json" "$tmp/state.json"
launch() { bash "$project/scripts/packet-lab.sh" "$@"; }
toggle() { "$dotnet" "$app" control --state "$tmp/state.json" --id "$1" --enabled "$2"; }
probe() { launch exec "$tmp/run" "$1" "$dotnet" "$app" compare --mode packet --from "$@"; }
wait_for() {
  for ((i=0; i<160; i++)); do
    if "$@"; then return; fi
    kill -0 "$pid"
    sleep .05
  done
  echo "Timed out waiting for: $*" >&2
  return 1
}
link_restored() { [[ $(grep -cx up "$tmp/run/packet.log") == 2 ]]; }
route_restored() { tail -n 2 "$tmp/run/packet.log" | grep -qx 'Ab 0 0.00 0 - - 0 none 0 0'; }
args=()
if [[ ${1:-} == --full ]]; then args+=(--capture); fi
touch "$tmp/up.log"
bash "$project/scripts/packet-lab.sh" up "$tmp/state.json" "$tmp/run" "${args[@]}" >"$tmp/up.log" 2>&1 &
pid=$!
wait_for grep -q 'Packet lab ready' "$tmp/up.log"
probe A >"$tmp/base-a.json"
probe B --service smtpTls --pin "$tmp/run/A.pem" >"$tmp/base-b.json"
toggle cut-link true
wait_for grep -qx down "$tmp/run/packet.log"
code=0
probe A --timeout-ms 800 >"$tmp/cut.json" || code=$?
[[ $code == 1 ]]
grep -q '"verdict": "path-difference"' "$tmp/cut.json"
toggle cut-link false
wait_for link_restored
probe A >"$tmp/restored.json"
toggle withdraw-route true
wait_for grep -qx 'Ab 0 0.00 0 - - 0 none 0 1' "$tmp/run/packet.log"
code=0
probe A --timeout-ms 800 >"$tmp/withdrawn.json" || code=$?
[[ $code == 1 ]]
grep -q '"verdict": "path-difference"' "$tmp/withdrawn.json"
toggle withdraw-route false
wait_for route_restored
probe A >"$tmp/route-restored.json"
if [[ ${1:-} == --full ]]; then
  toggle outbound-delay true
  toggle outbound-loss true
  wait_for grep -qx 'Ab 80 2.00 0 - - 0 none 0 0' "$tmp/run/packet.log"
  probe A >"$tmp/shaped.json"
  # Remove randomized loss before testing the fixed SYN policy.
  toggle outbound-loss false
  toggle quiet-smtp true
  wait_for grep -qx 'Ab 80 0.00 0 25250 - 0 none 0 0' "$tmp/run/packet.log"
  code=0
  probe A --timeout-ms 1500 >"$tmp/filtered.json" || code=$?
  [[ $code == 1 ]]
  grep -q '"stage": "tcp"' "$tmp/filtered.json"
  grep -q '"status": "timeout"' "$tmp/filtered.json"
  toggle quiet-smtp false
  toggle refuse-smtp true
  wait_for grep -qx 'Ab 80 0.00 0 - 25250 0 none 0 0' "$tmp/run/packet.log"
  code=0
  probe A --timeout-ms 1500 >"$tmp/refused.json" || code=$?
  [[ $code == 1 ]]
  grep -q '"status": "ConnectionRefused"' "$tmp/refused.json"
  [[ -s "$tmp/run/rta.pcap" && -s "$tmp/run/rtb.pcap" ]]
fi
kill -TERM "$pid"
wait "$pid" || [[ $? == 143 ]]
[[ ! -e "$tmp/run/A.ns" && ! -e "$tmp/run/B.ns" ]]
pid=
touch "$tmp/passed"
echo 'Packet smoke test passed (both directions, live link cut, route withdrawal, unaffected control and recovery).'
