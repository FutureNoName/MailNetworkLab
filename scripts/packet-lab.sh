#!/usr/bin/env bash
# No changes occur in the caller's network namespace. The private router has no uplink.
set -euo pipefail
umask 077
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
self="$here/packet-lab.sh"
base=25250
dotnet=${DOTNET:-dotnet}
app=${LAB_DLL:-"$here/../MailNetworkLab/bin/Release/net10.0/MailNetworkLab.dll"}
app=$(realpath -m -- "$app")

usage() {
  printf '%s\n' \
    'packet-lab.sh up STATE.json NEW_RUN_DIRECTORY [--capture]' \
    'packet-lab.sh exec RUN_DIRECTORY A|B COMMAND [ARGS...]' >&2
  exit 2
}

case ${1:-} in
  up)
    [[ $# -ge 3 && $# -le 4 && ( $# == 3 || $4 == --capture ) ]] || usage
    [[ -f "$app" ]] || { echo "Build Release first or set LAB_DLL." >&2; exit 2; }
    state=$(realpath -e -- "$2")
    run=$(realpath -m -- "$3")
    mkdir -- "$run"
    # Pass the original namespace inode. The inner entrypoint also checks for a fresh namespace.
    exec unshare --user --map-root-user --net \
      bash "$self" _private "$(readlink /proc/self/ns/net)" "$state" "$run" "${4:-}"
    ;;
  exec)
    [[ $# -ge 4 && ( $3 == A || $3 == B ) ]] || usage
    run=$(realpath -e -- "$2")
    read -r pid ns < "$run/$3.ns"
    [[ $pid =~ ^[0-9]+$ && $(readlink "/proc/$pid/ns/net") == "$ns" ]] ||
      { echo 'The requested endpoint is no longer running.' >&2; exit 2; }
    shift 3
    exec nsenter --target "$pid" --user --net --preserve-credentials -- "$@"
    ;;
  _private)
    [[ $# == 5 && "$(readlink /proc/self/ns/net)" != "$2" && $(id -u) == 0 ]] || usage
    # Reject any pre-existing interface, including bridged Ethernet and management links.
    [[ $(ip -o link show | wc -l) == 1 && -d /sys/class/net/lo && -z $(ip route show default) ]] ||
      { echo 'Expected a fresh, empty router namespace.' >&2; exit 2; }
    state=$3
    run=$4
    capture=$5
    ;;
  *) usage ;;
esac

if [[ "$capture" == --capture ]]; then
  command -v tcpdump >/dev/null || { echo 'Install tcpdump in the lab VM for --capture.' >&2; exit 2; }
fi

children=()
cleanup() {
  trap - EXIT INT TERM HUP
  if ((${#children[@]})); then
    kill -TERM "${children[@]}" 2>/dev/null || true
    wait "${children[@]}" 2>/dev/null || true
  fi
  rm -f -- "$run/A.ns" "$run/B.ns"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM HUP

ip link set lo up
sysctl -q -w net.ipv4.ip_forward=1
start_anchor() {
  local side=$1 candidate i
  unshare --net -- bash -c 'echo "$$ $(readlink /proc/self/ns/net)" > "$1"; exec sleep infinity' bash "$run/$side.ns" &
  candidate=$!
  children+=("$candidate")
  for ((i=0; i<100; i++)); do
    [[ -s "$run/$side.ns" ]] && return
    kill -0 "$candidate"
    sleep .05
  done
  echo "Cannot start endpoint $side." >&2
  exit 2
}
start_anchor A
start_anchor B
read -r a _ < "$run/A.ns"
read -r b _ < "$run/B.ns"
ns() { nsenter --target "$1" --net -- "${@:2}"; }
ns "$a" ip link set lo up
ns "$b" ip link set lo up

pair() {
  local name=$1 pid=$2 dev=$3 subnet=$4 peer=$5
  ip link add "$name" type veth peer name "$dev"
  ip link set "$dev" netns "$pid"
  ip addr add "10.231.$subnet.1/24" dev "$name"
  ip link set "$name" up
  ns "$pid" ip addr add "10.231.$subnet.2/24" dev "$dev"
  ns "$pid" ip link set "$dev" up
  ns "$pid" ip route add "10.231.$peer.0/24" via "10.231.$subnet.1" dev "$dev"
}
pair rta "$a" mltest 11 12
pair rtb "$b" mltest 12 11
pair rca "$a" mlcontrol 21 22
pair rcb "$b" mlcontrol 22 21

netem() {
  local iface=$1 delay=$2 loss=$3 rate=$4 jitter=$5
  local -a args=()
  if [[ $jitter != 0 ]]; then
    # Keep the distribution centered on a nonnegative baseline, including on jitter-only rules.
    ((delay >= jitter)) || delay=$jitter
    args+=(delay "${delay}ms" "${jitter}ms")
  elif [[ $delay != 0 ]]; then
    args+=(delay "${delay}ms")
  fi
  [[ $loss == 0.00 ]] || args+=(loss "${loss}%")
  [[ $rate == 0 ]] || args+=(rate "${rate}kbit")
  if ((${#args[@]})); then
    tc qdisc replace dev "$iface" root netem "${args[@]}" ||
      { echo "Cannot activate NetEm on $iface: a Linux kernel with sch_netem is required." >&2; return 2; }
  else
    if tc qdisc show dev "$iface" | grep -q ' netem '; then
      tc qdisc del dev "$iface" root
    fi
  fi
}

nft_active=0
withdraw_ab=0
withdraw_ba=0
test_route() {
  local endpoint=$1 source=$2 target=$3 next=$4 previous=$5
  if [[ $next == "$previous" ]]; then return; fi
  if [[ $next == 1 ]]; then
    ns "$endpoint" ip route del "10.231.$target.0/24" dev mltest
  else
    ns "$endpoint" ip route replace "10.231.$target.0/24" via "10.231.$source.1" dev mltest
  fi
}
apply_plan() {
  local plan=$1 link route delay loss rate drop reject jitter policy dns withdraw input output next_ab next_ba
  local -a rules=()
  {
    read -r link
    while read -r route delay loss rate drop reject jitter policy dns withdraw; do
      if [[ $route == Ab ]]; then input=rta; output=rtb; next_ab=$withdraw
      else input=rtb; output=rta; next_ba=$withdraw; fi
      netem "$output" "$delay" "$loss" "$rate" "$jitter"
      if [[ $policy == drop ]]; then
        rules+=("meta nfproto ipv4 iifname \"$input\" oifname \"$output\" counter drop")
      elif [[ $policy == reject ]]; then
        rules+=("meta nfproto ipv4 iifname \"$input\" oifname \"$output\" counter reject with icmp type host-unreachable")
      fi
      if [[ $dns == 1 ]]; then
        rules+=("iifname \"$input\" oifname \"$output\" udp dport $((base + 4)) counter drop")
      fi
      if [[ $drop != - ]]; then
        rules+=("iifname \"$input\" oifname \"$output\" tcp flags & (syn | ack) == syn tcp dport { $drop } counter drop")
      fi
      if [[ $reject != - ]]; then
        rules+=("iifname \"$input\" oifname \"$output\" tcp flags & (syn | ack) == syn tcp dport { $reject } counter reject with tcp reset")
      fi
    done
  } <<< "$plan"
  if ((${#rules[@]} || nft_active)); then
    command -v nft >/dev/null || { echo 'Install nftables in the lab VM for SYN filtering.' >&2; return 2; }
    {
      if ((nft_active)); then printf '%s\n' 'delete table inet mailnetworklab'; fi
      if ((${#rules[@]})); then
        printf '%s\n' 'add table inet mailnetworklab' \
          'add chain inet mailnetworklab forward { type filter hook forward priority 0; policy accept; }'
        printf 'add rule inet mailnetworklab forward %s\n' "${rules[@]}"
      fi
    } | nft -f -
    if ((${#rules[@]})); then nft_active=1; else nft_active=0; fi
  fi
  test_route "$a" 11 12 "$next_ab" "$withdraw_ab"
  test_route "$b" 12 11 "$next_ba" "$withdraw_ba"
  withdraw_ab=$next_ab
  withdraw_ba=$next_ba
  ip link set rtb "$link"
  printf '%s\n%s\n' "$(date -u +%FT%T.%NZ)" "$plan" >> "$run/packet.log"
}

snapshot() { sha256sum -- "$state"; }
compile() { "$dotnet" "$app" packet-plan --state "$state" --base "$base"; }
last=$(snapshot)
plan=$(compile)
apply_plan "$plan"

nsenter --target "$a" --net -- "$dotnet" "$app" serve --mode packet --node A --state "$state" --base "$base" --cert-out "$run/A.pem" \
  >"$run/A.jsonl" 2>"$run/A.stderr" &
server_a=$!
children+=("$server_a")
nsenter --target "$b" --net -- "$dotnet" "$app" serve --mode packet --node B --state "$state" --base "$base" --cert-out "$run/B.pem" \
  >"$run/B.jsonl" 2>"$run/B.stderr" &
server_b=$!
children+=("$server_b")

capture_pids=()
if [[ "$capture" == --capture ]]; then
  for dev in rta rtb rca rcb; do
    tcpdump -Z root -i "$dev" -s 0 -U -w - >"$run/$dev.pcap" 2>"$run/$dev.capture.log" &
    children+=("$!")
    capture_pids+=("$!")
  done
fi

for ((i=0; i<200; i++)); do
  if grep -q '^READY' "$run/A.stderr" && grep -q '^READY' "$run/B.stderr"; then break; fi
  if ! kill -0 "$server_a" "$server_b"; then
    sed -n '1,20p' "$run/"{A,B}.stderr >&2
    exit 2
  fi
  sleep .05
done
grep -q '^READY' "$run/A.stderr"
grep -q '^READY' "$run/B.stderr"
if ((${#capture_pids[@]})) && ! kill -0 "${capture_pids[@]}" 2>/dev/null; then
  echo 'Packet capture failed to start; see *.capture.log.' >&2
  exit 2
fi
printf 'Packet lab ready. Logs and endpoint handles: %s\n' "$run"

while kill -0 "$server_a" "$server_b"; do
  current=$(snapshot)
  if [[ $current != "$last" ]]; then
    updated=$(compile)
    if [[ $updated != "$plan" ]]; then
      apply_plan "$updated"
      plan=$updated
    fi
    last=$current
  fi
  if ((${#capture_pids[@]})) && ! kill -0 "${capture_pids[@]}" 2>/dev/null; then
    echo 'Packet capture stopped unexpectedly; see *.capture.log.' >&2
    exit 2
  fi
  sleep .25
done
echo 'An endpoint stopped; see the run directory for logs.' >&2
exit 2
