#!/usr/bin/env bash
# Puts the server that package.sh made on a machine where install.sh ran before. Not while someone plays or searches (--now: also then).
# usage: bash deploy.sh SSH-NAME [--now]
set -euo pipefail
[ $# -ge 1 ] || { echo "usage: bash deploy.sh SSH-NAME [--now]"; exit 2; }
cd "$(dirname "$0")/../.."; pack=Arena2014-build/own-server/arena-server-linux.tar.gz
if [ "${2:-}" != --now ]; then
  ssh -o BatchMode=yes "$1" 'systemctl is-active -q arena2014 || exit 0
    curl -s --max-time 10 http://127.0.0.1:1126/data | python3 -c "import json,sys; d=json.load(sys.stdin); sys.exit(bool(d[\"online\"] or d[\"searching\"] or d[\"games\"]))"' ||
    { echo "Somebody is playing (or the server does not say): not now."; exit 3; }
fi
scp -q "$pack" "$1:/root/"
# (the address and options it was installed with, from its own unit)
ssh -o BatchMode=yes "$1" 'set -e; cd /root; args=$(sed -n "s/^ExecStart=.* --host //p" /etc/systemd/system/arena2014.service); tar -xzf arena-server-linux.tar.gz
  bash arena-server/install.sh $args > /tmp/install.log 2>&1 || { tail -5 /tmp/install.log; exit 1; }
  rm -rf arena-server arena-server-linux.tar.gz /tmp/install.log
  for i in $(seq 40); do curl -s -o /dev/null http://127.0.0.1:1126/data && { echo "updated and running"; exit 0; }; sleep 0.5; done; echo "it does not come back"; exit 1'
