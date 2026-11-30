#!/usr/bin/env bash
# setup-relay.sh - turn an Ubuntu VPS (e.g. an Oracle Cloud Always Free VM) into a
# WireGuard relay for an AssettoServer that runs on a home PC behind NAT, so the
# home router never needs an open port.
#
#   players --> VPS public IP : game/HTTP ports --(WireGuard)--> home PC 10.96.0.2
#
# Run as root (sudo). Safe to re-run: keys are generated once and kept, and the
# settings of the previous run are reused unless you pass new options.
#
# Part of deploy/relay of the ACGarage fork of AssettoServer (AGPL-3.0-or-later).
set -euo pipefail

PROG=${0##*/}
SCRIPT_DIR=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)

# Fixed facts (see README.md)
readonly DEFAULT_LOBBY_IP=93.57.10.21   # Kunos lobby, hardcoded in AssettoServer/Server/KunosLobbyRegistration.cs
readonly DEFAULT_GEOIP_IP=208.95.112.1  # ip-api.com (A record), queried by AssettoServer at startup; its answer is published in /INFO
readonly ENDPOINT_PLACEHOLDER='<VPS_PUBLIC_IP>'
readonly MARKER='# Managed by acgarage-relay setup-relay.sh'

usage() {
    cat <<EOF
Usage: sudo $PROG [options]

Sets up WireGuard + port forwarding (DNAT) on this VPS and writes the WireGuard
config for the home Windows PC (home-peer.conf).

Options (defaults in brackets; on a re-run the previous values are the defaults):
  --game-ports LIST   game ports, TCP+UDP, comma separated            [9600]
                      (AssettoServer TCP_PORT = UDP_PORT = this value)
  --http-ports LIST   HTTP ports, TCP, comma separated                 [8081]
                      (AssettoServer HTTP_PORT; Content Manager reads it)
  --mode full|snat    full: keep real player IPs, all IPv4 traffic of  [full]
                            the home PC goes through this VPS
                      snat: players all appear as 10.96.0.1, only the
                            lobby/GeoIP traffic of the PC uses the VPS
  --subnet A.B.C      tunnel /24: VPS = A.B.C.1, home = A.B.C.2        [10.96.0]
  --mtu N             WireGuard MTU (1380 suits MAP-E/DS-Lite)          [1380]
  --wg-port N         WireGuard UDP listen port                        [51820]
  --endpoint HOST     public IP (or DNS name) of this VPS, written into
                      home-peer.conf  [auto-detected with https://api.ipify.org]
  --public-if IFACE   internet-facing interface [auto: default route at tunnel start]
  --client-dir DIR    where to write home-peer.conf
                      [~\$SUDO_USER/acgarage-relay, else /root/acgarage-relay]
  --rotate-home-key   issue a new key pair for the home PC (you must reinstall
                      the tunnel on the PC with the new home-peer.conf)
  --lobby-ip IP       Kunos lobby IP (advanced)                        [$DEFAULT_LOBBY_IP]
  --geoip-ip IP       ip-api.com IP, routed via the VPS in snat mode    [$DEFAULT_GEOIP_IP]
  --uninstall         stop the relay and delete everything this script created
                      (keys included); packages stay installed
  --dry-run           do not change the system: write every file under
                      --root and print the commands instead of running them
  --root DIR          (with --dry-run) directory that stands in for /
  -h, --help          show this help
EOF
}

die()  { printf '%s: error: %s\n' "$PROG" "$*" >&2; exit 1; }
warn() { printf '%s: warning: %s\n' "$PROG" "$*" >&2; }
info() { printf '%s\n' "$*"; }
have() { command -v "$1" >/dev/null 2>&1; }

# ---------------------------------------------------------------- validation

# normalize_ports "9600, 9601" -> "9600,9601"; dies on bad input
normalize_ports() {
    local name=$1 raw=$2 p out="" seen=","
    raw=${raw//[[:space:]]/}
    [[ $raw =~ ^[0-9]+(,[0-9]+)*$ ]] || die "$name: expected a comma separated list of ports, got '$2'"
    IFS=, read -ra _ports <<<"$raw"
    for p in "${_ports[@]}"; do
        p=$((10#$p))
        (( p >= 1 && p <= 65535 )) || die "$name: port $p is out of range 1-65535"
        [[ $seen == *",$p,"* ]] && die "$name: port $p is listed twice"
        seen+="$p,"
        out+="${out:+,}$p"
    done
    printf '%s' "$out"
}

valid_ipv4() {
    local ip=$1 o
    [[ $ip =~ ^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}$ ]] || return 1
    IFS=. read -ra _oct <<<"$ip"
    for o in "${_oct[@]}"; do (( 10#$o <= 255 )) || return 1; done
}

validate_settings() {
    local p
    GAME_PORTS=$(normalize_ports --game-ports "$GAME_PORTS")
    HTTP_PORTS=$(normalize_ports --http-ports "$HTTP_PORTS")
    case $MODE in full|snat) ;; *) die "--mode must be 'full' or 'snat', got '$MODE'" ;; esac
    valid_ipv4 "$SUBNET.0" || die "--subnet must look like 10.96.0 (first three octets of a /24), got '$SUBNET'"
    case $SUBNET in
        10.*|192.168.*|172.1[6-9].*|172.2[0-9].*|172.3[01].*) ;;
        *) warn "--subnet $SUBNET is not a private range; use 10.x.y / 172.16-31.x / 192.168.x" ;;
    esac
    if ! [[ $MTU =~ ^[0-9]{4}$ ]] || (( MTU < 1280 || MTU > 1420 )); then
        die "--mtu must be 1280-1420, got '$MTU'"
    fi
    if ! [[ $WG_PORT =~ ^[0-9]{1,5}$ ]] || (( WG_PORT < 1 || WG_PORT > 65535 )); then
        die "--wg-port must be 1-65535, got '$WG_PORT'"
    fi
    valid_ipv4 "$LOBBY_IP" || die "--lobby-ip: not an IPv4 address: '$LOBBY_IP'"
    valid_ipv4 "$GEOIP_IP" || die "--geoip-ip: not an IPv4 address: '$GEOIP_IP'"
    if [[ -n $ENDPOINT ]]; then
        [[ $ENDPOINT =~ ^[A-Za-z0-9.-]+$ ]] || die "--endpoint must be an IPv4 address or a DNS name, got '$ENDPOINT'"
    fi
    if [[ -n $PUB_IF ]]; then
        [[ $PUB_IF =~ ^[A-Za-z0-9_.@-]{1,15}$ ]] || die "--public-if: bad interface name '$PUB_IF'"
        [[ $PUB_IF != "$WG_IF" ]] || die "--public-if cannot be the tunnel interface $WG_IF"
    fi
    for p in ${GAME_PORTS//,/ } ${HTTP_PORTS//,/ }; do
        (( p != 22 )) || die "port 22 is SSH; forwarding it to the home PC would lock you out of the VPS"
    done
    for p in ${GAME_PORTS//,/ }; do
        [[ ",$HTTP_PORTS," != *",$p,"* ]] || die "port $p is both a game port and an HTTP port (both use TCP)"
        (( p != WG_PORT )) || die "game port $p is also the WireGuard port (both use UDP)"
    done
    local ng nh
    ng=$(tr ',' '\n' <<<"$GAME_PORTS" | wc -l)
    nh=$(tr ',' '\n' <<<"$HTTP_PORTS" | wc -l)
    (( ng == nh )) || warn "$ng game port(s) but $nh HTTP port(s); every AssettoServer instance needs one of each"
}

# ------------------------------------------------------------- file helpers

CHANGED=0

# write_file PATH MODE  (content on stdin); PATH is the real path, ROOT is prepended
write_file() {
    local path=$ROOT$1 mode=$2 tmp
    mkdir -p "$(dirname "$path")"
    tmp=$(mktemp "$path.tmp.XXXXXX")
    cat >"$tmp"
    chmod "$mode" "$tmp"
    if [[ -f $path ]] && cmp -s "$tmp" "$path"; then
        rm -f "$tmp"
        chmod "$mode" "$path"
        return 0
    fi
    mv -f "$tmp" "$path"
    CHANGED=1
    info "wrote $1"
}

run() {
    if (( DRY_RUN )); then
        printf '[dry-run] %s\n' "$*"
    else
        "$@"
    fi
}

# --------------------------------------------------------------------- keys

FAKE_KEYS=0
genkey() {
    if (( FAKE_KEYS )); then
        head -c 32 /dev/urandom | base64
    else
        wg genkey
    fi
}
pubkey() {  # pubkey PRIVATE_KEY
    if (( FAKE_KEYS )); then
        # dry-run stand-in only: deterministic, NOT a real Curve25519 public key
        local hex esc="" i
        hex=$(printf '%s' "$1" | sha256sum | cut -c1-64)
        for (( i = 0; i < 64; i += 2 )); do esc+="\\x${hex:i:2}"; done
        printf '%b' "$esc" | base64
    else
        printf '%s\n' "$1" | wg pubkey
    fi
}
valid_key() { [[ $1 =~ ^[A-Za-z0-9+/]{42}[AEIMQUYcgkosw048]=$ ]]; }

# ------------------------------------------------------------ previous run

load_previous() {  # safe KEY=VALUE reader (never sourced)
    local f=$1 key val
    [[ -f $f ]] || return 0
    while IFS='=' read -r key val; do
        [[ $key =~ ^[A-Z_]+$ ]] || continue
        case $key in
            MODE)        PREV_MODE=$val ;;
            GAME_PORTS)  PREV_GAME_PORTS=$val ;;
            HTTP_PORTS)  PREV_HTTP_PORTS=$val ;;
            SUBNET)      PREV_SUBNET=$val ;;
            MTU)         PREV_MTU=$val ;;
            WG_PORT)     PREV_WG_PORT=$val ;;
            ENDPOINT)    PREV_ENDPOINT=$val ;;
            PUB_IF)      PREV_PUB_IF=$val ;;
            CLIENT_DIR)  PREV_CLIENT_DIR=$val ;;
            LOBBY_IP)    PREV_LOBBY_IP=$val ;;
            GEOIP_IP)    PREV_GEOIP_IP=$val ;;
        esac
    done <"$f"
    HAVE_PREVIOUS=1
}

detect_pub_if() {
    ip -4 route show default 2>/dev/null \
        | awk '{for (i = 1; i < NF; i++) if ($i == "dev") { print $(i + 1); exit }}'
}

detect_endpoint() {
    local ip
    have curl || return 1
    ip=$(curl -4 -fsS -m 8 https://api.ipify.org 2>/dev/null) || return 1
    valid_ipv4 "$ip" || return 1
    printf '%s' "$ip"
}

# -------------------------------------------------------- generated content

render_relay_conf() {
    cat <<EOF
$MARKER - rerun setup-relay.sh instead of editing.
# Read by $RULES_SCRIPT and relay-status.sh. Plain KEY=VALUE, no spaces.
MODE=$MODE
GAME_PORTS=$GAME_PORTS
HTTP_PORTS=$HTTP_PORTS
SUBNET=$SUBNET
MTU=$MTU
WG_PORT=$WG_PORT
WG_IF=$WG_IF
ENDPOINT=$ENDPOINT
PUB_IF=$PUB_IF
CLIENT_DIR=$CLIENT_DIR
LOBBY_IP=$LOBBY_IP
GEOIP_IP=$GEOIP_IP
EOF
}

render_wg_conf() {
    cat <<EOF
$MARKER - rerun setup-relay.sh instead of editing.
# mode=$MODE game-ports=$GAME_PORTS (tcp+udp) http-ports=$HTTP_PORTS (tcp)
[Interface]
Address = $SUBNET.1/24
ListenPort = $WG_PORT
MTU = $MTU
PrivateKey = $SERVER_PRIV
# Port forwarding / NAT rules live in dedicated ACGRELAY-* iptables chains,
# added when the tunnel comes up and removed when it goes down.
PostUp = $RULES_SCRIPT up %i
PostDown = $RULES_SCRIPT down %i

[Peer]
# home PC
PublicKey = $HOME_PUB
AllowedIPs = $SUBNET.2/32
EOF
}

client_allowed_ips() {
    if [[ $MODE == full ]]; then
        # Two /1 routes instead of 0.0.0.0/0: LAN routes stay more specific and
        # WireGuard for Windows does not enable its kill-switch firewall.
        printf '0.0.0.0/1, 128.0.0.0/1'
    else
        printf '%s.0/24, %s/32, %s/32' "$SUBNET" "$LOBBY_IP" "$GEOIP_IP"
    fi
}

render_client_conf() {  # render_client_conf HOME_PRIVATE_KEY
    local endpoint=${ENDPOINT:-$ENDPOINT_PLACEHOLDER}
    cat <<EOF
# ACGarage relay - WireGuard config for the HOME Windows PC.
# THIS FILE CONTAINS THE HOME PRIVATE KEY. Move it to the PC over a secure
# channel (scp), install it with Install-RelayClient.ps1, then delete every
# other copy (on the VPS: shred -u $CLIENT_CONF).
# acgarage-relay: mode=$MODE game-ports=$GAME_PORTS http-ports=$HTTP_PORTS vps-tunnel-ip=$SUBNET.1 lobby-ip=$LOBBY_IP geoip-ip=$GEOIP_IP
[Interface]
PrivateKey = $1
Address = $SUBNET.2/24
MTU = $MTU
# No DNS line on purpose: the PC keeps using its normal DNS server.

[Peer]
# the VPS relay
PublicKey = $SERVER_PUB
Endpoint = $endpoint:$WG_PORT
AllowedIPs = $(client_allowed_ips)
PersistentKeepalive = 25
EOF
}

# The rules script is static; it reads relay.conf when the tunnel comes up.
render_rules_script() {
    cat <<'RULES'
#!/usr/bin/env bash
# relay-rules.sh - installed by setup-relay.sh (acgarage-relay). Called by wg-quick:
#   PostUp   = /etc/acgarage-relay/relay-rules.sh up %i
#   PostDown = /etc/acgarage-relay/relay-rules.sh down %i
# Manual use:  relay-rules.sh print [wg0]   shows the iptables commands of "up".
# Every rule lives in a dedicated ACGRELAY-* chain that is jumped to from the top of
# the built-in chain (so it runs before Oracle's REJECT rules), which makes "up"
# idempotent and lets "down" remove exactly what "up" added.
set -euo pipefail

ACTION=${1:-}
WG_IF=${2:-wg0}
CONF=${ACGRELAY_CONF:-/etc/acgarage-relay/relay.conf}
IPT=${ACGRELAY_IPTABLES:-iptables}

CHAINS=(
    "filter INPUT ACGRELAY-INPUT"
    "filter FORWARD ACGRELAY-FORWARD"
    "mangle FORWARD ACGRELAY-MSS"
    "nat PREROUTING ACGRELAY-PREROUTING"
    "nat POSTROUTING ACGRELAY-POSTROUTING"
)

ipt() { "$IPT" -w "$@"; }
log() { printf 'acgarage-relay: %s\n' "$*" >&2; }

load_conf() {
    [[ -r $CONF ]] || { log "cannot read $CONF"; exit 1; }
    # shellcheck source=/dev/null
    . "$CONF"
    : "${MODE:?}" "${GAME_PORTS:?}" "${HTTP_PORTS:?}" "${SUBNET:?}" "${WG_PORT:?}"
    HOME_IP=$SUBNET.2
    VPS_IP=$SUBNET.1
    NET=$SUBNET.0/24
    PUB_IF=${ACGRELAY_PUB_IF:-${PUB_IF:-}}
    if [[ -z $PUB_IF ]]; then
        PUB_IF=$(ip -4 route show default 2>/dev/null \
            | awk '{for (i = 1; i < NF; i++) if ($i == "dev") { print $(i + 1); exit }}')
    fi
    [[ -n $PUB_IF ]] || { log "cannot detect the public interface (no IPv4 default route); set PUB_IF in $CONF"; exit 1; }
}

build_rules() {
    local p
    RULES=(
        # WireGuard from the home PC, and ping from the home PC to the VPS tunnel IP
        "-t filter -A ACGRELAY-INPUT -p udp --dport $WG_PORT -j ACCEPT"
        "-t filter -A ACGRELAY-INPUT -i $WG_IF -p icmp -j ACCEPT"
        # home PC -> internet (lobby registration, and everything else in full mode)
        "-t filter -A ACGRELAY-FORWARD -i $WG_IF -o $PUB_IF -j ACCEPT"
        # internet -> home PC: replies, and new connections that were DNATed below
        "-t filter -A ACGRELAY-FORWARD -i $PUB_IF -o $WG_IF -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT"
        "-t filter -A ACGRELAY-FORWARD -i $PUB_IF -o $WG_IF -d $HOME_IP -m conntrack --ctstate DNAT -j ACCEPT"
        # TCP through the tunnel: clamp MSS to the tunnel MTU
        "-t mangle -A ACGRELAY-MSS -o $WG_IF -p tcp --tcp-flags SYN,RST SYN -j TCPMSS --clamp-mss-to-pmtu"
    )
    for p in ${GAME_PORTS//,/ }; do
        RULES+=("-t nat -A ACGRELAY-PREROUTING -i $PUB_IF -p tcp --dport $p -j DNAT --to-destination $HOME_IP")
        RULES+=("-t nat -A ACGRELAY-PREROUTING -i $PUB_IF -p udp --dport $p -j DNAT --to-destination $HOME_IP")
    done
    for p in ${HTTP_PORTS//,/ }; do
        RULES+=("-t nat -A ACGRELAY-PREROUTING -i $PUB_IF -p tcp --dport $p -j DNAT --to-destination $HOME_IP")
    done
    # Connections the home PC opens (source = tunnel subnet) leave with the VPS address.
    # NAT rules only see the first packet of a connection, so replies to DNATed
    # player connections are un-DNATed by conntrack and never hit this rule.
    RULES+=("-t nat -A ACGRELAY-POSTROUTING -s $NET -o $PUB_IF -j MASQUERADE")
    if [[ $MODE == snat ]]; then
        # snat mode: forwarded player connections appear to come from the VPS tunnel IP,
        # so the home PC can answer them without routing everything through the VPS.
        RULES+=("-t nat -A ACGRELAY-POSTROUTING -o $WG_IF -d $HOME_IP -m conntrack --ctstate DNAT -j SNAT --to-source $VPS_IP")
    fi
}

do_print() {
    local spec table builtin chain rule
    load_conf
    build_rules
    for spec in "${CHAINS[@]}"; do
        read -r table builtin chain <<<"$spec"
        printf '%s -t %s -N %s\n' "$IPT" "$table" "$chain"
    done
    for rule in "${RULES[@]}"; do printf '%s %s\n' "$IPT" "$rule"; done
    for spec in "${CHAINS[@]}"; do
        read -r table builtin chain <<<"$spec"
        printf '%s -t %s -I %s 1 -j %s\n' "$IPT" "$table" "$builtin" "$chain"
    done
}

do_up() {
    local spec table builtin chain rule
    local -a args
    load_conf
    build_rules
    if [[ ${ACGRELAY_NO_SYSCTL:-0} != 1 ]]; then
        sysctl -qw net.ipv4.ip_forward=1 || log "could not enable net.ipv4.ip_forward"
    fi
    for spec in "${CHAINS[@]}"; do
        read -r table builtin chain <<<"$spec"
        ipt -t "$table" -N "$chain" 2>/dev/null || true
        ipt -t "$table" -F "$chain"
    done
    for rule in "${RULES[@]}"; do
        read -ra args <<<"$rule"
        if ! ipt "${args[@]}"; then
            if [[ $rule == *TCPMSS* ]]; then
                log "warning: MSS clamping not available, continuing without it"
            else
                log "failed: $IPT $rule"
                exit 1
            fi
        fi
    done
    for spec in "${CHAINS[@]}"; do
        read -r table builtin chain <<<"$spec"
        ipt -t "$table" -C "$builtin" -j "$chain" 2>/dev/null || ipt -t "$table" -I "$builtin" 1 -j "$chain"
    done
    log "rules up: mode=$MODE public-if=$PUB_IF game=$GAME_PORTS http=$HTTP_PORTS -> $HOME_IP"
}

do_down() {
    local spec table builtin chain
    for spec in "${CHAINS[@]}"; do
        read -r table builtin chain <<<"$spec"
        while ipt -t "$table" -D "$builtin" -j "$chain" 2>/dev/null; do :; done
        ipt -t "$table" -F "$chain" 2>/dev/null || true
        ipt -t "$table" -X "$chain" 2>/dev/null || true
    done
    log "rules down"
}

case $ACTION in
    up) do_up ;;
    down) do_down ;;
    print) do_print ;;
    *) echo "usage: $0 up|down|print [wg-interface]" >&2; exit 2 ;;
esac
RULES
}

# ----------------------------------------------------------------- uninstall

uninstall_relay() {
    local f
    info "Removing the acgarage relay."
    # Only stop the tunnel when it is ours: the VPS may run an unrelated wg0
    if [[ -f $ROOT$WG_CONF ]] && grep -qF "$MARKER" "$ROOT$WG_CONF"; then
        if (( DRY_RUN )) || systemctl cat wg-quick@"$WG_IF" >/dev/null 2>&1; then
            run systemctl disable --now wg-quick@"$WG_IF" || true
        fi
        if (( ! DRY_RUN )) && ip link show "$WG_IF" >/dev/null 2>&1; then
            wg-quick down "$WG_IF" || true
        fi
    elif [[ -f $ROOT$WG_CONF ]]; then
        warn "$WG_CONF was not created by this script; wg-quick@$WG_IF is left running"
    fi
    if [[ -x $ROOT$RULES_SCRIPT ]]; then
        if (( DRY_RUN )); then
            run "$RULES_SCRIPT" down "$WG_IF"
        else
            "$RULES_SCRIPT" down "$WG_IF" || true   # in case the tunnel was already down
        fi
    fi
    if [[ -f $ROOT$WG_CONF ]]; then
        if grep -qF "$MARKER" "$ROOT$WG_CONF"; then
            rm -f "$ROOT$WG_CONF"
            info "deleted $WG_CONF"
        else
            warn "$WG_CONF was not created by this script; left alone"
        fi
    fi
    for f in "$SYSCTL_CONF" "$STATUS_CMD" "${PREV_CLIENT_DIR:-/nonexistent}/home-peer.conf"; do
        if [[ -e $ROOT$f ]]; then rm -f "$ROOT$f"; info "deleted $f"; fi
    done
    if [[ -n $PREV_CLIENT_DIR && -d $ROOT$PREV_CLIENT_DIR ]]; then
        rmdir "$ROOT$PREV_CLIENT_DIR" 2>/dev/null || true
    fi
    # ROOT is empty on a real run, so guard CONF_DIR (never empty: the path below is never /)
    if [[ -d $ROOT$CONF_DIR ]]; then
        rm -rf -- "$ROOT${CONF_DIR:?}"
        info "deleted $CONF_DIR (including the keys)"
    fi
    cat <<EOF

Done. Still to do by hand:
 - Oracle Cloud console: delete the ingress rules you added for the relay
   (UDP ${PREV_WG_PORT:-51820}, TCP+UDP ${PREV_GAME_PORTS:-9600}, TCP ${PREV_HTTP_PORTS:-8081}).
 - IP forwarding stays on until the next reboot.
 - Packages stay installed (sudo apt-get remove wireguard-tools if you want).
 - On the PC: .\Install-RelayClient.ps1 -Uninstall
EOF
}

# ---------------------------------------------------------------------- main

main() {
    local cli_game="" cli_http="" cli_mode="" cli_subnet="" cli_mtu="" cli_wgport=""
    local cli_endpoint="" cli_pubif="" cli_clientdir="" cli_lobby="" cli_geoip=""
    ROTATE_HOME_KEY=0 DRY_RUN=0 ROOT="" UNINSTALL=0
    WG_IF=wg0

    while (( $# )); do
        case $1 in
            --game-ports) cli_game=${2:?--game-ports needs a value}; shift ;;
            --http-ports) cli_http=${2:?--http-ports needs a value}; shift ;;
            --mode)       cli_mode=${2:?--mode needs a value}; shift ;;
            --subnet)     cli_subnet=${2:?--subnet needs a value}; shift ;;
            --mtu)        cli_mtu=${2:?--mtu needs a value}; shift ;;
            --wg-port)    cli_wgport=${2:?--wg-port needs a value}; shift ;;
            --endpoint)   cli_endpoint=${2:?--endpoint needs a value}; shift ;;
            --public-if)  cli_pubif=${2:?--public-if needs a value}; shift ;;
            --client-dir) cli_clientdir=${2:?--client-dir needs a value}; shift ;;
            --lobby-ip)   cli_lobby=${2:?--lobby-ip needs a value}; shift ;;
            --geoip-ip)   cli_geoip=${2:?--geoip-ip needs a value}; shift ;;
            --rotate-home-key) ROTATE_HOME_KEY=1 ;;
            --uninstall)  UNINSTALL=1 ;;
            --dry-run)    DRY_RUN=1 ;;
            --root)       ROOT=${2:?--root needs a value}; shift ;;
            -h|--help)    usage; exit 0 ;;
            *) usage >&2; die "unknown option: $1" ;;
        esac
        shift
    done

    if (( DRY_RUN )); then
        [[ -n $ROOT ]] || die "--dry-run needs --root DIR (files are written there instead of /)"
        [[ $ROOT == /* ]] || die "--root must be an absolute path"
        [[ $ROOT != / ]] || die "--root / is not a dry run"
        ROOT=${ROOT%/}
        mkdir -p "$ROOT"
        info "DRY RUN: files go under $ROOT, commands are only printed."
    else
        [[ -z $ROOT ]] || die "--root only works together with --dry-run"
        (( EUID == 0 )) || die "run as root (sudo)"
        if [[ -r /etc/os-release ]] && ! grep -q '^ID=ubuntu' /etc/os-release; then
            warn "this script targets Ubuntu 22.04/24.04; continuing anyway"
        fi
    fi

    readonly CONF_DIR=/etc/acgarage-relay
    readonly RELAY_CONF=$CONF_DIR/relay.conf
    readonly RULES_SCRIPT=$CONF_DIR/relay-rules.sh
    readonly KEY_DIR=$CONF_DIR/keys
    readonly WG_CONF=/etc/wireguard/$WG_IF.conf
    readonly SYSCTL_CONF=/etc/sysctl.d/99-acgarage-relay.conf
    readonly STATUS_CMD=/usr/local/sbin/acgarage-relay-status

    # previous settings are the defaults, then the built-in defaults, then the CLI wins
    HAVE_PREVIOUS=0
    PREV_MODE="" PREV_GAME_PORTS="" PREV_HTTP_PORTS="" PREV_SUBNET="" PREV_MTU="" PREV_WG_PORT=""
    PREV_ENDPOINT="" PREV_PUB_IF="" PREV_CLIENT_DIR="" PREV_LOBBY_IP="" PREV_GEOIP_IP=""
    load_previous "$ROOT$RELAY_CONF"
    if (( UNINSTALL )); then
        uninstall_relay
        return 0
    fi
    if (( HAVE_PREVIOUS )); then
        info "Found $RELAY_CONF from a previous run; its values are the defaults."
    fi

    MODE=${cli_mode:-${PREV_MODE:-full}}
    GAME_PORTS=${cli_game:-${PREV_GAME_PORTS:-9600}}
    HTTP_PORTS=${cli_http:-${PREV_HTTP_PORTS:-8081}}
    SUBNET=${cli_subnet:-${PREV_SUBNET:-10.96.0}}
    MTU=${cli_mtu:-${PREV_MTU:-1380}}
    WG_PORT=${cli_wgport:-${PREV_WG_PORT:-51820}}
    ENDPOINT=${cli_endpoint:-$PREV_ENDPOINT}
    PUB_IF=${cli_pubif:-$PREV_PUB_IF}
    LOBBY_IP=${cli_lobby:-${PREV_LOBBY_IP:-$DEFAULT_LOBBY_IP}}
    GEOIP_IP=${cli_geoip:-${PREV_GEOIP_IP:-$DEFAULT_GEOIP_IP}}
    validate_settings

    # where home-peer.conf goes: a dir the SSH login user can scp from
    local sudo_home=""
    if [[ -n ${SUDO_USER:-} && ${SUDO_USER} != root ]]; then
        sudo_home=$(getent passwd "$SUDO_USER" | cut -d: -f6 || true)
    fi
    if [[ -n $cli_clientdir ]]; then
        CLIENT_DIR=$cli_clientdir
    elif [[ -n $PREV_CLIENT_DIR ]]; then
        CLIENT_DIR=$PREV_CLIENT_DIR
    elif [[ -n $sudo_home ]]; then
        CLIENT_DIR=$sudo_home/acgarage-relay
    else
        CLIENT_DIR=/root/acgarage-relay
    fi
    [[ $CLIENT_DIR == /* && $CLIENT_DIR =~ ^[A-Za-z0-9_./-]+$ ]] || die "--client-dir must be an absolute path without spaces"
    CLIENT_CONF=$CLIENT_DIR/home-peer.conf

    # an existing wg0.conf that we did not write is never overwritten
    if [[ -f $ROOT$WG_CONF ]] && ! grep -qF "$MARKER" "$ROOT$WG_CONF"; then
        die "$WG_CONF exists and was not created by this script. Move it away first (it is someone else's WireGuard setup)."
    fi

    # --- packages
    local -a missing=()
    { have wg && have wg-quick; } || missing+=(wireguard-tools)
    have iptables || missing+=(iptables)
    have ip || missing+=(iproute2)
    if (( ${#missing[@]} )); then
        info "Installing: ${missing[*]}"
        run apt-get update
        run env DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends "${missing[@]}"
    fi
    if ! have wg; then
        if (( DRY_RUN )); then
            FAKE_KEYS=1
            warn "'wg' not found: dry run uses random stand-in keys"
        else
            die "'wg' is still missing after installing wireguard-tools"
        fi
    fi
    if [[ ${ACGRELAY_FAKE_KEYS:-0} == 1 ]] && (( DRY_RUN )); then
        FAKE_KEYS=1   # test hook: exercise the stand-in key code path
    fi

    # --- endpoint (public address of this VPS as seen from the home PC)
    if [[ -z $ENDPOINT ]]; then
        if (( DRY_RUN )); then
            warn "no --endpoint given; home-peer.conf gets the placeholder $ENDPOINT_PLACEHOLDER"
        elif ENDPOINT=$(detect_endpoint); then
            info "Detected public IP of this VPS: $ENDPOINT (via api.ipify.org, a third-party service)"
        else
            ENDPOINT=""
            warn "could not detect the public IP; home-peer.conf gets the placeholder $ENDPOINT_PLACEHOLDER. Re-run with --endpoint <VPS public IP>."
        fi
    fi

    # --- keys (generated once, never regenerated)
    mkdir -p "$ROOT$KEY_DIR"
    chmod 755 "$ROOT$CONF_DIR"
    chmod 700 "$ROOT$KEY_DIR"
    if [[ -s $ROOT$KEY_DIR/server.key ]]; then
        SERVER_PRIV=$(<"$ROOT$KEY_DIR/server.key")
        valid_key "$SERVER_PRIV" || die "$KEY_DIR/server.key is not a WireGuard key"
        info "Keeping the existing server key."
    else
        SERVER_PRIV=$(genkey)
        info "Generated the server key pair."
    fi
    SERVER_PUB=$(pubkey "$SERVER_PRIV")
    write_file "$KEY_DIR/server.key" 600 <<<"$SERVER_PRIV"
    write_file "$KEY_DIR/server.pub" 644 <<<"$SERVER_PUB"

    local home_priv="" new_home_key=0 k
    if (( ROTATE_HOME_KEY )) || [[ ! -s $ROOT$KEY_DIR/home.pub ]]; then
        home_priv=$(genkey)
        HOME_PUB=$(pubkey "$home_priv")
        new_home_key=1
        info "Generated a new key pair for the home PC."
    else
        HOME_PUB=$(<"$ROOT$KEY_DIR/home.pub")
        valid_key "$HOME_PUB" || die "$KEY_DIR/home.pub is not a WireGuard key"
        if [[ -f $ROOT$CLIENT_CONF ]]; then
            k=$(sed -n 's/^[[:space:]]*PrivateKey[[:space:]]*=[[:space:]]*//p' "$ROOT$CLIENT_CONF" | head -n1 | tr -d '[:space:]')
            if [[ -n $k ]] && valid_key "$k" && [[ $(pubkey "$k") == "$HOME_PUB" ]]; then
                home_priv=$k
            fi
        fi
        info "Keeping the existing home PC public key."
    fi
    write_file "$KEY_DIR/home.pub" 644 <<<"$HOME_PUB"

    # --- system config
    write_file "$SYSCTL_CONF" 644 <<EOF
$MARKER
# The relay forwards packets between the internet and the WireGuard tunnel.
net.ipv4.ip_forward = 1
EOF
    write_file "$RELAY_CONF" 644 < <(render_relay_conf)
    write_file "$RULES_SCRIPT" 755 < <(render_rules_script)
    write_file "$WG_CONF" 600 < <(render_wg_conf)
    if [[ -f $SCRIPT_DIR/relay-status.sh ]]; then
        write_file "$STATUS_CMD" 755 <"$SCRIPT_DIR/relay-status.sh"
    fi

    # --- client config for the home PC
    local client_written=0
    if [[ -n $home_priv ]]; then
        local before=$CHANGED
        mkdir -p "$ROOT$CLIENT_DIR"
        chmod 700 "$ROOT$CLIENT_DIR"
        write_file "$CLIENT_CONF" 600 < <(render_client_conf "$home_priv")
        CHANGED=$before   # the client file does not affect the running tunnel
        client_written=1
        if [[ -n $sudo_home && $CLIENT_DIR == "$sudo_home"/* ]]; then
            run chown -R "$SUDO_USER:" "$ROOT$CLIENT_DIR"
        fi
    fi

    # --- apply
    run sysctl -q -p "$SYSCTL_CONF"
    run systemctl enable wg-quick@"$WG_IF"
    local active=0
    if (( ! DRY_RUN )) && systemctl is-active --quiet wg-quick@"$WG_IF"; then active=1; fi
    if (( active && ! CHANGED && ! new_home_key )); then
        info "Nothing changed; wg-quick@$WG_IF keeps running."
    else
        if (( ! DRY_RUN && ! active )) && ip link show "$WG_IF" >/dev/null 2>&1; then
            run wg-quick down "$WG_IF" || true   # brought up by hand earlier
        fi
        if ! run systemctl restart wg-quick@"$WG_IF"; then
            die "wg-quick@$WG_IF did not start. Details: sudo journalctl -u wg-quick@$WG_IF -n 50"
        fi
    fi
    if (( DRY_RUN )); then
        info "Rules that '$RULES_SCRIPT up $WG_IF' would apply:"
        local pub_for_print=${PUB_IF:-$(detect_pub_if)}
        ACGRELAY_CONF=$ROOT$RELAY_CONF ACGRELAY_PUB_IF="${pub_for_print:-eth0}" \
            bash "$ROOT$RULES_SCRIPT" print "$WG_IF" | sed 's/^/[dry-run]   /'
    fi

    # --- summary
    local mode_text pub_text
    if [[ $MODE == full ]]; then
        mode_text="full (real player IPs kept; ALL IPv4 traffic of the home PC goes through this VPS)"
    else
        mode_text="snat (players appear as $SUBNET.1; only lobby/GeoIP traffic of the PC goes through this VPS)"
    fi
    pub_text=${PUB_IF:-"auto (now: $(detect_pub_if || true))"}
    cat <<EOF

== acgarage relay is set up ==
Mode:             $mode_text
Tunnel:           $WG_IF $SUBNET.1/24 <-> home PC $SUBNET.2, UDP $WG_PORT, MTU $MTU
Public interface: $pub_text
Endpoint:         ${ENDPOINT:-$ENDPOINT_PLACEHOLDER}:$WG_PORT
Forwarded:        game $GAME_PORTS (TCP+UDP), HTTP $HTTP_PORTS (TCP) -> $SUBNET.2

Next steps:
 1. Oracle Cloud console: Networking > Virtual cloud networks > your VCN >
    Security Lists (or the instance's NSG) > Add Ingress Rules, source 0.0.0.0/0:
      UDP  $WG_PORT   (WireGuard from the home PC)
      TCP  $GAME_PORTS   (game)
      UDP  $GAME_PORTS   (game)
      TCP  $HTTP_PORTS   (HTTP / Content Manager)
EOF
    if (( client_written )); then
        cat <<EOF
 2. Copy $CLIENT_CONF to the Windows PC over SSH, e.g. on the PC:
      scp -i <your-ssh-key> ${SUDO_USER:-ubuntu}@${ENDPOINT:-<VPS_PUBLIC_IP>}:${CLIENT_CONF#"${sudo_home:-/nonexistent}"/} .
    It contains the home private key. After copying, delete it here:
      shred -u $CLIENT_CONF
 3. On the PC, in an administrator PowerShell:
      .\\Install-RelayClient.ps1 -ConfigPath .\\home-peer.conf
EOF
        if (( new_home_key && HAVE_PREVIOUS )); then
            echo "    NOTE: the home key changed. The tunnel on the PC stops working until you install this new file."
        fi
    else
        cat <<EOF
 2. home-peer.conf was NOT rewritten: its private key is no longer on this VPS (good).
    If you changed --mode, --mtu, --subnet, --wg-port or --endpoint, the PC needs a new
    config: re-run with --rotate-home-key and install the new home-peer.conf on the PC.
EOF
    fi
    cat <<EOF
 4. Check from the VPS: sudo ${STATUS_CMD##*/}   (or ./relay-status.sh)
EOF
    if [[ -z $ENDPOINT ]]; then
        echo
        warn "home-peer.conf contains the placeholder $ENDPOINT_PLACEHOLDER; re-run with --endpoint <VPS public IP>"
    fi
}

# Sourcing the script (tests) only defines the functions
if [[ ${BASH_SOURCE[0]} == "$0" ]]; then
    main "$@"
fi
