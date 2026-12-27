#!/usr/bin/env bash
# End-to-end test of the relay with network namespaces.
# Needs root (CAP_NET_ADMIN), iproute2, iptables, python3, curl. Exit 77 = skipped.
#
#   [inet] player 203.0.113.10, lobby 93.57.10.21, ip-api 208.95.112.1, site 203.0.113.10:8000
#      | inet0 198.51.100.254            isp0 192.0.2.1 |
#      | pub0  198.51.100.1 (VPS)        lan0 192.0.2.2 | (home ISP line, "home public IP")
#   [vps] wg0 10.96.0.1 ==== tunnel ==== acgarage 10.96.0.2 [home]
#
# Two tunnel variants, each run in "full" and "snat" mode:
#   veth       the tunnel is a veth pair named wg0/acgarage and relay-rules.sh is run by
#              hand; the home routes mimic what WireGuard for Windows installs.
#   wireguard  a real WireGuard tunnel: wg-quick brings up the GENERATED wg0.conf (its
#              PostUp/PostDown run relay-rules.sh) and the GENERATED home-peer.conf.
#              Uses the kernel module or wireguard-go (+ /dev/net/tun); skipped if neither.
# The VPS namespace starts with Oracle-Cloud-like iptables (INPUT/FORWARD REJECT).
set -euo pipefail

HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
RELAY=$(cd "$HERE/.." && pwd)
SETUP=$RELAY/vps/setup-relay.sh
STATUS=$RELAY/vps/relay-status.sh
FAKE=$HERE/fake_servers.py

skip() { echo "SKIP: $*"; exit 77; }
(( EUID == 0 )) || skip "needs root"
for c in ip iptables iptables-save iptables-restore python3 curl; do
    command -v "$c" >/dev/null || skip "missing command: $c"
done

SFX=$$
INET=acgt-inet-$SFX VPS=acgt-vps-$SFX HOME_NS=acgt-home-$SFX
ip netns add "$INET" 2>/dev/null || skip "cannot create network namespaces (no CAP_NET_ADMIN?)"
ip netns del "$INET"

TMP=$(mktemp -d)
PIDS=()
kill_bg() {
    local p
    for p in "${PIDS[@]}"; do kill "$p" 2>/dev/null || true; done
    PIDS=()
    for p in "$TMP"/wireguard-go-*.pid; do
        [[ -f $p ]] && kill "$(cat "$p")" 2>/dev/null
        rm -f "$p"
    done
}
teardown() {
    kill_bg
    for n in "$INET" "$VPS" "$HOME_NS"; do ip netns del "$n" 2>/dev/null || true; done
}
trap 'teardown; rm -rf "$TMP"' EXIT

PASS=0 FAIL=0
pass() { PASS=$((PASS + 1)); echo "  ok   - $*"; }
fail() { FAIL=$((FAIL + 1)); echo "  FAIL - $*"; }
expect_eq() {  # desc actual expected
    if [[ $2 == "$3" ]]; then pass "$1"; else fail "$1: got '$2', expected '$3'"; fi
}
expect_contains() {  # desc haystack needle
    if [[ $2 == *"$3"* ]]; then pass "$1"; else fail "$1: '$3' not found in: $2"; fi
}

nsx() { local ns=$1; shift; ip netns exec "$ns" "$@"; }
player() { nsx "$INET" python3 "$FAKE" client "$@" --src 203.0.113.10 --dst 198.51.100.1 2>/dev/null || true; }
rules_snapshot() {  # rules and our chains from iptables-save (no counters, no empty tables)
    nsx "$VPS" iptables-save | grep -E '^(\*|-A|:ACGRELAY)' | sed -E 's/\[[0-9]+:[0-9]+\]//' \
        | awk '/^\*/ { t = $0; next } { print t " " $0 }'
}

start_bg() {  # start_bg NS LOGFILE cmd... ; waits for READY
    local ns=$1 log=$2 i
    shift 2
    # "ip netns exec" execs the command, so $! is the server itself
    ip netns exec "$ns" "$@" >"$log" 2>&1 &
    PIDS+=($!)
    for (( i = 0; i < 100; i++ )); do
        grep -q READY "$log" 2>/dev/null && return 0
        sleep 0.1
    done
    echo "server did not start: $*" >&2
    cat "$log" >&2
    return 1
}

# ------------------------------------------------------------ WireGuard support
WG_VARIANT_REASON=""
WG_USERSPACE=""
if ! command -v wg-quick >/dev/null || ! command -v wg >/dev/null; then
    WG_VARIANT_REASON="wg-quick/wg not installed (apt-get install wireguard-tools)"
elif ip link add acgt-probe$SFX type wireguard 2>/dev/null; then
    ip link del acgt-probe$SFX
elif command -v wireguard-go >/dev/null && [[ -c /dev/net/tun ]]; then
    if [[ -e /var/run/wireguard/wg0.sock || -e /var/run/wireguard/acgarage.sock ]]; then
        WG_VARIANT_REASON="a userspace wg0/acgarage interface already exists on this host"
    else
        # wg-quick runs this instead of a daemonizing wireguard-go
        WG_USERSPACE=$TMP/wireguard-go-wrapper
        cat >"$WG_USERSPACE" <<EOF
#!/usr/bin/env bash
WG_PROCESS_FOREGROUND=1 wireguard-go "\$1" >"$TMP/wireguard-go-\$1.log" 2>&1 &
echo \$! >"$TMP/wireguard-go-\$1.pid"
for i in \$(seq 50); do [[ -S /var/run/wireguard/\$1.sock ]] && exit 0; sleep 0.1; done
exit 1
EOF
        chmod +x "$WG_USERSPACE"
    fi
else
    WG_VARIANT_REASON="no WireGuard kernel module and no wireguard-go + /dev/net/tun (apt-get install wireguard-go)"
fi

oci_baseline() {
    nsx "$VPS" iptables-restore <<'EOF'
*filter
:INPUT ACCEPT [0:0]
:FORWARD ACCEPT [0:0]
:OUTPUT ACCEPT [0:0]
-A INPUT -m state --state RELATED,ESTABLISHED -j ACCEPT
-A INPUT -p icmp -j ACCEPT
-A INPUT -i lo -j ACCEPT
-A INPUT -p udp -m udp --sport 123 -j ACCEPT
-A INPUT -p tcp -m state --state NEW -m tcp --dport 22 -j ACCEPT
-A INPUT -j REJECT --reject-with icmp-host-prohibited
-A FORWARD -j REJECT --reject-with icmp-host-prohibited
COMMIT
EOF
}

topology() {  # topology MODE TUNNEL
    local mode=$1 tunnel=$2
    ip netns add "$INET"; ip netns add "$VPS"; ip netns add "$HOME_NS"
    ip link add pub0 netns "$VPS" type veth peer name inet0 netns "$INET"
    ip link add lan0 netns "$HOME_NS" type veth peer name isp0 netns "$INET"

    # shellcheck disable=SC2016  # $a expands inside the namespace shell
    nsx "$INET" sh -ec '
        ip link set lo up; ip link set inet0 up; ip link set isp0 up
        ip addr add 198.51.100.254/24 dev inet0
        ip addr add 192.0.2.1/24 dev isp0
        for a in 203.0.113.10 93.57.10.21 208.95.112.1; do ip addr add $a/32 dev lo; done
        sysctl -qw net.ipv4.ip_forward=1'
    nsx "$VPS" sh -ec '
        ip link set lo up; ip link set pub0 up
        ip addr add 198.51.100.1/24 dev pub0
        ip route add default via 198.51.100.254'
    nsx "$HOME_NS" sh -ec '
        ip link set lo up; ip link set lan0 up
        ip addr add 192.0.2.2/24 dev lan0
        ip route add default via 192.0.2.1'
    oci_baseline

    if [[ $tunnel == veth ]]; then
        ip link add wg0 netns "$VPS" type veth peer name acgarage netns "$HOME_NS"
        nsx "$VPS" sh -ec 'ip link set wg0 mtu 1380 up; ip addr add 10.96.0.1/24 dev wg0'
        nsx "$HOME_NS" sh -ec 'ip link set acgarage mtu 1380 up; ip addr add 10.96.0.2/24 dev acgarage'
        if [[ $mode == full ]]; then
            home_full_routes add
        else
            # what WireGuard for Windows installs for AllowedIPs = 10.96.0.0/24, 93.57.10.21/32, 208.95.112.1/32
            nsx "$HOME_NS" ip route add 93.57.10.21/32 via 10.96.0.1 dev acgarage
            nsx "$HOME_NS" ip route add 208.95.112.1/32 via 10.96.0.1 dev acgarage
        fi
    else
        # WireGuard for Windows keeps its own UDP packets on the physical adapter (it binds
        # the socket to the default-route interface); Linux wg-quick does not do that for
        # /1 routes, so pin the endpoint to the home line by hand.
        nsx "$HOME_NS" ip route add 198.51.100.1/32 via 192.0.2.1 dev lan0
    fi
}

home_full_routes() {  # add|del : AllowedIPs = 0.0.0.0/1, 128.0.0.0/1
    local via=()
    # a veth needs a gateway (ARP); a WireGuard interface is point-to-point
    [[ $CUR_TUNNEL == veth ]] && via=(via 10.96.0.1)
    nsx "$HOME_NS" ip route "$1" 0.0.0.0/1 "${via[@]}" dev acgarage
    nsx "$HOME_NS" ip route "$1" 128.0.0.0/1 "${via[@]}" dev acgarage
}

run_case() {  # run_case MODE TUNNEL
    local mode=$1 tunnel=$2 t="[$1/$2]" root=$TMP/root-$1-$2 conf rules expected out before after wgdir
    echo "# mode=$mode tunnel=$tunnel"
    CUR_TUNNEL=$tunnel
    env -u SUDO_USER bash "$SETUP" --dry-run --root "$root" --mode "$mode" \
        --game-ports 9600,9601 --http-ports 8081,8082 --endpoint 198.51.100.1 >"$TMP/setup.log" 2>&1 \
        || { cat "$TMP/setup.log"; fail "$t setup-relay.sh --dry-run"; return; }
    conf=$root/etc/acgarage-relay/relay.conf
    rules=$root/etc/acgarage-relay/relay-rules.sh

    topology "$mode" "$tunnel"
    before=$(rules_snapshot)

    # internet side services
    start_bg "$INET" "$TMP/lobby.log" python3 "$FAKE" echo-http --bind 93.57.10.21 --port 80
    start_bg "$INET" "$TMP/geoip.log" python3 "$FAKE" echo-http --bind 208.95.112.1 --port 80
    start_bg "$INET" "$TMP/site.log" python3 "$FAKE" echo-http --bind 203.0.113.10 --port 8000
    if [[ $tunnel == veth ]]; then
        : >"$TMP/wgsink"
        start_bg "$VPS" "$TMP/sink.log" python3 "$FAKE" udp-sink --bind 198.51.100.1 --port 51820 --out "$TMP/wgsink"
    fi

    expect_eq "$t before 'up': TCP 9600 is not forwarded" "$(player tcp --port 9600)" ""

    if [[ $tunnel == veth ]]; then
        if nsx "$VPS" env ACGRELAY_CONF="$conf" bash "$rules" up wg0 2>"$TMP/up.log"; then
            pass "$t relay-rules.sh up (public interface auto-detected)"
        else
            cat "$TMP/up.log"; fail "$t relay-rules.sh up"; teardown; return
        fi
    else
        # the generated configs, unchanged except for where relay-rules.sh lives in this test
        wgdir=$TMP/wg-$mode
        mkdir -p "$wgdir/vps" "$wgdir/home"
        sed "s#/etc/acgarage-relay/relay-rules.sh#env ACGRELAY_CONF=$conf bash $rules#" \
            "$root/etc/wireguard/wg0.conf" >"$wgdir/vps/wg0.conf"
        cp "$root/root/acgarage-relay/home-peer.conf" "$wgdir/home/acgarage.conf"
        chmod 600 "$wgdir/vps/wg0.conf" "$wgdir/home/acgarage.conf"
        if nsx "$VPS" env WG_QUICK_USERSPACE_IMPLEMENTATION="${WG_USERSPACE:-wireguard-go}" \
                wg-quick up "$wgdir/vps/wg0.conf" >"$TMP/up.log" 2>&1; then
            pass "$t wg-quick up wg0.conf (PostUp ran relay-rules.sh)"
        else
            cat "$TMP/up.log"; fail "$t wg-quick up wg0.conf"; teardown; return
        fi
        if nsx "$HOME_NS" env WG_QUICK_USERSPACE_IMPLEMENTATION="${WG_USERSPACE:-wireguard-go}" \
                wg-quick up "$wgdir/home/acgarage.conf" >"$TMP/up-home.log" 2>&1; then
            pass "$t wg-quick up home-peer.conf"
        else
            cat "$TMP/up-home.log"; fail "$t wg-quick up home-peer.conf"; teardown; return
        fi
        expect_eq "$t home tunnel MTU from home-peer.conf" "$(nsx "$HOME_NS" cat /sys/class/net/acgarage/mtu)" 1380
        expect_eq "$t VPS tunnel MTU from wg0.conf" "$(nsx "$VPS" cat /sys/class/net/wg0/mtu)" 1380
        # some traffic into the tunnel (PersistentKeepalive also starts a handshake by itself)
        nsx "$HOME_NS" python3 "$FAKE" client udp --src 10.96.0.2 --dst 10.96.0.1 --port 9 >/dev/null 2>&1 || true
        local i
        for (( i = 0; i < 50; i++ )); do
            out=$(nsx "$VPS" wg show wg0 latest-handshakes | awk '{print $2}')
            [[ -n $out && $out != 0 ]] && break
            sleep 0.1
        done
        if [[ -n $out && $out != 0 ]]; then pass "$t WireGuard handshake through the OCI-like firewall"; else fail "$t no WireGuard handshake"; fi
    fi
    expect_contains "$t up detected pub0" "$(cat "$TMP/up.log")" "public-if=pub0"
    expect_eq "$t ip_forward enabled by up" "$(nsx "$VPS" cat /proc/sys/net/ipv4/ip_forward)" "1"

    # AssettoServer stand-in starts after the tunnel, like it should in real life
    start_bg "$HOME_NS" "$TMP/home.log" python3 "$FAKE" home --tcp 9600,9601,9700 --udp 9600,9601 \
        --http 8081,8082 --geoip http://208.95.112.1/json

    if [[ $mode == full ]]; then expected=203.0.113.10; else expected=10.96.0.1; fi
    for p in 9600 9601; do
        expect_eq "$t player TCP $p reaches home, seen as $expected" "$(player tcp --port $p)" "SEEN $expected"
        expect_eq "$t player UDP $p reaches home and gets the reply, seen as $expected" "$(player udp --port $p)" "SEEN $expected"
    done
    for p in 8081 8082; do
        out=$(player http --port $p --path /INFO)
        expect_contains "$t player GET :$p/INFO, seen as $expected" "$out" "\"seen\":\"$expected\""
        expect_contains "$t /INFO on :$p publishes the VPS IP (GeoIP went through the relay)" "$out" "\"ip\":\"198.51.100.1\""
    done
    expect_eq "$t 300 KB HTTP response through the 1380-MTU tunnel" "$(player http --port 8081 --path /big)" "LEN 300000"
    expect_eq "$t non-forwarded TCP 9700 is rejected" "$(player tcp --port 9700)" ""
    expect_contains "$t MSS clamping rule loaded" "$(nsx "$VPS" iptables -t mangle -S ACGRELAY-MSS)" "--clamp-mss-to-pmtu"
    if [[ $mode == full ]]; then
        # negative control: VPS in full mode but the PC routes only the tunnel subnet
        # (snat-style AllowedIPs) -> replies leave via the home line and players time out
        home_full_routes del
        expect_eq "$t mode mismatch (PC without the /1 routes) breaks player connections" "$(player tcp --port 9600)" ""
        home_full_routes add
        expect_eq "$t ... and works again with them" "$(player tcp --port 9600)" "SEEN $expected"
    fi

    out=$(nsx "$HOME_NS" curl -sS -m 5 http://93.57.10.21/lobby.ashx/register 2>&1 || true)
    expect_eq "$t lobby registration leaves via the VPS" "$out" "OK SEEN 198.51.100.1"
    out=$(nsx "$HOME_NS" curl -sS -m 5 http://203.0.113.10:8000/ 2>&1 || true)
    if [[ $mode == full ]]; then
        expect_contains "$t other home traffic leaves via the VPS" "$out" '"query": "198.51.100.1"'
    else
        expect_contains "$t other home traffic stays on the home line" "$out" '"query": "192.0.2.2"'
    fi

    if [[ $tunnel == veth ]]; then
        nsx "$INET" python3 -c 'import socket; s=socket.socket(socket.AF_INET, socket.SOCK_DGRAM); s.bind(("203.0.113.10", 0)); s.sendto(b"x", ("198.51.100.1", 51820))'
        sleep 0.3
        expect_contains "$t UDP 51820 (WireGuard) passes the OCI INPUT REJECT" "$(cat "$TMP/wgsink")" "GOT 203.0.113.10"
    fi

    if [[ $tunnel == wireguard && $mode == full ]]; then
        # A router reboot: the home line drops and comes back with a new public
        # address. Nothing at home sends traffic on purpose: only PersistentKeepalive = 25
        # may bring the tunnel back (the VPS learns the new endpoint from it).
        local secs
        nsx "$HOME_NS" ip link set lan0 down
        sleep 2
        nsx "$HOME_NS" sh -ec '
            ip addr flush dev lan0
            ip addr add 192.0.2.3/24 dev lan0
            ip link set lan0 up
            ip route replace default via 192.0.2.1
            ip route replace 198.51.100.1/32 via 192.0.2.1 dev lan0'
        for (( secs = 0; secs < 45; secs++ )); do
            [[ $(nsx "$VPS" wg show wg0 endpoints) == *192.0.2.3:* ]] && break
            sleep 1
        done
        if (( secs < 45 )); then
            pass "$t tunnel recovers by itself after the home IP changed (${secs}s, keepalive only)"
        else
            fail "$t tunnel did not recover within 45 s after the home IP changed"
        fi
        expect_eq "$t players reach home again after the 'router reboot'" "$(player tcp --port 9600)" "SEEN 203.0.113.10"
    fi

    # idempotency: a second "up" changes nothing, one jump per chain
    after=$(rules_snapshot)
    nsx "$VPS" env ACGRELAY_CONF="$conf" bash "$rules" up wg0 2>/dev/null
    expect_eq "$t second 'up' leaves the ruleset unchanged" "$(rules_snapshot)" "$after"
    expect_eq "$t exactly 5 jumps into ACGRELAY chains" "$(rules_snapshot | grep -c -- '-j ACGRELAY-')" "5"
    expect_eq "$t INPUT jump is above the OCI REJECT" \
        "$(nsx "$VPS" iptables -S INPUT | sed -n 2p)" "-A INPUT -j ACGRELAY-INPUT"
    if [[ $mode == snat ]]; then
        expect_contains "$t SNAT rule present" "$after" "-j SNAT --to-source 10.96.0.1"
    elif [[ $after == *"-j SNAT"* ]]; then
        fail "$t no SNAT rule in full mode"
    else
        pass "$t no SNAT rule in full mode"
    fi

    # relay-status.sh (no systemd here; with veth there is no "wg show" either)
    out=$(nsx "$VPS" env ACGRELAY_CONF="$conf" bash "$STATUS" 2>&1 || true)
    expect_contains "$t status: TCP check" "$out" "[ OK ] TCP 10.96.0.2:9601 accepts connections"
    expect_contains "$t status: HTTP /INFO check" "$out" "[ OK ] GET http://10.96.0.2:8082/INFO -> name='fake AssettoServer'"
    expect_contains "$t status: /INFO ip check" "$out" "[ OK ] /INFO publishes ip=198.51.100.1 (this VPS)"
    # 8090: nothing listens there
    sed 's/^HTTP_PORTS=.*/HTTP_PORTS=8081,8082,8090/' "$conf" >"$conf.extra"
    expect_contains "$t status: extra port" "$(nsx "$VPS" env ACGRELAY_CONF="$conf.extra" bash "$STATUS" 2>&1 || true)" "[WARN] TCP 10.96.0.2:8090 does not answer (extra port)"
    sed 's/^HTTP_PORTS=.*/HTTP_PORTS=8081,8090/' "$conf" >"$conf.extra"
    expect_contains "$t status: a server is missing" "$(nsx "$VPS" env ACGRELAY_CONF="$conf.extra" bash "$STATUS" 2>&1 || true)" "[FAIL] GET http://10.96.0.2:8090/INFO failed"
    expect_contains "$t status: jump position check" "$out" "[ OK ] nat/PREROUTING jumps to ACGRELAY-PREROUTING first"
    expect_contains "$t status: counters listed" "$out" "dpt:9601 to:10.96.0.2"
    if [[ $tunnel == wireguard ]]; then
        expect_contains "$t status: handshake" "$out" "[ OK ] last handshake"
        expect_contains "$t status: transfer" "$out" "[ OK ] transfer: received"
        expect_contains "$t status: home endpoint is masked" "$out" "[ OK ] home PC endpoint: 192.0.x.x:"
    fi

    # down restores the Oracle baseline exactly
    if [[ $tunnel == veth ]]; then
        nsx "$VPS" env ACGRELAY_CONF="$conf" bash "$rules" down wg0 2>/dev/null
    else
        nsx "$HOME_NS" wg-quick down "$wgdir/home/acgarage.conf" >/dev/null 2>&1 || true
        if nsx "$VPS" wg-quick down "$wgdir/vps/wg0.conf" >"$TMP/down.log" 2>&1; then
            pass "$t wg-quick down (PostDown ran relay-rules.sh)"
        else
            cat "$TMP/down.log"; fail "$t wg-quick down"
        fi
    fi
    expect_eq "$t 'down' restores the original ruleset" "$(rules_snapshot)" "$before"
    expect_eq "$t after 'down': TCP 9600 is not forwarded" "$(player tcp --port 9600)" ""
    nsx "$VPS" env ACGRELAY_CONF="$conf" bash "$rules" down wg0 2>/dev/null
    pass "$t second 'down' is harmless"

    teardown
}

for tunnel in veth wireguard; do
    if [[ $tunnel == wireguard && -n $WG_VARIANT_REASON ]]; then
        echo "# SKIP tunnel=wireguard: $WG_VARIANT_REASON"
        continue
    fi
    [[ $tunnel == wireguard && -n $WG_USERSPACE ]] && echo "# (wireguard: no kernel module, using wireguard-go)"
    for mode in full snat; do run_case "$mode" "$tunnel"; done
done

echo "netns e2e: $PASS passed, $FAIL failed${WG_VARIANT_REASON:+ (real WireGuard variant skipped: $WG_VARIANT_REASON)}"
(( FAIL == 0 ))
