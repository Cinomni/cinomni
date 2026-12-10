# The drill's two network roles, from one small image: the self-hosted WireGuard peer that stands in
# for a VPN provider, and the household router whose address is what a leak would show. Test
# infrastructure only; nothing here ships.
FROM alpine:3.22@sha256:49340b346798875b5592e5d420241f2f9cfba5f47e62ebb1446a1b34734e898f

RUN apk add --no-cache wireguard-tools-wg iproute2 iptables

COPY entrypoint.sh /entrypoint.sh
RUN chmod 0755 /entrypoint.sh

ENTRYPOINT ["/entrypoint.sh"]
