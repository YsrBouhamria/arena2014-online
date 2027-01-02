#!/usr/bin/env bash
# Installs the Arena 2014 server on this Linux machine (x64, systemd), or updates it. It starts with the machine, starts again
# when it stops, and its accounts, key, runs and ratings are backed up every day.
# usage: sudo bash install.sh ADDRESS [more options for `HsServer serve`]      ADDRESS = this machine's public IP address
# Keep other people's logins off this machine: any of them can use arena2014-admin.
# Afterwards: arena2014-admin account list | account ban NAME | account unban NAME | account password NAME
#             sudo arena2014-restore [BACKUP FILE]       lists the backups, or puts one back
#             The dashboard: dashboard.cmd on your PC (it is on 127.0.0.1:1126 here, closed to the outside)
set -euo pipefail
[ "$(id -u)" = 0 ] || { echo "Run it with sudo."; exit 1; }
[ $# -ge 1 ] || { echo "usage: sudo bash install.sh ADDRESS"; exit 1; }
here="$(cd "$(dirname "$0")" && pwd)"
[ -f "$here/app/Server/run/HsServer.dll" ] || { echo "The server is not next to this script: unpack arena-server-linux.tar.gz whole."; exit 1; }

# .NET 9 from Microsoft, checked, in a folder of its own
net=dotnet-runtime-9.0.23-linux-x64.tar.gz
sum=6a80895a9f43d36ff95ee79103b6006d803d2aae9d82c6df14962e6ad2e7f8843bf31b9440baa9d44a3d931b805698d3944f8a5573dac2f33e339a55cf2cd370
if [ ! -f "/opt/arena2014/$net.done" ]; then
  [ -f "$here/$net" ] || curl -fsSL -o "$here/$net" "https://builds.dotnet.microsoft.com/dotnet/Runtime/9.0.23/$net"
  echo "$sum  $here/$net" | sha512sum -c --quiet
  rm -rf /opt/arena2014/dotnet; mkdir -p /opt/arena2014/dotnet
  tar --no-same-owner -xzf "$here/$net" -C /opt/arena2014/dotnet
  touch "/opt/arena2014/$net.done"
fi

id arena2014 >/dev/null 2>&1 || useradd --system --home-dir /var/lib/arena2014 --shell /usr/sbin/nologin arena2014
systemctl stop arena2014 2>/dev/null || true
# (the program belongs to root: the server cannot change itself)
rm -rf /opt/arena2014/app
cp -r "$here/app" /opt/arena2014/app
chown -R root:root /opt/arena2014
chmod -R u=rwX,go=rX /opt/arena2014

cat > /etc/systemd/system/arena2014.service <<UNIT
[Unit]
Description=Arena 2014 server
After=network-online.target
Wants=network-online.target
StartLimitIntervalSec=0

[Service]
User=arena2014
Environment=HS_MANAGED=/opt/arena2014/app/game DOTNET_NOLOGO=1
ExecStart=/opt/arena2014/dotnet/dotnet /opt/arena2014/app/Server/run/HsServer.dll serve --rules sabber --engine --no-recording --state /var/lib/arena2014 --dashboard-port 1126 --host $*
StateDirectory=arena2014
StateDirectoryMode=0700
UMask=0077
Restart=always
RestartSec=2
NoNewPrivileges=yes
ProtectSystem=strict
ProtectHome=yes
PrivateTmp=yes
PrivateDevices=yes

[Install]
WantedBy=multi-user.target
UNIT

# Every day, the last 14 kept, on this machine: against a mistake or a broken file. A lost machine needs a copy elsewhere.
cat > /opt/arena2014/backup.sh <<'BACKUP'
#!/bin/bash
# (door.pfx and accounts*/login.key are in it: whoever has a backup can pose as the server. Readable by root only)
set -euo pipefail
umask 077
mkdir -p /var/backups/arena2014
file="/var/backups/arena2014/arena-$(date +%Y%m%d-%H%M%S).tar.gz"
# (1 = a file changed while it was read: the next backup has it whole)
tar -czf "$file.part" -C /var/lib/arena2014 --exclude=./cards --exclude=./games . || [ $? = 1 ]
mv "$file.part" "$file"
ls -1 /var/backups/arena2014/arena-*.tar.gz | head -n -14 | xargs -r rm --
BACKUP
cat > /etc/systemd/system/arena2014-backup.service <<'UNIT'
[Unit]
Description=Backup of the Arena 2014 server

[Service]
Type=oneshot
ExecStart=/bin/bash /opt/arena2014/backup.sh
UNIT
cat > /etc/systemd/system/arena2014-backup.timer <<'UNIT'
[Unit]
Description=Daily backup of the Arena 2014 server

[Timer]
OnCalendar=daily
Persistent=true

[Install]
WantedBy=timers.target
UNIT

cat > /usr/local/bin/arena2014-admin <<'ADMIN'
#!/bin/bash
# (only with the server running: without it the command would look for the accounts in the wrong place)
systemctl is-active -q arena2014 || { echo "The server is not running: sudo systemctl start arena2014"; exit 1; }
port="$(systemctl show arena2014 -p ExecStart --value | grep -oP -- '--admin-port \K[0-9]+' || echo 1121)"
HS_MANAGED=/opt/arena2014/app/game exec /opt/arena2014/dotnet/dotnet /opt/arena2014/app/Server/run/HsServer.dll admin --port "$port" "$@"
ADMIN
cat > /usr/local/bin/arena2014-restore <<'RESTORE'
#!/bin/bash
# What is there now is kept beside it, as /var/lib/arena2014.before-DATE.
set -euo pipefail
[ "$(id -u)" = 0 ] || { echo "Run it with sudo."; exit 1; }
[ $# = 1 ] || { ls -1 /var/backups/arena2014/arena-*.tar.gz; echo "usage: sudo arena2014-restore BACKUP FILE"; exit 1; }
tar -tzf "$1" ./door.pfx >/dev/null || { echo "That is not a backup of the server."; exit 1; }
systemctl stop arena2014
mv /var/lib/arena2014 "/var/lib/arena2014.before-$(date +%Y%m%d-%H%M%S)"
install -d -m 700 -o arena2014 -g arena2014 /var/lib/arena2014
tar -xzf "$1" -C /var/lib/arena2014
chown -R arena2014:arena2014 /var/lib/arena2014
systemctl start arena2014
echo "Restored from $1."
RESTORE
chmod 755 /usr/local/bin/arena2014-admin /usr/local/bin/arena2014-restore

if command -v ufw >/dev/null && ufw status | grep -q "Status: active"; then ufw allow 1125/tcp; fi
systemctl daemon-reload
started="$(date '+%Y-%m-%d %H:%M:%S')"
systemctl enable -q arena2014 arena2014-backup.timer
systemctl restart arena2014 arena2014-backup.timer
for _ in $(seq 60); do
  invite="$(journalctl -u arena2014 --since "$started" -o cat | grep -oE 'arena2014://[^ ]+' | tail -1 || true)"
  [ -n "$invite" ] && { printf '\nThe server runs. For "Play online": put this line into Launcher/online.txt and run Launcher/package.sh\n\n%s\n\n' "$invite"; exit 0; }
  sleep 1
done
echo "The server did not start:"; journalctl -u arena2014 --since "$started" -o cat | tail -20; exit 1
