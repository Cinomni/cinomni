# The drill's swarm: a tracker, a "what is my address" echo, a Torznab-shaped feed and a seeder, all
# on the isolated `wan` network. The same libtorrent the sidecar uses (Debian bookworm's), on the same
# pinned base. Test infrastructure only; nothing here ships.
FROM debian:bookworm-slim@sha256:e67eeead736ff7bbe258ef088bff683635c561b1fcfefad0806c1df4ab49ce0e

RUN apt-get update \
    && apt-get install -y --no-install-recommends python3 python3-libtorrent \
    && rm -rf /var/lib/apt/lists/*

COPY swarm.py /swarm.py

ENTRYPOINT ["python3", "-u", "/swarm.py"]
