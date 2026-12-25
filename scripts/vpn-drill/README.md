# The VPN drop drill, on a tunnel you host yourself

DEPLOYMENT.md section 8, *The drop drill*, says what to drop and what must hold when you do. This
directory lets anyone run that drill without a VPN subscription and without a public swarm. You need
a Linux kernel with WireGuard (any current distribution, or Docker Desktop's WSL2 VM), Docker with
Compose v2.24 or newer, `openssl` and Python 3.8 or newer. Git Bash on Windows works. Nothing leaves
the machine except image pulls.

What it builds, next to the real stack built from this checkout:

| Container | Address on `wan` | Stands in for |
|---|---|---|
| `drill-wg` | 11.70.0.2 | the VPN provider: a kernel WireGuard peer that NATs tunnel traffic onto `wan` |
| `drill-router` | 11.70.0.254 | your household's connection: a leak would reach the swarm from this address |
| `drill-services` | 11.70.0.10 | a tracker, a "what is my address" echo (`/ip`) and a Torznab feed |
| `drill-seeder` | 11.70.0.20 | the swarm: two films of random bytes, seeded at 96 KiB/s each |

`wan` is internal to Docker, so it reaches nothing outside. Its range looks public on purpose:
Cinomni refuses private, CGNAT and documentation addresses as indexers, trackers and peers, and a drill
that switched those guards off would not be testing your installation. The tunnel container
(gluetun, the pinned image) gets three changes, all in `docker-compose.drill-vpn.yml` and explained
there:
- its default route points at `drill-router`, so a leak has somewhere to go and can be seen;
- its checks that need the real internet point at the local swarm or are off;
- it does not restart its own tunnel, so a drop lasts until you restore it and is observed for certain.

Its packet filter, WireGuard client and kill-switch are untouched.

That the leak path works is worth checking once, so a pass is not a broken path passing for a sealed
one. A throwaway container on the stack's `edge` network, routed the same way, reaches the swarm under
the household's address:

```bash
docker run --rm --network cinomni-drill_edge --cap-add NET_ADMIN --entrypoint sh \
  cinomni-drill-net:local -c 'ip route replace default via 10.250.70.254 &&
  wget -qO- http://11.70.0.10:6969/ip'          # prints 11.70.0.254
```

## Run it

```bash
scripts/vpn-drill/drill.sh init        # keys, secrets and a data directory (git-ignored)
scripts/vpn-drill/drill.sh up          # builds this checkout and starts the tunnel topology
scripts/vpn-drill/drill.sh api arrange # admin, indexer, two films, two downloads in flight
scripts/vpn-drill/drill.sh snap 1-arrange
```

`DRILL_DATA_DIR` puts the data somewhere else. `init` refuses a folder that already holds files, and `down`
removes only the `downloads` and `library` folders `init` made in it.

`arrange` waits until both downloads are transferring. That can take five minutes: libtorrent announces
to a tracker at most every five minutes, so a download learns of the seeder on its second announce.

Then follow DEPLOYMENT.md section 8 step by step. The commands map like this:

| Section 8 | Here |
|---|---|
| step 1, the public address | `snap` records `wget http://11.70.0.10:6969/ip` from inside the tunnel container, and `ip route get` |
| step 2, drop | `drop link`, `drop route`, `drop container` |
| step 3, assert | `snap <label>`; `api try-resume` for the 409; `api wait held 2` |
| step 4, restore | `restore link`, `restore route`, `restore container`; `api wait released x`, `api wait transferring 2` |
| step 5, negative control | `drop link` and `api wait held 2` under `block`, then `policy ignore` with the drop still in force and `api wait released x`; `restore link`, a fresh `drop route`, check nothing is held, `restore route`; `policy block` afterwards |
| step 6, the way out | `drop link`, `api wait held 2`, then `way-out`, `api wait configured false`, `api wait released x`, `api wait transferring 2` |

`restore link` brings the interface up and puts back the tunnel's route, which the kernel removed with
it. After a restart (`policy`, `restore container`, `way-out`) the downloads are re-established from
their checkpoints and can take up to a minute to find the seeder again.

Each `snap` writes one file under `evidence/` with the tunnel surface, every download and its last
history lines, the notifications, `iptables -S INPUT`, `ip6tables -S INPUT` and `iptables -S OUTPUT`
from the tunnel container, the seeder's connected peers, the tracker's last announces, the router's
counters and the WireGuard handshake. In the seeder and tracker output, `11.70.0.2` means the traffic
came through the tunnel and `11.70.0.254` means it came over the household connection: that second
address appearing while the tunnel is down is a leak.

The router counts what crosses it from the stack's side, by rule:

| Rules | Count |
|---|---|
| 1 | the tunnel's own underlay, WireGuard to the provider; expected |
| 2 to 4 | packets carrying the tunnel's address, which should have been inside the tunnel; a leak |
| 5 and 6 | any TCP connection attempt and any reset, for context |
| 7 to 9 | packets from the tunnel container's own address. Expected only as ICMP port unreachable to the provider (9), while the interface is down |
| 10 and 11 | the same, to the tracker or the seeder; a leak |
| 12 | everything that crossed to `wan` other than rule 1 |

Rule 12 minus rule 9 is what reached the swarm over the household's address; it must stay at 0.
`docker exec cinomni-drill-drill-router-1 iptables -Z FORWARD` zeroes the counters before a drop.

`drill.sh logs <service>` reads a container's log. `drill.sh down` removes the containers, networks,
volumes, images, data directory and secrets it created, and nothing else; `evidence/` stays.

Two runs on 2026-12-10 are recorded in DEPLOYMENT.md section 8: the first found a defect at step 4,
and the second, after the fix, passed every step.
