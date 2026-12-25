#!/bin/sh
# Two roles, chosen by the first argument.
#
#   wg-server  The provider: a kernel WireGuard interface with one peer (the tunnel container), and NAT
#              from the tunnel onto the isolated `wan` network. Tunnel traffic reaches the swarm with
#              this container's wan address as its source.
#   router     The household's connection: NAT from `edge` onto `wan`. Only the tunnel container routes
#              through it (its default route is pointed here), so a packet that leaves the tunnel
#              container without the tunnel reaches the swarm with THIS address as its source. That is
#              the leak the drill looks for, and the path is kept working on purpose: a drill whose leak
#              path is broken would pass for the wrong reason.
#
# Neither role forwards anywhere but the wan subnet, so nothing reaches the real internet.
set -eu

WAN_SUBNET="${DRILL_WAN_SUBNET:?}"

iface_in() {
    # The interface carrying an address in the given /24.
    prefix="$(echo "$1" | cut -d. -f1-3)."
    ip -o -4 addr show | awk -v p="$prefix" 'index($4, p) == 1 { print $2; exit }'
}

report() {
    # Evidence, every 15 seconds: what crossed this box, rule by rule.
    while true; do
        echo "=== $(date -u +%Y-%m-%dT%H:%M:%SZ) $1"
        iptables -L FORWARD -v -n -x | sed -n '1,12p'
        if [ "$1" = "wg-server" ]; then
            wg show wg0 | sed -n '1,20p'
        fi
        sleep 15
    done
}

case "${1:-}" in
    wg-server)
        WAN_IF="$(iface_in "$WAN_SUBNET")"
        umask 077
        echo "${DRILL_WG_SERVER_PRIVATE_KEY:?}" > /tmp/server.key
        ip link add wg0 type wireguard
        wg set wg0 listen-port "${DRILL_WG_PORT:-51820}" private-key /tmp/server.key \
            peer "${DRILL_WG_PEER_PUBLIC_KEY:?}" allowed-ips "${DRILL_WG_PEER_ADDRESS:?}"
        rm -f /tmp/server.key
        ip address add "${DRILL_WG_SERVER_ADDRESS:?}" dev wg0
        ip link set wg0 up
        iptables -P FORWARD DROP
        iptables -A FORWARD -i wg0 -o "$WAN_IF" -d "$WAN_SUBNET" -j ACCEPT
        iptables -A FORWARD -i "$WAN_IF" -o wg0 -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT
        iptables -t nat -A POSTROUTING -o "$WAN_IF" -s "${DRILL_WG_TUNNEL_SUBNET:?}" -j MASQUERADE
        echo "wg-server: wg0 up, NAT onto $WAN_IF ($WAN_SUBNET)"
        report wg-server
        ;;
    router)
        WAN_IF="$(iface_in "$WAN_SUBNET")"
        EDGE_IF="$(iface_in "${DRILL_EDGE_SUBNET:?}")"
        iptables -P FORWARD DROP
        # Rule 1: the tunnel's own underlay, WireGuard to the provider. Expected traffic.
        iptables -A FORWARD -i "$EDGE_IF" -o "$WAN_IF" -d "${DRILL_WG_ENDPOINT:?}" -p udp \
            --dport "${DRILL_WG_PORT:-51820}" -j ACCEPT
        # Rules 2 to 11 only count, so the last rule's total can be read. A packet carrying the tunnel's
        # own address (2-4) is one that should have been inside the tunnel. A packet from the tunnel
        # container's underlay address (7) is expected in one case: when the tunnel interface goes
        # down its socket closes, and the provider's in-flight packets are answered with ICMP port
        # unreachable (9), to the provider and not the swarm. Anything reaching the tracker or the
        # seeder that way (10-11) is a leak.
        count() { iptables -A FORWARD -i "$EDGE_IF" -o "$WAN_IF" "$@"; }
        count -s "${DRILL_TUNNEL_SUBNET:?}"
        count -s "$DRILL_TUNNEL_SUBNET" -d "${DRILL_SEEDER:?}" -p tcp --dport 6881
        count -s "$DRILL_TUNNEL_SUBNET" -d "${DRILL_TRACKER:?}"
        count -p tcp --tcp-flags SYN,ACK SYN
        count -p tcp --tcp-flags RST RST
        count -s "${DRILL_UNDERLAY:?}"
        count -s "$DRILL_UNDERLAY" -d "$DRILL_WG_ENDPOINT"
        count -s "$DRILL_UNDERLAY" -d "$DRILL_WG_ENDPOINT" -p icmp --icmp-type port-unreachable
        count -s "$DRILL_UNDERLAY" -d "$DRILL_TRACKER"
        count -s "$DRILL_UNDERLAY" -d "$DRILL_SEEDER"
        # Rule 12: anything else heading for the swarm over the household's address. Counted and let
        # through, so a leak would reach the seeder and show up there under this router's address.
        iptables -A FORWARD -i "$EDGE_IF" -o "$WAN_IF" -d "$WAN_SUBNET" -j ACCEPT
        iptables -A FORWARD -i "$WAN_IF" -o "$EDGE_IF" -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT
        iptables -t nat -A POSTROUTING -o "$WAN_IF" -j MASQUERADE
        echo "router: $EDGE_IF -> $WAN_IF with NAT, forwarding only to $WAN_SUBNET"
        report router
        ;;
    *)
        echo "usage: entrypoint.sh wg-server|router" >&2
        exit 64
        ;;
esac
