#!/bin/sh
# Create the .env a first installation needs. POSIX sh; no bashisms.
#
#   scripts/init-env.sh --playback-only
#   scripts/init-env.sh --acquisition --egress direct
#   scripts/init-env.sh --playback-only --media /srv/films
#   scripts/init-env.sh                       # asks, when it is run from a terminal
#
# It works from a clone (scripts/init-env.sh) and from a folder that holds only the files a release
# attaches (./init-env.sh beside docker-compose.yml). It starts from .env.example, or env.example as the
# release names it, and fills in what must not be invented by hand: a database password, the
# control token of the torrent sidecar and the key stored secrets are encrypted with, each generated
# here from the system's random source. It also records the account the containers run as, creates the
# data folders with that owner, and says which choice it made about torrent traffic.
#
# It never overwrites a .env that exists, not even a dangling link of that name: the file is published
# with a hard link, which fails when the name is taken, so two runs at once cannot both win. The result
# is readable by its owner only, because it holds the database password and the secret key.
#
# The overlays this installation needs are written once, as COMPOSE_FILE, so that a plain
# `docker compose up -d` is always right. A `-f` on the command line replaces COMPOSE_FILE.
#
# Options:
#   --playback-only        play the media you already have; nothing is downloaded and no sidecar runs
#   --acquisition          also find and download titles (the torrent sidecar runs)
#   --egress direct|vpn    how torrent traffic leaves, required with --acquisition (see .env.example)
#   --data-dir DIR         where library/ and downloads/ live (default ./data, next to the compose file)
#   --backup-dir DIR       a host folder for database backups (default: a Docker volume)
#   --media DIR            a folder of films and series to read where it is, read-only (full path, must
#                          exist, and must not be, hold or sit inside the data or backup folder)
#   --uid N --gid N        the account the containers run as (default: yours, or 1654 when run as root)
#   --output FILE          where to write (default: .env next to docker-compose.yml)
#   --ask                  ask the questions even when standard input is not a terminal
#   --no-dirs              do not create the data folders
#   -h, --help             this text

set -eu

script_dir="$(cd "$(dirname "$0")" && pwd)"
# Beside the compose file (a release download) or one folder up (scripts/ in a clone).
if [ -f "$script_dir/docker-compose.yml" ]; then
    root="$script_dir"
else
    root="$(cd "$script_dir/.." && pwd)"
fi
example="${INIT_ENV_EXAMPLE:-}"
if [ -z "$example" ]; then
    for candidate in "$root/.env.example" "$root/env.example"; do
        if [ -f "$candidate" ]; then
            example="$candidate"
            break
        fi
    done
fi

mode=""
egress=""
data_dir=""
backup_dir=""
media_dir=""
uid_value=""
gid_value=""
output=""
ask=""
make_dirs=1

usage() {
    sed -n '2,/^$/p' "$0" | sed 's/^# \{0,1\}//'
    sed -n '/^# Options:/,/^$/p' "$0" | sed 's/^# \{0,1\}//'
}

fail() {
    printf 'init-env: %s\n' "$1" >&2
    exit "${2:-1}"
}

need_value() {
    [ "$#" -ge 2 ] || fail "$1 needs a value." 2
}

while [ "$#" -gt 0 ]; do
    case "$1" in
        --playback-only) mode="playback" ;;
        --acquisition) mode="acquisition" ;;
        --egress) need_value "$@"; egress="$2"; shift ;;
        --data-dir) need_value "$@"; data_dir="$2"; shift ;;
        --backup-dir) need_value "$@"; backup_dir="$2"; shift ;;
        --media) need_value "$@"; media_dir="$2"; shift ;;
        --uid) need_value "$@"; uid_value="$2"; shift ;;
        --gid) need_value "$@"; gid_value="$2"; shift ;;
        --output) need_value "$@"; output="$2"; shift ;;
        --ask) ask=1 ;;
        --no-dirs) make_dirs="" ;;
        -h | --help) usage; exit 0 ;;
        *) fail "unknown option: $1 (try --help)" 2 ;;
    esac
    shift
done

[ -n "$example" ] && [ -f "$example" ] || fail "cannot find .env.example (or env.example) next to docker-compose.yml."

[ -n "$output" ] || output="$root/.env"
out_dir="$(dirname "$output")"
[ -d "$out_dir" ] || fail "the folder for $output does not exist."

# Refuse before asking anything: a person should not answer questions to be told no.
if [ -e "$output" ] || [ -L "$output" ]; then
    fail "$output already exists and is not touched. Edit it by hand, or move it away and run this again." 3
fi

interactive=""
if [ -n "$ask" ] || [ -t 0 ]; then
    interactive=1
fi

prompt() {
    # $1 question, $2 accepted words; prints the answer in lower case, empty on end of input.
    printf '%s ' "$1" >&2
    if IFS= read -r answer; then
        printf '%s\n' "$answer" | tr 'A-Z' 'a-z' | tr -d ' '
    fi
}

if [ -z "$mode" ]; then
    [ -n "$interactive" ] || fail "say what this installation is for: --playback-only or --acquisition --egress direct|vpn." 2
    answer="$(prompt 'Do you only want to play media you already have, with nothing downloaded? [yes/no]:')"
    case "$answer" in
        y | yes) mode="playback" ;;
        n | no) mode="acquisition" ;;
        *) fail "answer yes or no." 2 ;;
    esac
fi

case "$mode" in
    playback)
        [ -z "$egress" ] || fail "--egress is a decision about downloading and means nothing with --playback-only." 2
        ;;
    acquisition)
        if [ -z "$egress" ]; then
            [ -n "$interactive" ] || fail "--acquisition needs --egress direct or --egress vpn: it is a decision, so it has no default." 2
            printf '%s\n' \
                'Torrent traffic can leave over this machine'"'"'s own connection (direct), in which case your' \
                'household'"'"'s public address is visible in the swarm, or through a VPN tunnel (vpn).' >&2
            egress="$(prompt 'How should it leave? [direct/vpn]:')"
        fi
        case "$egress" in
            direct | vpn) ;;
            *) fail "--egress must be direct or vpn." 2 ;;
        esac
        ;;
esac

# --- The media folder ------------------------------------------------------------------------------

canon() {
    # An absolute path with links resolved, also when its last parts do not exist yet.
    path="$1"
    rest=""
    while [ ! -d "$path" ]; do
        rest="/$(basename "$path")$rest"
        path="$(dirname "$path")"
    done
    printf '%s%s' "$(cd "$path" && pwd -P | sed 's|/$||')" "$rest"
}

if [ -z "$media_dir" ] && [ -n "$interactive" ]; then
    printf '%s ' 'Do you have a folder of films and series to read where it is? Its full path, or Enter for none:' >&2
    IFS= read -r media_dir || media_dir=""
    case "$media_dir" in
        [Nn] | [Nn][Oo]) media_dir="" ;;
    esac
fi

if [ -n "$media_dir" ]; then
    case "$media_dir" in
        /*) ;;
        *) fail "--media needs a full path (it starts with /): $media_dir" 2 ;;
    esac
    [ -d "$media_dir" ] || fail "the media folder does not exist: $media_dir. Cinomni reads it; it does not create it." 2
    chosen_data_early="${data_dir:-./data}"
    case "$chosen_data_early" in
        /*) ;;
        *) chosen_data_early="$out_dir/${chosen_data_early#./}" ;;
    esac
    media_real="$(canon "$media_dir")"
    for guarded in "$chosen_data_early" "$backup_dir"; do
        [ -n "$guarded" ] || continue
        case "$guarded" in
            /*) ;;
            *) guarded="$out_dir/${guarded#./}" ;;
        esac
        guarded_real="$(canon "$guarded")"
        case "$media_real/" in
            "$guarded_real"/*) fail "the media folder $media_dir is, or sits inside, $guarded. Cinomni deletes files by itself there; pick a folder of its own." 2 ;;
        esac
        case "$guarded_real/" in
            "$media_real"/*) fail "the media folder $media_dir holds $guarded. Cinomni deletes files by itself there; pick a folder of its own." 2 ;;
        esac
    done
fi

case "$uid_value$gid_value" in
    *[!0-9]*) fail "--uid and --gid are numbers." 2 ;;
esac

# The account the containers run as. Root would make every file root's, so it gets the image's own
# account instead; the folders are then handed to it below.
if [ -z "$uid_value" ]; then
    uid_value="$(id -u)"
    [ "$uid_value" != 0 ] || uid_value=1654
fi
if [ -z "$gid_value" ]; then
    gid_value="$(id -g)"
    [ "$gid_value" != 0 ] || gid_value=1654
fi

# --- Random values, from the kernel and nowhere else -----------------------------------------------

random_hex() {
    # $1 bytes. Hex only: it is safe in a connection string and in Compose substitution.
    od -An -tx1 -N "$1" /dev/urandom | tr -d ' \n'
}

random_base64_32() {
    if command -v openssl >/dev/null 2>&1; then
        openssl rand -base64 32
    else
        head -c 32 /dev/urandom | base64
    fi
}

postgres_password="$(random_hex 24)"
sidecar_token="$(random_hex 32)"
secret_key="$(random_base64_32)"
[ "${#postgres_password}" -ge 32 ] && [ "${#sidecar_token}" -ge 32 ] && [ -n "$secret_key" ] ||
    fail "could not read random bytes from /dev/urandom."

# --- Fill the example in ---------------------------------------------------------------------------

tmp="$(mktemp "$out_dir/.env.init.XXXXXX")"
trap 'rm -f "$tmp"' EXIT HUP INT TERM
chmod 600 "$tmp"

# A key is replaced on its own line, whether the example has it set, empty or commented out; one the
# example does not mention is appended, so a renamed example cannot silently drop a value.
export V_POSTGRES_PASSWORD="$postgres_password"
export V_CINOMNI_SIDECAR_CONTROL_TOKEN="$sidecar_token"
export V_CINOMNI_SECRET_KEY="$secret_key"
export V_CINOMNI_UID="$uid_value"
export V_CINOMNI_GID="$gid_value"
if [ "$mode" = playback ]; then
    # Compose reads this variable in the base file even though the sidecar it labels is not started,
    # so it needs some text. `none` says that no decision exists, because none was needed.
    export V_CINOMNI_TORRENT_EGRESS="none"
else
    export V_CINOMNI_TORRENT_EGRESS="$egress"
fi
[ -z "$data_dir" ] || export V_CINOMNI_DATA_DIR="$data_dir"
[ -z "$backup_dir" ] || export V_CINOMNI_BACKUP_DIR="$backup_dir"
[ -z "$media_dir" ] || export V_CINOMNI_MEDIA_DIR="$media_dir"

awk '
    function env_value(name) { return ENVIRON["V_" name] }
    {
        line = $0
        key = line
        sub(/^#/, "", key)
        sub(/=.*/, "", key)
        if (key ~ /^[A-Za-z_][A-Za-z0-9_]*$/ && ("V_" key) in ENVIRON) {
            # A real assignment or a commented-out one; prose that happens to contain "=" is not a key.
            if (line ~ ("^#?" key "=")) {
                if (!(key in done)) {
                    print key "=" env_value(key)
                    done[key] = 1
                }
                next
            }
        }
        print line
    }
    END {
        n = split("POSTGRES_PASSWORD CINOMNI_SIDECAR_CONTROL_TOKEN CINOMNI_SECRET_KEY CINOMNI_UID CINOMNI_GID CINOMNI_TORRENT_EGRESS CINOMNI_DATA_DIR CINOMNI_BACKUP_DIR CINOMNI_MEDIA_DIR", keys, " ")
        for (i = 1; i <= n; i++) {
            k = keys[i]
            if (("V_" k) in ENVIRON && !(k in done)) print k "=" env_value(k)
        }
    }
' "$example" >"$tmp"

# Everything the installation needs beyond the base file, named once.
overlays="docker-compose.yml"
[ "$mode" != playback ] || overlays="$overlays:docker-compose.playback-only.yml"
[ "$egress" != vpn ] || overlays="$overlays:docker-compose.vpn.yml"
[ -z "$media_dir" ] || overlays="$overlays:docker-compose.media.yml"

if [ "$overlays" != docker-compose.yml ]; then
    {
        printf '\n# Added by init-env. These overlays are part of this installation. With this line a plain\n'
        printf '# `docker compose up -d` is always right; a `-f` on the command line replaces it, so do not mix\n'
        printf '# the two. The separator is ":" (";" on Windows). Add docker-compose.hwaccel.yml, nvidia, dns here too.\n'
        if [ "$mode" = playback ]; then
            printf '# Playback only: the overlay leaves out the torrent sidecar, the indexer egress guard and\n'
            printf '# FlareSolverr. To download later, take the playback-only file out and set\n'
            printf '# CINOMNI_TORRENT_EGRESS to direct or vpn.\n'
        fi
        printf 'COMPOSE_FILE=%s\n' "$overlays"
    } >>"$tmp"
fi

# Published only if the name is still free, and not through a link someone else put there.
if ! ln "$tmp" "$output" 2>/dev/null; then
    fail "$output appeared while this was running and is not touched." 3
fi
rm -f "$tmp"
trap - EXIT HUP INT TERM

# --- The data folders ------------------------------------------------------------------------------

chosen_data="${data_dir:-./data}"
case "$chosen_data" in
    /*) data_path="$chosen_data" ;;
    *) data_path="$out_dir/${chosen_data#./}" ;;
esac

created=""
if [ -n "$make_dirs" ]; then
    for sub in library downloads prepared; do
        mkdir -p "$data_path/$sub"
        created="$created $data_path/$sub"
    done
    if [ -n "$backup_dir" ]; then
        case "$backup_dir" in
            /*) backup_path="$backup_dir" ;;
            *) backup_path="$out_dir/${backup_dir#./}" ;;
        esac
        mkdir -p "$backup_path"
        chmod 700 "$backup_path"
        created="$created $backup_path"
    fi

    if [ "$(id -u)" = 0 ]; then
        # shellcheck disable=SC2086
        chown "$uid_value:$gid_value" "$data_path" $created
    elif [ "$(id -u)" != "$uid_value" ]; then
        printf 'init-env: the folders are owned by you (%s), not by %s:%s. Give them to that account before starting:\n' \
            "$(id -u)" "$uid_value" "$gid_value" >&2
        printf '  sudo chown -R %s:%s %s\n' "$uid_value" "$gid_value" "$data_path" >&2
    fi
fi

# --- What happens next -----------------------------------------------------------------------------

printf 'Wrote %s (readable by its owner only).\n' "$output"
printf '\nKeep a copy of it somewhere safe and away from this machine: it holds the key that stored\n'
printf 'credentials are encrypted with, and a database backup is of little use without it.\n'

printf '\nNext:\n'
printf '  1. docker compose pull\n'
printf '  2. docker compose up -d\n'
printf '  3. open http://127.0.0.1:8080 and create the administrator account\n'
printf '  4. follow the checklist on Console -> System\n'

case "$mode" in
    playback)
        printf '\nMode: playback only. Put files you want Cinomni to manage under %s/library and review them on\n' "$data_path"
        printf 'Console -> Library folders (the entry "Cinomni library").\n'
        ;;
    acquisition)
        if [ "$egress" = direct ]; then
            printf '\nMode: acquisition, egress direct. Torrent traffic leaves over this machine'"'"'s own connection\n'
            printf 'and your public address is visible in the swarm.\n'
        else
            printf '\nMode: acquisition, egress vpn. Fill in the VPN section of %s before step 1: the VPN overlay\n' "$output"
            printf '(docker-compose.vpn.yml, already in COMPOSE_FILE) refuses to start without it.\n'
        fi
        ;;
esac

if [ -n "$media_dir" ]; then
    printf '\nMedia: %s is mounted read-only at /media (docker-compose.media.yml, already in COMPOSE_FILE).\n' "$media_dir"
    printf 'The account %s:%s must be able to read it. Add it from Console -> Library folders.\n' "$uid_value" "$gid_value"
fi
