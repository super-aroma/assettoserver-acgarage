#!/usr/bin/env bash
# Tests setup-relay.sh in --dry-run mode (no root, no network changes needed).
set -euo pipefail

HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
SETUP=$(cd "$HERE/../vps" && pwd)/setup-relay.sh
TMP=$(mktemp -d)
trap 'rm -rf "$TMP"' EXIT

PASS=0 FAIL=0
pass() { PASS=$((PASS + 1)); echo "  ok   - $*"; }
fail() { FAIL=$((FAIL + 1)); echo "  FAIL - $*"; }
expect_eq() { if [[ $2 == "$3" ]]; then pass "$1"; else fail "$1: got '$2', expected '$3'"; fi; }
expect_ne() { if [[ $2 != "$3" ]]; then pass "$1"; else fail "$1: both are '$2'"; fi; }
expect_contains() { if [[ $2 == *"$3"* ]]; then pass "$1"; else fail "$1: '$3' not in output"; fi; }
expect_not_contains() { if [[ $2 != *"$3"* ]]; then pass "$1"; else fail "$1: '$3' unexpectedly present"; fi; }
expect_file_mode() { expect_eq "$1" "$(stat -c %a "$2" 2>/dev/null)" "$3"; }

# value of "Key = value" in a WireGuard config
conf_get() { sed -n "s/^[[:space:]]*$2[[:space:]]*=[[:space:]]*//p" "$1" | head -n1; }

HAVE_WG=0
command -v wg >/dev/null && HAVE_WG=1
pubkey_of() { printf '%s\n' "$1" | wg pubkey; }

setup() {  # setup ROOT args...  (output in $OUT, status in $RC)
    local root=$1
    shift
    set +e
    OUT=$(env -u SUDO_USER bash "$SETUP" --dry-run --root "$root" "$@" 2>&1)
    RC=$?
    set -e
}

check_common() {  # check_common NAME ROOT
    local n=$1 r=$2
    expect_eq "[$n] exit code 0" "$RC" 0
    expect_file_mode "[$n] wg0.conf is 600" "$r/etc/wireguard/wg0.conf" 600
    expect_file_mode "[$n] server.key is 600" "$r/etc/acgarage-relay/keys/server.key" 600
    expect_file_mode "[$n] keys dir is 700" "$r/etc/acgarage-relay/keys" 700
    expect_file_mode "[$n] home-peer.conf is 600" "$r/root/acgarage-relay/home-peer.conf" 600
    expect_file_mode "[$n] client dir is 700" "$r/root/acgarage-relay" 700
    expect_file_mode "[$n] rules script is executable" "$r/etc/acgarage-relay/relay-rules.sh" 755
    expect_file_mode "[$n] status command installed" "$r/usr/local/sbin/acgarage-relay-status" 755
    expect_contains "[$n] sysctl enables forwarding" "$(cat "$r/etc/sysctl.d/99-acgarage-relay.conf")" "net.ipv4.ip_forward = 1"
    expect_eq "[$n] wg0.conf PostUp" "$(conf_get "$r/etc/wireguard/wg0.conf" PostUp)" "/etc/acgarage-relay/relay-rules.sh up %i"
    expect_eq "[$n] wg0.conf PostDown" "$(conf_get "$r/etc/wireguard/wg0.conf" PostDown)" "/etc/acgarage-relay/relay-rules.sh down %i"
    expect_eq "[$n] wg0.conf peer key = home.pub" "$(conf_get "$r/etc/wireguard/wg0.conf" PublicKey)" "$(cat "$r/etc/acgarage-relay/keys/home.pub")"
    expect_eq "[$n] wg0.conf private key = server.key" "$(conf_get "$r/etc/wireguard/wg0.conf" PrivateKey)" "$(cat "$r/etc/acgarage-relay/keys/server.key")"
    expect_eq "[$n] client peer key = server.pub" "$(conf_get "$r/root/acgarage-relay/home-peer.conf" PublicKey)" "$(cat "$r/etc/acgarage-relay/keys/server.pub")"
    expect_eq "[$n] client keepalive 25" "$(conf_get "$r/root/acgarage-relay/home-peer.conf" PersistentKeepalive)" 25
    expect_not_contains "[$n] client config has no DNS line" "$(grep -v '^#' "$r/root/acgarage-relay/home-peer.conf")" "DNS"
    if (( HAVE_WG )); then
        expect_eq "[$n] server.pub matches server.key" "$(pubkey_of "$(cat "$r/etc/acgarage-relay/keys/server.key")")" "$(cat "$r/etc/acgarage-relay/keys/server.pub")"
        expect_eq "[$n] home private key matches home.pub" "$(pubkey_of "$(conf_get "$r/root/acgarage-relay/home-peer.conf" PrivateKey)")" "$(cat "$r/etc/acgarage-relay/keys/home.pub")"
    fi
    expect_contains "[$n] systemd unit enabled" "$OUT" "[dry-run] systemctl enable wg-quick@wg0"
    expect_contains "[$n] systemd unit restarted" "$OUT" "[dry-run] systemctl restart wg-quick@wg0"
    expect_contains "[$n] summary lists the WireGuard ingress rule" "$OUT" "UDP  $3   (WireGuard from the home PC)"
    if bash -n "$r/etc/acgarage-relay/relay-rules.sh"; then pass "[$n] rules script parses"; else fail "[$n] rules script parses"; fi
    # shellcheck source=/dev/null
    if ( set -u; . "$r/etc/acgarage-relay/relay.conf"; [[ -n $MODE ]] ); then pass "[$n] relay.conf is sourceable"; else fail "[$n] relay.conf is sourceable"; fi
}

count() { grep -c -- "$2" <<<"$1" || true; }

echo "# 1. defaults: full mode, 9600 / 8081"
R1=$TMP/r1
setup "$R1" --endpoint 198.51.100.10
check_common defaults "$R1" 51820
C=$R1/root/acgarage-relay/home-peer.conf W=$R1/etc/wireguard/wg0.conf
expect_eq "[defaults] VPS address" "$(conf_get "$W" Address)" "10.96.0.1/24"
expect_eq "[defaults] listen port" "$(conf_get "$W" ListenPort)" 51820
expect_eq "[defaults] VPS MTU" "$(conf_get "$W" MTU)" 1380
expect_eq "[defaults] peer AllowedIPs" "$(conf_get "$W" AllowedIPs)" "10.96.0.2/32"
expect_eq "[defaults] client address" "$(conf_get "$C" Address)" "10.96.0.2/24"
expect_eq "[defaults] client MTU" "$(conf_get "$C" MTU)" 1380
expect_eq "[defaults] client endpoint" "$(conf_get "$C" Endpoint)" "198.51.100.10:51820"
expect_eq "[defaults] client AllowedIPs (full)" "$(conf_get "$C" AllowedIPs)" "0.0.0.0/1, 128.0.0.0/1"
expect_contains "[defaults] metadata line for the Windows scripts" "$(cat "$C")" "# acgarage-relay: mode=full game-ports=9600 http-ports=8081 vps-tunnel-ip=10.96.0.1"
expect_eq "[defaults] 3 DNAT rules (9600 tcp+udp, 8081 tcp)" "$(count "$OUT" ' -j DNAT ')" 3
expect_contains "[defaults] DNAT tcp 9600" "$OUT" "-p tcp --dport 9600 -j DNAT --to-destination 10.96.0.2"
expect_contains "[defaults] DNAT udp 9600" "$OUT" "-p udp --dport 9600 -j DNAT --to-destination 10.96.0.2"
expect_contains "[defaults] DNAT tcp 8081" "$OUT" "-p tcp --dport 8081 -j DNAT --to-destination 10.96.0.2"
expect_not_contains "[defaults] no udp 8081" "$OUT" "-p udp --dport 8081"
expect_contains "[defaults] masquerade tunnel-originated traffic" "$OUT" "-A ACGRELAY-POSTROUTING -s 10.96.0.0/24 -o"
expect_not_contains "[defaults] no SNAT in full mode" "$OUT" "-j SNAT"
expect_contains "[defaults] WireGuard port opened in INPUT" "$OUT" "-A ACGRELAY-INPUT -p udp --dport 51820 -j ACCEPT"
expect_contains "[defaults] jumps are inserted at the top" "$OUT" "-t filter -I FORWARD 1 -j ACGRELAY-FORWARD"
expect_eq "[defaults] no -A on built-in chains" "$(grep -cE ' -A (INPUT|FORWARD|PREROUTING|POSTROUTING) ' <<<"$OUT" || true)" 0

echo "# 2. idempotency: second run with the same options"
cp -a "$R1" "$TMP/r1-before"
setup "$R1" --endpoint 198.51.100.10
expect_eq "[rerun] exit code 0" "$RC" 0
expect_contains "[rerun] server key kept" "$OUT" "Keeping the existing server key."
expect_contains "[rerun] home key kept" "$OUT" "Keeping the existing home PC public key."
if diff -r "$TMP/r1-before" "$R1" >/dev/null; then pass "[rerun] no file changed"; else fail "[rerun] files changed: $(diff -rq "$TMP/r1-before" "$R1" | head -3)"; fi

echo "# 3. rerun without options keeps the previous settings"
R3=$TMP/r3
setup "$R3" --mode snat --game-ports 9600,9601 --http-ports 8081,8082 --endpoint 198.51.100.10 --mtu 1360
cp "$R3/etc/acgarage-relay/relay.conf" "$TMP/relay3.conf"
setup "$R3"
expect_eq "[prev] exit code 0" "$RC" 0
expect_contains "[prev] says it reuses relay.conf" "$OUT" "its values are the defaults"
if diff "$TMP/relay3.conf" "$R3/etc/acgarage-relay/relay.conf" >/dev/null; then pass "[prev] relay.conf unchanged"; else fail "[prev] relay.conf changed"; fi
expect_eq "[prev] still 6 DNAT rules" "$(count "$OUT" ' -j DNAT ')" 6
expect_eq "[prev] endpoint kept" "$(conf_get "$R3/root/acgarage-relay/home-peer.conf" Endpoint)" "198.51.100.10:51820"

echo "# 4. snat mode, two servers"
R4=$TMP/r4
setup "$R4" --mode snat --game-ports 9600,9601 --http-ports 8081,8082 --endpoint 198.51.100.10
check_common snat "$R4" 51820
C=$R4/root/acgarage-relay/home-peer.conf
expect_eq "[snat] client AllowedIPs: tunnel, lobby, ip-api" "$(conf_get "$C" AllowedIPs)" "10.96.0.0/24, 93.57.10.21/32, 208.95.112.1/32"
expect_eq "[snat] 6 DNAT rules" "$(count "$OUT" ' -j DNAT ')" 6
for p in 9600 9601; do
    expect_contains "[snat] DNAT tcp $p" "$OUT" "-p tcp --dport $p -j DNAT"
    expect_contains "[snat] DNAT udp $p" "$OUT" "-p udp --dport $p -j DNAT"
done
for p in 8081 8082; do expect_contains "[snat] DNAT tcp $p" "$OUT" "-p tcp --dport $p -j DNAT"; done
expect_contains "[snat] SNAT DNATed traffic to the VPS tunnel IP" "$OUT" "-o wg0 -d 10.96.0.2 -m conntrack --ctstate DNAT -j SNAT --to-source 10.96.0.1"
expect_contains "[snat] summary game ports" "$OUT" "UDP  9600,9601   (game)"
expect_contains "[snat] summary http ports" "$OUT" "TCP  8081,8082   (HTTP / Content Manager)"

echo "# 5. custom subnet / MTU / WireGuard port"
R5=$TMP/r5
setup "$R5" --subnet 10.77.5 --mtu 1360 --wg-port 51999 --game-ports 9700 --http-ports 8090 --endpoint relay.example.net
check_common custom "$R5" 51999
C=$R5/root/acgarage-relay/home-peer.conf W=$R5/etc/wireguard/wg0.conf
expect_eq "[custom] VPS address" "$(conf_get "$W" Address)" "10.77.5.1/24"
expect_eq "[custom] peer AllowedIPs" "$(conf_get "$W" AllowedIPs)" "10.77.5.2/32"
expect_eq "[custom] listen port" "$(conf_get "$W" ListenPort)" 51999
expect_eq "[custom] client MTU" "$(conf_get "$C" MTU)" 1360
expect_eq "[custom] client endpoint (DNS name)" "$(conf_get "$C" Endpoint)" "relay.example.net:51999"
expect_contains "[custom] DNAT to the custom home IP" "$OUT" "-p udp --dport 9700 -j DNAT --to-destination 10.77.5.2"
expect_contains "[custom] INPUT opens the custom WireGuard port" "$OUT" "--dport 51999 -j ACCEPT"

echo "# 6. mode change on rerun keeps the home key while home-peer.conf is still there"
K_BEFORE=$(conf_get "$R1/root/acgarage-relay/home-peer.conf" PrivateKey)
setup "$R1" --mode snat
expect_eq "[switch] exit code 0" "$RC" 0
expect_eq "[switch] same home private key" "$(conf_get "$R1/root/acgarage-relay/home-peer.conf" PrivateKey)" "$K_BEFORE"
expect_eq "[switch] AllowedIPs updated" "$(conf_get "$R1/root/acgarage-relay/home-peer.conf" AllowedIPs)" "10.96.0.0/24, 93.57.10.21/32, 208.95.112.1/32"

echo "# 7. home-peer.conf deleted (as instructed) then rerun"
rm "$R1/root/acgarage-relay/home-peer.conf"
HOME_PUB=$(cat "$R1/etc/acgarage-relay/keys/home.pub")
SERVER_KEY=$(cat "$R1/etc/acgarage-relay/keys/server.key")
setup "$R1" --mode full
expect_eq "[deleted] exit code 0" "$RC" 0
expect_eq "[deleted] home.pub kept" "$(cat "$R1/etc/acgarage-relay/keys/home.pub")" "$HOME_PUB"
if [[ -e $R1/root/acgarage-relay/home-peer.conf ]]; then fail "[deleted] home-peer.conf must not come back without the key"; else pass "[deleted] home-peer.conf not recreated"; fi
expect_contains "[deleted] explains how to get a new client config" "$OUT" "--rotate-home-key"

echo "# 8. --rotate-home-key"
setup "$R1" --rotate-home-key
expect_eq "[rotate] exit code 0" "$RC" 0
expect_ne "[rotate] home.pub changed" "$(cat "$R1/etc/acgarage-relay/keys/home.pub")" "$HOME_PUB"
expect_eq "[rotate] server key unchanged" "$(cat "$R1/etc/acgarage-relay/keys/server.key")" "$SERVER_KEY"
expect_eq "[rotate] wg0.conf has the new home key" "$(conf_get "$R1/etc/wireguard/wg0.conf" PublicKey)" "$(cat "$R1/etc/acgarage-relay/keys/home.pub")"
expect_contains "[rotate] warns that the PC must be updated" "$OUT" "the home key changed"
if (( HAVE_WG )); then
    expect_eq "[rotate] new home-peer.conf matches" "$(pubkey_of "$(conf_get "$R1/root/acgarage-relay/home-peer.conf" PrivateKey)")" "$(cat "$R1/etc/acgarage-relay/keys/home.pub")"
fi

echo "# 9. no --endpoint in a dry run -> placeholder, relay.conf stays sourceable"
R9=$TMP/r9
setup "$R9"
expect_eq "[placeholder] exit code 0" "$RC" 0
expect_eq "[placeholder] endpoint placeholder" "$(conf_get "$R9/root/acgarage-relay/home-peer.conf" Endpoint)" "<VPS_PUBLIC_IP>:51820"
expect_contains "[placeholder] warns" "$OUT" "re-run with --endpoint"
expect_eq "[placeholder] relay.conf ENDPOINT empty" "$(grep '^ENDPOINT=' "$R9/etc/acgarage-relay/relay.conf")" "ENDPOINT="

echo "# 10. stand-in keys when wg is not installed (test hook)"
R10=$TMP/r10
OUT=$(env -u SUDO_USER ACGRELAY_FAKE_KEYS=1 bash "$SETUP" --dry-run --root "$R10" --endpoint 198.51.100.10 2>&1); RC=$?
expect_eq "[fakekeys] exit code 0" "$RC" 0
K=$(cat "$R10/etc/acgarage-relay/keys/server.pub")
if [[ $K =~ ^[A-Za-z0-9+/]{43}=$ ]]; then pass "[fakekeys] key format"; else fail "[fakekeys] key format: $K"; fi
OUT=$(env -u SUDO_USER ACGRELAY_FAKE_KEYS=1 bash "$SETUP" --dry-run --root "$R10" 2>&1)
expect_eq "[fakekeys] home private key recovered on rerun" "$(conf_get "$R10/root/acgarage-relay/home-peer.conf" Endpoint)" "198.51.100.10:51820"

echo "# 11. sudo user gets the client file in their home"
R11=$TMP/r11
OUT=$(SUDO_USER=nobody bash "$SETUP" --dry-run --root "$R11" --endpoint 198.51.100.10 2>&1); RC=$?
NOBODY_HOME=$(getent passwd nobody | cut -d: -f6)
expect_eq "[sudo] exit code 0" "$RC" 0
if [[ -f $R11$NOBODY_HOME/acgarage-relay/home-peer.conf ]]; then pass "[sudo] client file in ~nobody"; else fail "[sudo] client file in ~nobody"; fi
expect_contains "[sudo] ownership handed to the sudo user" "$OUT" "[dry-run] chown -R nobody:"
expect_contains "[sudo] scp hint uses the sudo user" "$OUT" "scp -i <your-ssh-key> nobody@198.51.100.10:acgarage-relay/home-peer.conf"

echo "# 12. invalid input is rejected"
bad() {  # bad DESC args...
    local d=$1
    shift
    setup "$TMP/bad" "$@"
    if (( RC != 0 )); then pass "[invalid] $d"; else fail "[invalid] $d (exit 0)"; fi
}
bad "port 22" --game-ports 22
bad "port 0" --game-ports 0
bad "port 70000" --http-ports 70000
bad "not a number" --game-ports abc
bad "duplicate" --game-ports 9600,9600
bad "game = http" --game-ports 9600 --http-ports 9600
bad "game = WireGuard port" --game-ports 51820 --http-ports 8081
bad "mode" --mode tunnel
bad "MTU too big" --mtu 9000
bad "subnet" --subnet 10.96
bad "subnet octet" --subnet 10.300.0
bad "endpoint with spaces" --endpoint "1.2.3.4 x"
bad "unknown option" --frobnicate
set +e
OUT=$(bash "$SETUP" --dry-run 2>&1); RC=$?
set -e
if (( RC != 0 )) && [[ $OUT == *"--root"* ]]; then pass "[invalid] --dry-run without --root"; else fail "[invalid] --dry-run without --root"; fi
set +e
OUT=$(bash "$SETUP" --root "$TMP/x" 2>&1); RC=$?
set -e
if (( RC != 0 )); then pass "[invalid] --root without --dry-run"; else fail "[invalid] --root without --dry-run"; fi
if [[ ! -e $TMP/bad/etc/wireguard/wg0.conf ]]; then pass "[invalid] nothing written for invalid input"; else fail "[invalid] files written for invalid input"; fi
expect_contains "[invalid] good port list with spaces is accepted" "$(setup "$TMP/sp" --game-ports '9600, 9601' --http-ports '8081, 8082' --endpoint 198.51.100.10; echo "$RC $(grep ^GAME_PORTS "$TMP/sp/etc/acgarage-relay/relay.conf")")" "0 GAME_PORTS=9600,9601"

setup "$TMP/extra" --http-ports 8081,8082 --endpoint 198.51.100.10
if (( RC == 0 )) && [[ $OUT != *"needs one of each"* ]]; then pass "[ports] an extra HTTP port: no warning"; else fail "[ports] an extra HTTP port: no warning"; fi
setup "$TMP/few" --game-ports 9600,9601 --endpoint 198.51.100.10
expect_contains "[ports] fewer HTTP ports than game ports" "$OUT" "needs one of each"

echo "# 13. a foreign wg0.conf is never overwritten"
R13=$TMP/r13
mkdir -p "$R13/etc/wireguard"
printf '[Interface]\nPrivateKey = keep-me\n' >"$R13/etc/wireguard/wg0.conf"
setup "$R13" --endpoint 198.51.100.10
if (( RC != 0 )) && grep -q keep-me "$R13/etc/wireguard/wg0.conf"; then pass "[foreign] refused, file kept"; else fail "[foreign] foreign wg0.conf"; fi

echo "# 14. rules script up/down logic with a fake iptables"
FAKE_IPT=$TMP/fake-iptables
cat >"$FAKE_IPT" <<'EOF'
#!/usr/bin/env bash
echo "$*" >>"$FAKE_IPT_LOG"
case " $* " in *" -C "*|*" -D "*) exit 1 ;; esac
exit 0
EOF
chmod +x "$FAKE_IPT"
export FAKE_IPT_LOG=$TMP/ipt.log
: >"$FAKE_IPT_LOG"
ACGRELAY_CONF=$R4/etc/acgarage-relay/relay.conf ACGRELAY_IPTABLES=$FAKE_IPT ACGRELAY_PUB_IF=ens3 ACGRELAY_NO_SYSCTL=1 \
    bash "$R4/etc/acgarage-relay/relay-rules.sh" up wg0 2>/dev/null
LOG=$(cat "$FAKE_IPT_LOG")
expect_eq "[fake-ipt] 5 chains created" "$(grep -c -- ' -N ACGRELAY-' <<<"$LOG")" 5
expect_eq "[fake-ipt] 5 chains flushed" "$(grep -c -- ' -F ACGRELAY-' <<<"$LOG")" 5
expect_eq "[fake-ipt] 5 jumps inserted at position 1" "$(grep -cE -- ' -I (INPUT|FORWARD|PREROUTING|POSTROUTING) 1 -j ACGRELAY-' <<<"$LOG")" 5
expect_contains "[fake-ipt] uses the overridden public interface" "$LOG" "-i ens3 -p udp --dport 9601 -j DNAT --to-destination 10.96.0.2"
expect_contains "[fake-ipt] waits for the xtables lock" "$LOG" "-w -t nat -A ACGRELAY-PREROUTING"
: >"$FAKE_IPT_LOG"
ACGRELAY_IPTABLES=$FAKE_IPT bash "$R4/etc/acgarage-relay/relay-rules.sh" down wg0 2>/dev/null
LOG=$(cat "$FAKE_IPT_LOG")
expect_eq "[fake-ipt] down deletes 5 chains" "$(grep -c -- ' -X ACGRELAY-' <<<"$LOG")" 5
if ACGRELAY_CONF=/nonexistent ACGRELAY_IPTABLES=$FAKE_IPT bash "$R4/etc/acgarage-relay/relay-rules.sh" up wg0 2>/dev/null; then
    fail "[fake-ipt] up without relay.conf must fail"
else
    pass "[fake-ipt] up without relay.conf fails"
fi

echo "# 15. shellcheck of the generated rules script"
if command -v shellcheck >/dev/null; then
    if shellcheck "$R4/etc/acgarage-relay/relay-rules.sh"; then pass "[shellcheck] generated relay-rules.sh"; else fail "[shellcheck] generated relay-rules.sh"; fi
else
    echo "  skip - shellcheck not installed"
fi

echo "# 16. --uninstall"
R16=$TMP/r16
setup "$R16" --mode snat --endpoint 198.51.100.10
OLD_KEY=$(cat "$R16/etc/acgarage-relay/keys/server.key")
setup "$R16" --uninstall
expect_eq "[uninstall] exit code 0" "$RC" 0
expect_contains "[uninstall] disables the unit" "$OUT" "[dry-run] systemctl disable --now wg-quick@wg0"
expect_contains "[uninstall] removes the rules" "$OUT" "[dry-run] /etc/acgarage-relay/relay-rules.sh down wg0"
for f in etc/wireguard/wg0.conf etc/acgarage-relay etc/sysctl.d/99-acgarage-relay.conf \
         usr/local/sbin/acgarage-relay-status root/acgarage-relay/home-peer.conf root/acgarage-relay; do
    if [[ -e $R16/$f ]]; then fail "[uninstall] /$f removed"; else pass "[uninstall] /$f removed"; fi
done
expect_contains "[uninstall] reminds about the OCI ingress rules" "$OUT" "UDP 51820, TCP+UDP 9600, TCP 8081"
setup "$R16" --uninstall
expect_eq "[uninstall] second uninstall is harmless" "$RC" 0
setup "$R16" --endpoint 198.51.100.10
expect_ne "[uninstall] a new setup makes new keys" "$(cat "$R16/etc/acgarage-relay/keys/server.key")" "$OLD_KEY"
setup "$R13" --uninstall
if grep -q keep-me "$R13/etc/wireguard/wg0.conf"; then pass "[uninstall] foreign wg0.conf left alone"; else fail "[uninstall] foreign wg0.conf deleted"; fi
expect_not_contains "[uninstall] foreign wg0 tunnel is not stopped" "$OUT" "systemctl disable"
expect_contains "[uninstall] says the foreign tunnel keeps running" "$OUT" "wg-quick@wg0 is left running"

echo "# 17. --uninstall on a real install (ROOT empty), system commands stubbed"
# A real run has ROOT="" (files at their real paths). The paths point into a temp dir here and
# systemctl / ip / wg-quick / iptables are stubs, so nothing on this machine changes.
R17=$TMP/r17
setup "$R17" --endpoint 198.51.100.10
STUB_LOG=$TMP/r17-stub.log
: >"$STUB_LOG"
set +e
# shellcheck disable=SC2016  # the script for bash -c expands its own variables
OUT=$(env -u SUDO_USER ACGRELAY_IPTABLES="$FAKE_IPT" FAKE_IPT_LOG="$STUB_LOG" bash -c '
    set -euo pipefail
    source "$1"
    r=$2 log=$3
    systemctl() { echo "systemctl $*" >>"$log"; }
    ip() { echo "ip $*" >>"$log"; }
    wg-quick() { echo "wg-quick $*" >>"$log"; }
    DRY_RUN=0 ROOT="" WG_IF=wg0
    CONF_DIR=$r/etc/acgarage-relay WG_CONF=$r/etc/wireguard/wg0.conf RULES_SCRIPT=$r/etc/acgarage-relay/relay-rules.sh
    SYSCTL_CONF=$r/etc/sysctl.d/99-acgarage-relay.conf STATUS_CMD=$r/usr/local/sbin/acgarage-relay-status
    PREV_CLIENT_DIR=$r/root/acgarage-relay PREV_WG_PORT=51820 PREV_GAME_PORTS=9600 PREV_HTTP_PORTS=8081
    # relay-rules.sh reads its settings from here
    export ACGRELAY_CONF=$CONF_DIR/relay.conf ACGRELAY_PUB_IF=eth0
    uninstall_relay
' _ "$SETUP" "$R17" "$STUB_LOG" 2>&1)
RC=$?
set -e
expect_eq "[real uninstall] exit code 0" "$RC" 0
expect_contains "[real uninstall] finishes with the manual steps" "$OUT" "Done. Still to do by hand"
for f in etc/acgarage-relay etc/wireguard/wg0.conf etc/sysctl.d/99-acgarage-relay.conf \
         usr/local/sbin/acgarage-relay-status root/acgarage-relay; do
    if [[ -e $R17/$f ]]; then fail "[real uninstall] /$f removed"; else pass "[real uninstall] /$f removed"; fi
done
expect_contains "[real uninstall] stops the relay tunnel" "$(cat "$STUB_LOG")" "systemctl disable --now wg-quick@wg0"
expect_contains "[real uninstall] removes the iptables jumps" "$(cat "$STUB_LOG")" "-D INPUT -j ACGRELAY-INPUT"

echo "setup dry-run: $PASS passed, $FAIL failed"
(( FAIL == 0 ))
