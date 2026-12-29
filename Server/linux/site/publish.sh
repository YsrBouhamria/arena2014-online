#!/usr/bin/env bash
# Puts the website (this page, the source) on the server's machine. The launcher comes from the GitHub release of this version, which
# has to be there first: Launcher/package.sh, gh release create vVERSION Arena2014-build/Arena2014.exe, then this.
# usage: Server/linux/site/publish.sh SSH-NAME SITE-NAME [OLD-NAME...]     SITE-NAME = a domain that points there; without one,
#        1-2-3-4.sslip.io works for the address 1.2.3.4 (Caddy gets the certificates by itself). Old names lead to the site.
set -euo pipefail
cd "$(dirname "$0")/../../.."
[ $# -ge 2 ] || { sed -n 2,6p "$0"; exit 1; }
for name in "${@:2}"; do [[ "$name" =~ ^[a-z0-9.-]+$ ]] || { echo "Not a site name: $name"; exit 1; }; done
exe=Arena2014-build/Arena2014.exe
[ -s Launcher/online.txt ] && [ "$exe" -nt Launcher/online.txt ] || { echo "Launcher/online.txt first, then Launcher/package.sh"; exit 1; }
out="$(mktemp -d)"; trap 'rm -rf "$out"' EXIT
cp Server/source.zip "$out/source.zip"
version="$(sed -nE 's#.*<Version>(.*)</Version>.*#\1#p' Server/Version.props)"
game="$(ls -d Server/data/dbf-* | sed -E 's#.*/dbf-([0-9.]+).*#\1#' | sort -V | tail -1)"
sha="$(sha256sum "$exe" | cut -d' ' -f1)"
repo="$(git remote get-url origin | sed -E 's#^.*github\.com[:/]##; s#\.git$##')"
link="https://github.com/$repo/releases/download/v$version/Arena2014.exe"
[ "$(curl -sfL "$link" | sha256sum | cut -d' ' -f1)" = "$sha" ] || { echo "The release v$version does not have this Arena2014.exe: $link"; exit 1; }
sed -e "s#{{EXE}}#$link#; s/{{VERSION}}/$version/; s/{{GAME}}/$game/; s/{{SHA}}/$sha/; s/{{SIZE}}/$(( $(stat -c %s "$exe") / 1000000 ))/" Server/linux/site/index.html > "$out/index.html"
cat > "$out/Caddyfile" <<EOF
{
	admin off
	servers {
		protocols h1 h2
	}
}
$2 {
	root * /var/www/arena2014
	encode gzip
	header {
		Content-Security-Policy "default-src 'none'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'"
		X-Content-Type-Options nosniff
		Referrer-Policy no-referrer
		X-Robots-Tag "noindex, nofollow"
		-Server
	}
	redir /Arena2014.exe $link
	file_server
}
http:// {
	redir https://$2{uri}
}
EOF
for old in "${@:3}"; do printf '%s {\n\tredir https://%s{uri}\n}\n' "$old" "$2" >> "$out/Caddyfile"; done
ssh "$1" 'rm -rf /root/site && mkdir /root/site'
scp -q "$out"/* "$1:/root/site/"
ssh "$1" 'set -e
command -v caddy >/dev/null || { export DEBIAN_FRONTEND=noninteractive; apt-get -qq update; apt-get -qq install -y caddy >/dev/null; }
install -m 644 /root/site/Caddyfile /etc/caddy/Caddyfile; rm /root/site/Caddyfile
caddy validate --config /etc/caddy/Caddyfile --adapter caddyfile >/dev/null 2>&1 || { echo "Caddy does not take the configuration"; exit 1; }
chmod 755 /root/site; chmod 644 /root/site/*
mkdir -p /var/www; rm -rf /var/www/arena2014.old; [ ! -d /var/www/arena2014 ] || mv /var/www/arena2014 /var/www/arena2014.old
mv /root/site /var/www/arena2014; rm -rf /var/www/arena2014.old
if ufw status | grep -q "Status: active"; then ufw allow 80/tcp >/dev/null; ufw allow 443/tcp >/dev/null; fi
systemctl enable -q caddy; systemctl restart caddy'
echo "https://$2  (version $version, game $game)"
