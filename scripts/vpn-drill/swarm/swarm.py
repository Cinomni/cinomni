"""The drill's swarm, in two roles.

services  One HTTP server on :6969 that is a BitTorrent tracker (/announce), an address echo (/ip)
          and a Torznab-shaped feed (/torznab/api) listing whatever the seeder published. Every
          announce is logged with the address it arrived from: that address is the evidence for where
          a peer's traffic left from.
seeder    Writes one payload of random bytes per film, makes a torrent of each, seeds them at a
          capped rate so a download stays in flight for an hour or more, and logs every connected
          peer's address and byte counts every ten seconds.

Both write what they observe under /swarm, a volume the drill script reads.
Test infrastructure only: it is not part of Cinomni and nothing in it ships.
"""

import html
import json
import os
import shutil
import sys
import threading
import time
import urllib.parse
from email.utils import formatdate
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

SWARM = "/swarm"
RELEASES = os.path.join(SWARM, "releases.json")
ANNOUNCES = os.path.join(SWARM, "announces.jsonl")
PEERS = os.path.join(SWARM, "peers.json")
PEER_LOG = os.path.join(SWARM, "peers.jsonl")

TRACKER_HOST = os.environ.get("DRILL_TRACKER_HOST", "11.70.0.10")
TRACKER_PORT = 6969
ANNOUNCE_INTERVAL = 60
# libtorrent never re-announces sooner than every five minutes, whatever a tracker asks for, so a peer
# is kept for three of its announces before it is forgotten.
PEER_EXPIRY_SECONDS = 900
FILMS = [name for name in os.environ.get("DRILL_FILMS", "Drill Film Alpha;Drill Film Bravo").split(";") if name]
YEAR = os.environ.get("DRILL_YEAR", "2026")
PAYLOAD_MIB = int(os.environ.get("DRILL_PAYLOAD_MIB", "600"))
# One rate for every film, or one per film in DRILL_FILMS order, separated by semicolons.
UPLOAD_KIB_PER_SECOND = [int(rate) for rate in os.environ.get("DRILL_UPLOAD_KIBPS", "96").split(";") if rate]
# When set, a film is `<directory>/<its title with dots>.mkv`, waited for and seeded as it is, instead
# of random bytes. The recovery drill needs payloads an importer will accept.
PAYLOAD_DIR = os.environ.get("DRILL_PAYLOAD_DIR", "")


def now():
    return time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())


def bencode(value):
    if isinstance(value, int):
        return b"i%de" % value
    if isinstance(value, str):
        value = value.encode()
    if isinstance(value, bytes):
        return b"%d:%s" % (len(value), value)
    if isinstance(value, list):
        return b"l" + b"".join(bencode(item) for item in value) + b"e"
    if isinstance(value, dict):
        items = sorted((k.encode() if isinstance(k, str) else k, v) for k, v in value.items())
        return b"d" + b"".join(bencode(k) + bencode(v) for k, v in items) + b"e"
    raise TypeError(type(value))


def append_line(path, record):
    with open(path, "a", encoding="utf-8") as stream:
        stream.write(json.dumps(record) + "\n")


# --- services -----------------------------------------------------------------------------------


class Tracker:
    def __init__(self):
        self.lock = threading.Lock()
        self.peers = {}  # info_hash -> {(ip, port): last_seen}

    def announce(self, source_ip, query):
        # The query was decoded as latin-1, so every byte of the binary info hash is one character.
        info_hash = query.get("info_hash", [""])[0].encode("latin-1")
        port = int(query.get("port", ["0"])[0] or 0)
        event = query.get("event", [""])[0]
        with self.lock:
            swarm = self.peers.setdefault(info_hash, {})
            if event == "stopped":
                swarm.pop((source_ip, port), None)
            else:
                swarm[(source_ip, port)] = time.time()
            cutoff = time.time() - PEER_EXPIRY_SECONDS
            live = [(ip, p) for (ip, p), seen in swarm.items() if seen >= cutoff and (ip, p) != (source_ip, port)]
        record = {
            "at": now(),
            "from": source_ip,
            "port": port,
            "infoHash": info_hash.hex(),
            "event": event,
            "left": query.get("left", [""])[0],
            "downloaded": query.get("downloaded", [""])[0],
        }
        append_line(ANNOUNCES, record)
        print("announce " + json.dumps(record), flush=True)
        compact = b"".join(
            bytes(int(part) for part in ip.split(".")) + p.to_bytes(2, "big") for ip, p in live if ip.count(".") == 3
        )
        return bencode({"interval": ANNOUNCE_INTERVAL, "min interval": ANNOUNCE_INTERVAL, "peers": compact})


TRACKER = Tracker()


def torznab_caps():
    return (
        '<?xml version="1.0" encoding="UTF-8"?><caps><server title="vpn-drill"/>'
        '<limits max="100" default="100"/><searching>'
        '<search available="yes" supportedParams="q"/>'
        '<movie-search available="yes" supportedParams="q"/>'
        '</searching><categories><category id="2000" name="Movies"/></categories></caps>'
    )


def tokens(text):
    cleaned = "".join(ch.lower() if ch.isalnum() else " " for ch in text)
    return [token for token in cleaned.split() if token]


def torznab_feed(query):
    try:
        with open(RELEASES, encoding="utf-8") as stream:
            releases = json.load(stream)
    except (OSError, ValueError):
        releases = []
    wanted = [token for token in tokens(query) if token != YEAR]
    items = []
    for release in releases:
        if wanted and not set(wanted) <= set(tokens(release["title"])):
            continue
        magnet = html.escape(release["magnet"], quote=True)
        items.append(
            "<item>"
            f"<title>{html.escape(release['title'])}</title>"
            f"<guid>http://{TRACKER_HOST}:{TRACKER_PORT}/details/{release['infoHash']}</guid>"
            f"<pubDate>{formatdate(usegmt=True)}</pubDate>"
            f"<size>{release['size']}</size>"
            f'<enclosure url="{magnet}" length="{release["size"]}" type="application/x-bittorrent"/>'
            '<torznab:attr name="category" value="2000"/>'
            '<torznab:attr name="seeders" value="1"/>'
            '<torznab:attr name="peers" value="1"/>'
            f'<torznab:attr name="infohash" value="{release["infoHash"]}"/>'
            "</item>"
        )
    return (
        '<?xml version="1.0" encoding="UTF-8"?>'
        '<rss version="2.0" xmlns:torznab="http://torznab.com/schemas/2015/feed"><channel>'
        "<title>vpn-drill</title>" + "".join(items) + "</channel></rss>"
    )


class Handler(BaseHTTPRequestHandler):
    def log_message(self, fmt, *args):
        sys.stdout.write("%s %s %s\n" % (now(), self.client_address[0], fmt % args))

    def reply(self, status, body, content_type):
        data = body if isinstance(body, bytes) else body.encode()
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        parsed = urllib.parse.urlsplit(self.path)
        if parsed.path == "/announce":
            query = urllib.parse.parse_qs(parsed.query, keep_blank_values=True, encoding="latin-1")
            self.reply(200, TRACKER.announce(self.client_address[0], query), "text/plain")
        elif parsed.path == "/ip":
            self.reply(200, self.client_address[0] + "\n", "text/plain")
        elif parsed.path.startswith("/torznab/api"):
            query = urllib.parse.parse_qs(parsed.query)
            kind = query.get("t", ["search"])[0]
            if kind == "caps":
                self.reply(200, torznab_caps(), "application/xml")
            else:
                self.reply(200, torznab_feed(query.get("q", [""])[0]), "application/rss+xml")
        else:
            self.reply(404, "not found\n", "text/plain")


def run_services():
    server = ThreadingHTTPServer(("0.0.0.0", TRACKER_PORT), Handler)
    print(f"services: tracker, /ip and Torznab on :{TRACKER_PORT}", flush=True)
    server.serve_forever()


# --- seeder -------------------------------------------------------------------------------------


def upload_rate(index):
    return UPLOAD_KIB_PER_SECOND[min(index, len(UPLOAD_KIB_PER_SECOND) - 1)]


def make_payload(path, mib):
    if PAYLOAD_DIR:
        source = os.path.join(PAYLOAD_DIR, os.path.basename(path))
        while not os.path.exists(source):
            print(f"waiting for {source}", flush=True)
            time.sleep(5)
        if not os.path.exists(path):
            shutil.copyfile(source, path + ".part")
            os.replace(path + ".part", path)
        return
    if os.path.exists(path) and os.path.getsize(path) == mib * 1024 * 1024:
        return
    with open(path + ".part", "wb") as stream:
        for _ in range(mib // 4):
            stream.write(os.urandom(4 * 1024 * 1024))
    os.replace(path + ".part", path)


def make_torrent(lt, data_dir, file_name, announce):
    storage = lt.file_storage()
    lt.add_files(storage, os.path.join(data_dir, file_name))
    flags = getattr(lt.create_torrent, "v1_only", 0)
    creator = lt.create_torrent(storage, 1 << 20, flags=flags) if flags else lt.create_torrent(storage, 1 << 20)
    creator.add_tracker(announce)
    creator.set_creator("cinomni vpn drill")
    lt.set_piece_hashes(creator, data_dir)
    return lt.torrent_info(lt.bdecode(lt.bencode(creator.generate())))


def run_seeder():
    import libtorrent as lt

    data_dir = os.path.join(SWARM, "data")
    os.makedirs(data_dir, exist_ok=True)
    announce = f"http://{TRACKER_HOST}:{TRACKER_PORT}/announce"
    session = lt.session(
        {
            "listen_interfaces": "0.0.0.0:6881",
            "enable_dht": False,
            "enable_lsd": False,
            "enable_upnp": False,
            "enable_natpmp": False,
            "user_agent": "cinomni-vpn-drill-seeder",
        }
    )
    releases, handles = [], []
    for index, film in enumerate(FILMS):
        title = ".".join(film.split()) + f".{YEAR}.1080p.WEB-DL.x264-DRILL"
        file_name = title + ".mkv"
        make_payload(os.path.join(data_dir, file_name), PAYLOAD_MIB)
        info = make_torrent(lt, data_dir, file_name, announce)
        params = lt.add_torrent_params()
        params.ti = info
        params.save_path = data_dir
        params.flags |= lt.torrent_flags.seed_mode
        handle = session.add_torrent(params)
        handle.set_upload_limit(upload_rate(index) * 1024)
        handles.append((title, handle))
        info_hash = str(info.info_hash())
        magnet = f"magnet:?xt=urn:btih:{info_hash}&dn={urllib.parse.quote(title)}&tr={urllib.parse.quote(announce, safe='')}"
        releases.append({"title": title, "infoHash": info_hash, "magnet": magnet, "size": info.total_size()})
        print(f"seeding {title} {info_hash} at {upload_rate(index)} KiB/s", flush=True)
    with open(RELEASES + ".part", "w", encoding="utf-8") as stream:
        json.dump(releases, stream)
    os.replace(RELEASES + ".part", RELEASES)

    while True:
        snapshot = {"at": now(), "torrents": []}
        for title, handle in handles:
            status = handle.status()
            peers = [
                {
                    "ip": peer.ip[0],
                    "port": peer.ip[1],
                    "client": peer.client.decode(errors="replace") if isinstance(peer.client, bytes) else peer.client,
                    "uploadedBytes": peer.total_upload,
                    "uploadRate": peer.up_speed,
                }
                for peer in handle.get_peer_info()
            ]
            snapshot["torrents"].append(
                {"title": title, "uploadRate": status.upload_rate, "totalUpload": status.all_time_upload, "peers": peers}
            )
        with open(PEERS + ".part", "w", encoding="utf-8") as stream:
            json.dump(snapshot, stream)
        os.replace(PEERS + ".part", PEERS)
        append_line(PEER_LOG, snapshot)
        print("peers " + json.dumps(snapshot), flush=True)
        time.sleep(10)


if __name__ == "__main__":
    role = sys.argv[1] if len(sys.argv) > 1 else ""
    if role == "services":
        run_services()
    elif role == "seeder":
        run_seeder()
    else:
        sys.exit("usage: swarm.py services|seeder")
