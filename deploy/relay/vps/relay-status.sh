#!/usr/bin/env bash
# relay-status.sh - show the state of the acgarage WireGuard relay. Run as root on the VPS.
# (setup-relay.sh also installs it as /usr/local/sbin/acgarage-relay-status)
#
#   --show-endpoint   print the home PC's public address unmasked (it is the home IP,
#                     so it is masked by default in case you paste this output somewhere)
#
# Exit code: 0 = everything OK, 1 = something failed (see FAIL lines).
#
# Part of deploy/relay of the ACGarage fork of AssettoServer (AGPL-3.0-or-later).
set -uo pipefail

CONF=${ACGRELAY_CONF:-/etc/acgarage-relay/relay.conf}
IPT=${ACGRELAY_IPTABLES:-iptables}
SHOW_ENDPOINT=0
for arg in "$@"; do
    case $arg in
        --show-endpoint) SHOW_ENDPOINT=1 ;;
        -h|--help) sed -n '2,9p' "$0"; exit 0 ;;
        *) echo "unknown option: $arg" >&2; exit 2 ;;
    esac
done

FAILS=0 WARNS=0
ok()   { printf '  [ OK ] %s\n' "$*"; }
bad()  { printf '  [FAIL] %s\n' "$*"; FAILS=$((FAILS + 1)); }
warn() { printf '  [WARN] %s\n' "$*"; WARNS=$((WARNS + 1)); }
hdr()  { printf '\n== %s ==\n' "$*"; }
# HTTP ports beyond one per game port that follow another HTTP port have no /INFO:
# extra_ports "9600" "8081,8082" -> "8082"
extra_ports() {
    local p out=" "
    (( $(tr ',' '\n' <<<"$2" | wc -l) > $(tr ',' '\n' <<<"$1" | wc -l) )) || return 0
    for p in $(tr ',' '\n' <<<"$2" | sort -n); do
        if [[ ",$2," == *",$((p - 1)),"* && $out != *" $((p - 1)) "* ]]; then out+="$p "; fi
    done
    out=${out# }
    printf '%s' "${out% }"
}

human() {  # bytes -> human readable
    awk -v b="$1" 'BEGIN { split("B KiB MiB GiB TiB", u, " "); i = 1; while (b >= 1024 && i < 5) { b /= 1024; i++ } printf (i == 1 ? "%d %s" : "%.1f %s"), b, u[i] }'
}

json_str() {  # json_str KEY < json  -> first string value of KEY (good enough for /INFO)
    grep -oE "\"$1\": *\"[^\"]*\"" | head -n1 | sed -E 's/.*: *"(.*)"$/\1/'
}

mask_endpoint() {  # 203.0.113.45:51234 -> 203.0.x.x:51234
    if (( SHOW_ENDPOINT )); then printf '%s' "$1"; return; fi
    sed -E 's/^([0-9]+\.[0-9]+)\.[0-9]+\.[0-9]+/\1.x.x/; s/^\[([0-9a-fA-F]+:[0-9a-fA-F]+):[^]]*\]/[\1:...]/' <<<"$1"
}

if [[ ! -r $CONF ]]; then
    echo "cannot read $CONF - run setup-relay.sh first (and run this as root)" >&2
    exit 1
fi
# shellcheck source=/dev/null
. "$CONF"
WG_IF=${WG_IF:-wg0}
HOME_IP=$SUBNET.2
PUB_IF=${ACGRELAY_PUB_IF:-${PUB_IF:-}}
if [[ -z $PUB_IF ]]; then
    PUB_IF=$(ip -4 route show default 2>/dev/null | awk '{for (i = 1; i < NF; i++) if ($i == "dev") { print $(i + 1); exit }}')
fi

echo "acgarage relay: mode=$MODE game=$GAME_PORTS http=$HTTP_PORTS tunnel=$WG_IF home=$HOME_IP public-if=${PUB_IF:-?} endpoint=${ENDPOINT:-?}:$WG_PORT"

# ------------------------------------------------------------------ WireGuard
hdr "WireGuard"
if command -v systemctl >/dev/null 2>&1; then
    if systemctl is-active --quiet "wg-quick@$WG_IF"; then
        ok "wg-quick@$WG_IF is active"
    else
        bad "wg-quick@$WG_IF is not active (sudo systemctl status wg-quick@$WG_IF)"
    fi
    if systemctl is-enabled --quiet "wg-quick@$WG_IF" 2>/dev/null; then
        ok "wg-quick@$WG_IF starts at boot"
    else
        warn "wg-quick@$WG_IF is not enabled at boot (sudo systemctl enable wg-quick@$WG_IF)"
    fi
fi
if hs=$(wg show "$WG_IF" latest-handshakes 2>/dev/null); then
    now=$(date +%s)
    while read -r peer ts; do
        [[ -n $peer ]] || continue
        if [[ $ts == 0 ]]; then
            bad "no handshake with the home PC yet (is the tunnel running on the PC? UDP $WG_PORT open in the OCI Security List?)"
        else
            age=$((now - ts))
            if (( age <= 180 )); then
                ok "last handshake ${age}s ago"
            else
                bad "last handshake ${age}s ago (> 3 min: the home PC is offline or cannot reach UDP $WG_PORT)"
            fi
        fi
    done <<<"$hs"
    while read -r peer rx tx; do
        [[ -n $peer ]] || continue
        ok "transfer: received $(human "$rx"), sent $(human "$tx")"
    done < <(wg show "$WG_IF" transfer 2>/dev/null)
    while read -r peer ep; do
        [[ -n $peer ]] || continue
        if [[ $ep == "(none)" ]]; then
            warn "home PC endpoint: unknown (never connected)"
        else
            ok "home PC endpoint: $(mask_endpoint "$ep")"
        fi
    done < <(wg show "$WG_IF" endpoints 2>/dev/null)
else
    bad "'wg show $WG_IF' failed: the tunnel interface does not exist"
fi

# -------------------------------------------------------------- forwarding/NAT
hdr "Forwarding and NAT rules"
if [[ $(cat /proc/sys/net/ipv4/ip_forward 2>/dev/null) == 1 ]]; then
    ok "net.ipv4.ip_forward = 1"
else
    bad "net.ipv4.ip_forward is off (sudo sysctl --system)"
fi
if [[ -n $PUB_IF ]]; then
    ok "public interface: $PUB_IF"
else
    bad "public interface not found (no IPv4 default route)"
fi
for spec in "filter INPUT ACGRELAY-INPUT" "filter FORWARD ACGRELAY-FORWARD" "mangle FORWARD ACGRELAY-MSS" \
            "nat PREROUTING ACGRELAY-PREROUTING" "nat POSTROUTING ACGRELAY-POSTROUTING"; do
    read -r table builtin chain <<<"$spec"
    if "$IPT" -w -t "$table" -C "$builtin" -j "$chain" 2>/dev/null; then
        pos=$("$IPT" -w -t "$table" -L "$builtin" -n --line-numbers 2>/dev/null | awk -v c="$chain" '$2 == c { print $1; exit }')
        if [[ $pos == 1 ]]; then
            ok "$table/$builtin jumps to $chain first"
        else
            warn "$table/$builtin jumps to $chain at position $pos; a REJECT/DROP rule above it would block the relay"
        fi
    else
        bad "$table/$builtin has no jump to $chain (sudo systemctl restart wg-quick@$WG_IF)"
    fi
done
for spec in "nat ACGRELAY-PREROUTING" "nat ACGRELAY-POSTROUTING" "filter ACGRELAY-FORWARD" "filter ACGRELAY-INPUT"; do
    read -r table chain <<<"$spec"
    echo "  -- $table/$chain (packet counters since the tunnel came up)"
    "$IPT" -w -t "$table" -L "$chain" -v -n -x 2>/dev/null | sed '1d; s/^/     /' || echo "     (missing)"
done

# --------------------------------------------------------------- reachability
hdr "Home PC as seen from the VPS (through the tunnel)"
if ping -c 1 -W 2 "$HOME_IP" >/dev/null 2>&1; then
    ok "ping $HOME_IP"
else
    warn "ping $HOME_IP gets no answer (Windows blocks ping by default, so this alone is fine)"
fi
for p in ${GAME_PORTS//,/ }; do
    if timeout 4 bash -c "exec 3<>/dev/tcp/$HOME_IP/$p" 2>/dev/null; then
        ok "TCP $HOME_IP:$p accepts connections (game port; UDP cannot be tested this way)"
    else
        bad "TCP $HOME_IP:$p does not answer (server not running, wrong TCP_PORT, or Windows Firewall)"
    fi
done
EXTRA_PORTS=$(extra_ports "$GAME_PORTS" "$HTTP_PORTS")
for p in ${HTTP_PORTS//,/ }; do
    if [[ " $EXTRA_PORTS " == *" $p "* ]]; then
        if timeout 4 bash -c "exec 3<>/dev/tcp/$HOME_IP/$p" 2>/dev/null; then
            ok "TCP $HOME_IP:$p accepts connections (extra port)"
        else
            warn "TCP $HOME_IP:$p does not answer (extra port)"
        fi
        continue
    fi
    url="http://$HOME_IP:$p/INFO"
    if body=$(curl -fsS -m 6 "$url" 2>/dev/null); then
        name=$(json_str name <<<"$body")
        clients=$(grep -oE '"clients": *[0-9]+' <<<"$body" | head -n1 | grep -oE '[0-9]+$')
        info_ip=$(json_str ip <<<"$body")
        ok "GET $url -> name='${name:-?}' clients=${clients:-?}"
        if [[ -n $ENDPOINT && $ENDPOINT =~ ^[0-9.]+$ ]]; then
            if [[ $info_ip == "$ENDPOINT" ]]; then
                ok "/INFO publishes ip=$info_ip (this VPS)"
            elif [[ -z $info_ip ]]; then
                warn "/INFO has an empty ip field (the server could not reach ip-api.com at startup)"
            else
                bad "/INFO publishes ip=$(mask_endpoint "$info_ip"), not this VPS ($ENDPOINT): the home IP may be leaking. Restart the server while the tunnel is up."
            fi
        fi
    else
        bad "GET $url failed (server not running, wrong HTTP_PORT, or Windows Firewall)"
    fi
done

hdr "Summary"
echo "  $FAILS failed, $WARNS warnings"
echo "  From outside, also try: curl http://${ENDPOINT:-<VPS_PUBLIC_IP>}:${HTTP_PORTS%%,*}/INFO"
(( FAILS == 0 ))
