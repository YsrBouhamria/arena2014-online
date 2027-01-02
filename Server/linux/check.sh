#!/usr/bin/env bash
# Looks at an Arena 2014 server from your PC and changes nothing. "PROBLEM" lines and exit code 1: something needs a look.
# Then what its log says since the last look (so a player's visit can be read as a whole), without addresses.
# usage: bash check.sh SSH-NAME DOMAIN [HOURS]      HOURS back; without it: since the last look
set -uo pipefail
[ $# -ge 2 ] || { echo "usage: bash check.sh SSH-NAME DOMAIN [HOURS]"; exit 2; }
ssh_name=$1 domain=$2; cd "$(dirname "$0")/../.." || exit 2
mkdir -p Arena2014-build; stamp=Arena2014-build/last-check-$ssh_name; now=$(date +%s)
since=$([ $# -ge 3 ] && echo $((now - $3 * 3600)) || cat "$stamp" 2>/dev/null || echo $((now - 3600)))
case $since in *[!0-9]*|'') since=$((now - 3600));; esac
out=$(mktemp); trap 'rm -f "$out"' EXIT
bad() { echo "PROBLEM $*" >> "$out"; }

page=$(curl -sS --max-time 20 "https://$domain" 2>&1) || bad "website: $page"
link=$(grep -oE 'class="get" href="[^"]+"' <<<"$page" | cut -d'"' -f4)
[ -n "$link" ] && { code=$(curl -sIL --max-time 20 -o /dev/null -w '%{http_code}' "$link"); [ "$code" = 200 ] || bad "download link answers $code"; } || bad "website: no download link"
timeout 10 bash -c "exec 3<>/dev/tcp/$domain/1125" 2>/dev/null || bad "the game port 1125 does not answer from outside"
for p in 1119 1121 1122 1123 1124 1126 3724; do timeout 3 bash -c "exec 3<>/dev/tcp/$domain/$p" 2>/dev/null && bad "port $p is open to everyone"; done

ssh -o BatchMode=yes -o ConnectTimeout=20 "$ssh_name" bash -s "$since" "$domain" >> "$out" <<'REMOTE' || bad "ssh: no answer, or the check stopped half-way"
since=$1 domain=$2; bad() { echo "PROBLEM $*"; }
for s in arena2014 caddy; do
  systemctl is-active -q $s || bad "$s is not running"
  n=$(journalctl -u $s --since "@$since" -o cat --no-pager | grep -c 'Scheduled restart job'); [ "$n" = 0 ] || bad "$s stopped by itself $n times"
done
curl -s --max-time 10 http://127.0.0.1:1126/data | python3 -c '
import json, sys
def bad(t): print("PROBLEM", t)
try: d = json.load(sys.stdin)
except Exception as e: bad(f"the dashboard does not answer: {e}"); sys.exit()
print("version", d["version"], "up", round(d["upSeconds"]/3600, 1), "h,", len(d["online"]), "online,", len(d["searching"]), "searching,", len(d["games"]), "matches now,", d["finishedToday"], "ended in 24 h,", d["accounts"], "accounts, memory", d["memory"], "MB")
if d["machineFree"] < d["machineMemory"] * .1: bad("memory of the machine nearly full")
if d["diskFree"] < d["diskTotal"] * .1: bad("disk nearly full")
if d["cpu"] > .8: bad("processor busy: %d%%" % (d["cpu"] * 100))
if d["turnedAway"]: bad("connections turned away since the start: %d" % d["turnedAway"])
for g in d["games"]:
    if g["seconds"] > 3 * 3600 or "no answer" in g["stateOne"]: bad("a match hangs: turn %s, %d min" % (g["turn"], g["seconds"] / 60))'
days=$(( ($(date -d "$(echo | openssl s_client -connect 127.0.0.1:443 -servername $domain 2>/dev/null | openssl x509 -noout -enddate | cut -d= -f2)" +%s) - $(date +%s)) / 86400 )); [ "$days" -ge 10 ] || bad "the certificate of the website ends in $days days"
new=$(find /var/lib/arena2014 /var/backups -maxdepth 3 -name '*.tar.gz' -mtime -2 2>/dev/null | wc -l); [ "$new" -gt 0 ] || bad "no backup in the last two days"
log=$(journalctl -u arena2014 --since "@$since" -o cat --no-pager | sed -E 's/([0-9]{1,3}\.){3}[0-9]{1,3}/<address>/g; s#arena2014://[^ ]+#<invite>#g' | cut -c1-240)
grep -E ' (WRN|ERR|FTL) |Unhandled|Exception' <<<"$log" | grep -v 'OPEN TO THE NETWORK' | sort | uniq | head -30 | sed 's/^/PROBLEM log: /'
echo "-- log since $(date -d "@$since" '+%F %H:%M')"; grep -vE '\] util |: (deck|pick [0-9]|status)$|\[admin\]' <<<"$log" | tail -60
REMOTE
cat "$out"
if grep -q '^PROBLEM ssh' "$out"; then :; else echo "$now" > "$stamp"; fi
! grep -q '^PROBLEM' "$out"
