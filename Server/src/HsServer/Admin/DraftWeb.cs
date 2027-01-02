using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using HsServer.Net;

namespace HsServer.Admin;

/// <summary>
/// Local addition (not upstream OpenHS): the Arena draft as a web page, for players without the Windows launcher (Mac).
///   GET /                      the draft page (same commands and rules as the launcher's draft screen)
///   GET /draft?name=N&amp;cmd=C    one draft command, answered as text (ArenaServer.AnswerAsync)
///   GET /card?id=ID            a draft card's picture (CardPictures), signed in
///   GET /source                this program's source code as a zip (AGPL: for whoever plays on this server), signed in
/// A Mac opens it through its end of the tunnel, as http://127.0.0.1:1124. On the encrypted port itself (ServeSetupAsync):
///   GET /mac[?LOBBY]           the Mac setup script: bash &lt;(curl -fsSk --pinnedpubkey "sha256//KEY" https://HOST:1125/mac)
///   GET /files                 the client plugin and the Mono libraries the mod loader needs, as a zip (from this PC's game copy)
/// ponytail: hand-rolled GET-only HTTP, no keep-alive; swap for Kestrel if this ever grows.
/// </summary>
internal sealed class DraftWeb(ArenaServer arena, int port)
{
    public const int DefaultPort = 1124;
    private readonly CardPictures pictures = new(Path.Combine(Program.StateDir(Program.ProjectRoot()), "cards"));

    public async Task RunAsync(CancellationToken ct)
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, port);
        try { listener.Start(); }
        catch (SocketException e)
        {
            Log.Warn("arena", $"web draft port {port} unavailable ({e.Message}): Mac players can't set up or draft");
            return;
        }
        Log.Info("arena", $"web draft page on 127.0.0.1:{port} (Mac players)");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await listener.NextAsync(ct);
                _ = Task.Run(async () => { using (client) await ServeAsync(client.GetStream(), ArenaServer.AddressOf(client), ct); }, ct);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    /// <summary>"GET /mac" and "GET /files" on the encrypted port, for a Mac that is being set up.</summary>
    internal async Task ServeSetupAsync(Stream stream, string request, SecureDoor door, CancellationToken outer)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(outer);
        patience.CancelAfter(TimeSpan.FromSeconds(60));
        CancellationToken ct = patience.Token;
        using var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true);
        string host = "";
        for (int i = 0; i < 100 && await reader.ReadLineAsync(2000, ct) is { Length: > 0 } line; i++)
            if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) host = line[5..].Trim().Split(':')[0];
        string[] target = (request.Split(' ').ElementAtOrDefault(1) ?? "").Split('?', 2);
        string lobby = target.Length > 1 ? target[1] : "";
        if (target[0] == "/files")
        {
            // (18 MB for anyone who reaches the port: two at a time, the rest is told at once to come back)
            if (!Sending.Wait(0)) { await SendAsync(stream, "503 Service Unavailable", "text/plain", "busy: try again in a minute"u8.ToArray(), ct); return; }
            try { await SendAsync(stream, "200 OK", "application/zip", Packed(), ct); }
            finally { Sending.Release(); }
        }
        // the host name and the code go into a shell script: only an address or a plain host name, and a lobby code
        else if (target[0] == "/mac" && Regex.IsMatch(host, @"\A[A-Za-z0-9.\-]{1,100}\z") && Regex.IsMatch(lobby, @"\A[A-Z0-9]{0,5}\z"))
        {
            string script = MacScript.Replace("\r\n", "\n").Replace("__HOST__", host).Replace("__PORT__", door.Port.ToString()).Replace("__PIN__", door.Pin).Replace("__LOBBY__", lobby);
            await SendAsync(stream, "200 OK", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(script), ct);
            Log.Info("arena", "Mac setup script sent");
        }
        else await SendAsync(stream, "404 Not Found", "text/plain", "not found"u8.ToArray(), ct);
    }

    internal async Task ServeAsync(Stream stream, System.Net.IPAddress from, CancellationToken outer)
    {
        using (var patience = CancellationTokenSource.CreateLinkedTokenSource(outer))
        {
            patience.CancelAfter(TimeSpan.FromSeconds(30));
            CancellationToken ct = patience.Token;
            try
            {
                using var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true);
                string[] request = (await reader.ReadLineAsync(4000, ct) ?? "").Split(' ');
                string bearer = null, origin = null, host = null;
                int length = 0, headers = 0;
                for (string line; !string.IsNullOrEmpty(line = await reader.ReadLineAsync(8000, ct));)
                {
                    if (++headers > 100) throw new InvalidDataException("too many headers");
                    if (line.StartsWith("Authorization: Bearer ", StringComparison.OrdinalIgnoreCase)) bearer = line[22..].Trim();
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) int.TryParse(line[15..].Trim(), out length);
                    if (line.StartsWith("Origin:", StringComparison.OrdinalIgnoreCase)) origin = line[7..].Trim();
                    if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) host = line[5..].Trim();
                }
                static Dictionary<string, string> Form(string text) => text.Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
                    .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1].Replace('+', ' ')));
                if (request.Length < 2) return;
                string[] target = request[1].Split('?', 2);
                // POST /login, body name=..&password=..[&new=1 | &change=NEW PASSWORD]: "ok CREDENTIAL" or "error: ..." (the password never goes in a URL)
                if (request[0] == "POST" && target[0] == "/login" && length is > 0 and <= 2000)
                {
                    // a browser says which page posts: only this page may (another site open in the player's browser could
                    // otherwise try passwords or make accounts from here). curl (the Mac's Terminal) sends no Origin.
                    if (origin != null && origin != "http://" + host) { await SendAsync(stream, "403 Forbidden", "text/plain", "error: not from this page"u8.ToArray(), ct); return; }
                    char[] body = new char[length]; // ponytail: counts chars, the form is ASCII after URL-encoding
                    int got = await reader.ReadBlockAsync(body, ct);
                    var form = Form(new string(body, 0, got));
                    string answer = form.TryGetValue("change", out string changed)
                        ? arena.ChangePassword(form.GetValueOrDefault("name"), form.GetValueOrDefault("password"), changed, from)
                        : arena.SignIn(form.GetValueOrDefault("name"), form.ContainsKey("new"), form.GetValueOrDefault("password"), from);
                    await SendAsync(stream, "200 OK", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(answer), ct);
                    return;
                }
                if (request[0] != "GET") { await SendAsync(stream, "405 Method Not Allowed", "text/plain", "GET only"u8.ToArray(), ct); return; }

                var query = Form(target.Length > 1 ? target[1] : "");
                switch (target[0])
                {
                    case "/":
                        await SendAsync(stream, "200 OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(Page), ct);
                        break;
                    case "/draft":
                        // the credential comes in the Authorization header; a bare ?name= only works on a server for this PC alone
                        string text = await arena.AnswerAsync(bearer ?? query.GetValueOrDefault("name"), query.GetValueOrDefault("cmd"));
                        await SendAsync(stream, "200 OK", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text), ct);
                        break;
                    case "/card":
                        if (HsServer.Lobby.Logins.Required && !arena.Knows(bearer)) await SendAsync(stream, "403 Forbidden", "text/plain", "sign in first"u8.ToArray(), ct);
                        else if (await pictures.GetAsync(query.GetValueOrDefault("id"), ct) is { } png) await SendAsync(stream, "200 OK", "image/png", png, ct);
                        else await SendAsync(stream, "404 Not Found", "text/plain", "no picture"u8.ToArray(), ct);
                        break;
                    case "/source":
                        // (package.sh puts it next to the server; a server run from its repository has the source around it)
                        string source = Path.Combine(Program.ProjectRoot(), "Server", "source.zip");
                        if (HsServer.Lobby.Logins.Required && !arena.Knows(bearer)) await SendAsync(stream, "403 Forbidden", "text/plain", "sign in first"u8.ToArray(), ct);
                        else if (!File.Exists(source)) await SendAsync(stream, "404 Not Found", "text/plain", "This server runs from its source folder: ask its host for a copy."u8.ToArray(), ct);
                        else if (!Sending.Wait(0)) await SendAsync(stream, "503 Service Unavailable", "text/plain", "busy: try again in a minute"u8.ToArray(), ct);
                        else
                        {
                            // (its own time: 17 MB over a home connection can take minutes; the 30 s above are for the request)
                            using var slow = CancellationTokenSource.CreateLinkedTokenSource(outer);
                            slow.CancelAfter(TimeSpan.FromMinutes(10));
                            try { await SendAsync(stream, "200 OK", "application/zip", await File.ReadAllBytesAsync(source, ct), slow.Token); }
                            finally { Sending.Release(); }
                        }
                        break;
                    default:
                        await SendAsync(stream, "404 Not Found", "text/plain", "not found"u8.ToArray(), ct);
                        break;
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or SocketException or FileNotFoundException or DirectoryNotFoundException or UriFormatException or InvalidDataException)
            {
                Log.Warn("arena", "web draft request failed: " + e.Message);
            }
        }
    }

    internal static async Task SendAsync(Stream stream, string status, string type, byte[] body, CancellationToken ct)
    {
        string head = $"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\n" +
                      "X-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await stream.WriteAsync(body, ct);
    }

    // The plugin and the unstripped Mono libraries, taken from the modded game copy on this PC (the launcher put them there).
    // (made once: anyone who reaches the encrypted port may ask for it, and it is 18 MB)
    // (under a lock: the first requests after a start would each build their own. Not a Lazy: that keeps a failure for good)
    private static readonly SemaphoreSlim Sending = new(2);
    private static readonly object PackGate = new();
    private static byte[] packed;
    private static byte[] Packed() { lock (PackGate) return packed ??= ClientFiles(); }

    private static byte[] ClientFiles()
    {
        string bepInEx = Path.Combine(Program.GameDir(), "BepInEx");
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntryFromFile(Path.Combine(bepInEx, "plugins", "HsLocalServer.dll"), "BepInEx/plugins/HsLocalServer.dll");
            foreach (string file in Directory.GetFiles(Path.Combine(bepInEx, "unstripped_corlib")))
                zip.CreateEntryFromFile(file, "BepInEx/unstripped_corlib/" + Path.GetFileName(file));
        }
        return memory.ToArray();
    }

    internal const string MacScript = """
#!/bin/bash
# Arena 2014 on a Mac: makes a private copy of your installed Hearthstone that joins your friend's server.
# Nothing is changed in /Applications. Everything goes to ~/Arena2014 and one launcher on the Desktop.
# Free software under the GNU Affero General Public License 3, without warranty. Its source code: the link at the
# bottom of the draft page, once you are signed in.
set -e
HOST="__HOST__"
PORT="__PORT__"
PIN="__PIN__"
LOBBY="__LOBBY__"
SRC="/Applications/Hearthstone"
DIR="$HOME/Arena2014"
if [ ! -d "$SRC/Hearthstone.app" ]; then
  echo "Hearthstone is not in $SRC. Install it with Battle.net first, then run this line again."
  exit 1
fi
# the Mac's own Perl has what the encrypted connection needs; another one first in the PATH (Homebrew) may not
PERL=/usr/bin/perl
"$PERL" -MIO::Socket::SSL -e1 2>/dev/null || PERL=perl
if ! "$PERL" -MIO::Socket::SSL -e1 2>/dev/null; then
  echo "This Mac's Perl has no IO::Socket::SSL, which the encrypted connection needs."
  exit 1
fi
NAME="$(cat "$DIR/name" 2>/dev/null || true)"
while ! [[ "$NAME" =~ ^[A-Za-z0-9_-]{1,24}$ ]]; do
  read -r -p "Your player name (letters, digits, - and _): " NAME </dev/tty
done
mkdir -p "$DIR/game"
chmod 700 "$DIR"
echo "$NAME" > "$DIR/name"
echo "Copying Hearthstone (about 12 GB the first time, be patient)..."
rsync -a "$SRC/" "$DIR/game/"
echo "Getting the mod loader (BepInEx 5.4.23.6, from its GitHub releases)..."
curl -fsSL -o "$DIR/bepinex.zip" "https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.6/BepInEx_macos_universal_5.4.23.6.zip"
unzip -oq "$DIR/bepinex.zip" -d "$DIR/game"
echo "Getting the plugin from your friend's PC..."
curl -fsSk --pinnedpubkey "sha256//$PIN" -o "$DIR/plugin.zip" "https://$HOST:$PORT/files"
unzip -oq "$DIR/plugin.zip" -d "$DIR/game"
chmod +x "$DIR/game/run_bepinex.sh"
xattr -cr "$DIR/game" 2>/dev/null || true
# the copy is re-signed on this Mac, otherwise macOS refuses to load the mod loader into it
echo "Signing the copy for this Mac (a few minutes, with nothing to see)..."
codesign --force --deep --sign - "$DIR/game/Hearthstone.app" >/dev/null 2>&1 || echo "Note: re-signing the copy failed. If the game opens but does not connect, this is why."
# this Mac's end of the encrypted connection: the game and the browser talk to 127.0.0.1, this passes it on to the host
cat > "$DIR/tunnel.pl" <<'EOF'
use strict; use warnings;
use Digest::SHA 'sha256_base64'; use IO::Select; use IO::Socket::INET; use IO::Socket::SSL;
my ($host, $port, $pin) = @ARGV;
$SIG{CHLD} = 'IGNORE'; $SIG{PIPE} = 'IGNORE';
my %service = (1119 => 'lobby', 3724 => 'game', 1122 => 'shop', 1124 => 'web');
my (%name, @listen);
for my $p (sort keys %service) {
  my $l = IO::Socket::INET->new(LocalAddr => '127.0.0.1', LocalPort => $p, Listen => 16, ReuseAddr => 1)
    or die "port $p on this Mac is in use: is Arena 2014 already open?\n";
  $name{$l} = $service{$p}; push @listen, $l;
}
my $any = IO::Select->new(@listen);
while (1) {
  for my $l ($any->can_read) {
    my $c = $l->accept or next;
    if (fork) { close $c; next }
    close $_ for @listen;
    my $s = IO::Socket::SSL->new(PeerAddr => $host, PeerPort => $port, Timeout => 15, SSL_verify_mode => SSL_VERIFY_NONE)
      or do { warn "no connection to the host: $SSL_ERROR\n"; exit };
    # nobody vouches for the host's certificate: only a server with the key from the invite gets anything
    sha256_base64(Net::SSLeay::X509_get_X509_PUBKEY($s->peer_certificate)) . '=' eq $pin
      or do { warn "the server at $host is not the one that made this invite\n"; exit };
    print $s "arena1 $name{$l}\n";
    $s->blocking(0); $c->blocking(0);
    my %other = ($s => $c, $c => $s); my %out = ($s => '', $c => ''); my $end = 0;
    until ($end) {
      my $r = IO::Select->new(grep { length $out{$other{$_}} < 1 << 20 } $s, $c);
      my $w = IO::Select->new(grep { length $out{$_} } $s, $c);
      IO::Select->select($r, $w, undef, 30) unless $s->pending;
      for my $from ($s, $c) {
        next if length $out{$other{$from}} >= 1 << 20;
        my $n = sysread($from, my $data, 16384);
        if ($n) { $out{$other{$from}} .= $data }
        elsif (defined $n) { $end = 1 }
        elsif (!$!{EAGAIN} && !$!{EWOULDBLOCK} && !($from == $s && ($SSL_ERROR == SSL_WANT_READ || $SSL_ERROR == SSL_WANT_WRITE))) { $end = 1 }
      }
      for my $to ($s, $c) {
        next unless length $out{$to};
        my $n = syswrite($to, $out{$to}, 16384);
        substr($out{$to}, 0, $n) = '' if $n;
      }
    }
    # what was still on its way when one side closed
    for my $to ($s, $c) { $to->blocking(1); while (length $out{$to}) { my $n = syswrite($to, $out{$to}) or last; substr($out{$to}, 0, $n) = '' } }
    exit;
  }
}
EOF
cat > "$DIR/Arena 2014.command" <<EOF
#!/bin/bash
cd "$DIR/game"
umask 077
"$PERL" "$DIR/tunnel.pl" "$HOST" "$PORT" "$PIN" &
TUNNEL=\$!
trap 'kill \$TUNNEL 2>/dev/null' EXIT
sleep 1
kill -0 \$TUNNEL 2>/dev/null || exit 1
WEB="http://127.0.0.1:1124"
CRED="$DIR/credential"
LOBBY="\${1-$LOBBY}"
if ! curl -sS -o /dev/null --max-time 20 "\$WEB/"; then
  echo "Your friend's server does not answer. Start this again when their Arena 2014 is open and hosting."
  exit 1
fi
open "\$WEB/?name=$NAME&lobby=\$LOBBY"
# the game signs in with a credential from the server, kept in a file only you can read; the password is not stored
until [ -s "\$CRED" ] && [[ "\$(curl -sS -H @"\$CRED" "\$WEB/draft?cmd=rating")" == rating* ]]; do
  echo "No account yet? Create it on the page that just opened, then type its password here."
  read -r -s -p "Password for $NAME: " PASS </dev/tty; echo
  REPLY=\$(printf %s "\$PASS" | curl -sS --data-urlencode "name=$NAME" --data-urlencode password@- "\$WEB/login" || echo "error: the server did not answer")
  if [[ "\$REPLY" == ok\ * ]]; then echo "Authorization: Bearer \${REPLY#ok }" > "\$CRED"; else echo "\$REPLY"; fi
  [[ "\$REPLY" == *"did not answer" ]] && exit 1 # (not a wrong password: asking again would not help)
done
while true; do
  read -r -p "Deck drafted on the page? Press Return to play (or close this window to stop). " _ </dev/tty
  if [[ "\$(curl -sS -H @"\$CRED" "\$WEB/draft?cmd=status")" != *"deck ready"* ]]; then echo "Your deck is not finished yet."; continue; fi
  HS_LOCAL_SERVER=1 HS_LOCAL_SERVER_HOST=127.0.0.1 HS_LOCAL_AUTOPLAY=1 HS_LOCAL_SERVER_ACCOUNT="\$(sed 's/^Authorization: Bearer //' "\$CRED")" \
    ./run_bepinex.sh Hearthstone.app --doorstop-mono-dll-search-path-override "$DIR/game/BepInEx/unstripped_corlib" -launch
done
EOF
chmod +x "$DIR/Arena 2014.command"
# (the copy is done by now: a Desktop that macOS does not let Terminal write to must not undo it)
if cp "$DIR/Arena 2014.command" "$HOME/Desktop/"; then echo "Done. From now on, double-click \"Arena 2014\" on your Desktop."
else echo "Done, but the launcher could not be put on your Desktop. Start it from $DIR/Arena 2014.command"; fi
exec "$DIR/Arena 2014.command"
""";

    private const string Page = """
<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Arena 2014</title>
<style>
  body{margin:0;background:#16120f;color:#f0e8da;font:16px/1.5 -apple-system,"Segoe UI",sans-serif}
  main{max-width:980px;margin:0 auto;padding:28px 20px}
  h1{color:#f0c45c;margin:0 0 4px;font-size:30px} #sub{color:#a89c8c;margin:0 0 20px}
  #cards{display:flex;gap:18px;justify-content:center;flex-wrap:wrap;min-height:20px}
  #cards button{background:#261f19;border:2px solid #544638;border-radius:14px;padding:10px;cursor:pointer;color:inherit;width:280px;font:inherit}
  #cards button:hover,#cards button:focus{border-color:#f0c45c;outline:none}
  #cards img{width:256px;display:block;margin:0 auto} #cards span{display:block;padding:6px 4px;font-size:14px;color:#a89c8c}
  #msg{white-space:pre-wrap;background:#261f19;border-radius:14px;padding:18px;margin:18px 0}
  #msg:empty{display:none}
  .row{display:flex;gap:10px;margin:18px 0;flex-wrap:wrap}
  .row button{background:#3a3027;color:#f0e8da;border:1px solid #544638;border-radius:10px;padding:10px 18px;font:inherit;cursor:pointer}
  .row button:hover{border-color:#f0c45c} [hidden]{display:none!important}
  .row input{background:#3a3027;color:#f0e8da;border:1px solid #544638;border-radius:10px;padding:10px;font:inherit;width:90px;text-transform:uppercase}
  #sign input,#change input{width:200px;text-transform:none}
  #change{margin:28px 0 0;color:#a89c8c} #change summary{cursor:pointer}
  #lobby,#rating{color:#a89c8c;margin:0}
  #ladder{white-space:pre-wrap;font-size:14px;margin:8px 0 0}
  #deck{white-space:pre-wrap;background:#261f19;border-radius:14px;padding:14px 18px;columns:2;font-size:14px;margin:0}
  #licence{color:#a89c8c;font-size:13px;margin:28px 0 0} #licence a{color:inherit}
</style></head><body><main>
<h1 id="head">Arena 2014</h1><p id="sub"></p>
<form id="sign" class="row" hidden><input id="uname" placeholder="Name" maxlength="24" autocomplete="username" aria-label="Name"><input id="upass" type="password" placeholder="Password (8 or more)" maxlength="100" autocomplete="current-password" aria-label="Password"><button id="signin">Sign in</button><button id="signup" type="button">Create account</button></form>
<div id="cards"></div>
<div id="msg"></div>
<div class="row"><button id="start">New run</button><button id="auto">Auto-draft the rest</button><button id="retire">Retire this run</button></div>
<h3>Friendly lobby</h3><p id="lobby"></p>
<div class="row"><button id="lcreate">Create lobby</button><input id="lcode" placeholder="CODE" maxlength="5" aria-label="Lobby code"><button id="ljoin">Join</button><button id="lleave">Leave lobby</button></div>
<h3>Rating</h3><p id="rating"></p><div id="ladder"></div>
<h3 id="deckTitle"></h3><div id="deck"></div>
<details id="change"><summary>Change password</summary><form id="changeForm" class="row"><input id="oldpass" type="password" placeholder="Password now" maxlength="100" autocomplete="current-password" aria-label="Password now"><input id="newpass" type="password" placeholder="New (8 or more)" maxlength="100" autocomplete="new-password" aria-label="New password"><button>Change</button></form><p id="changed" role="status"></p></details>
<p id="licence">Arena 2014 is free software under the GNU Affero General Public License 3, without warranty. <a id="source" href="#">Download its source code</a></p>
</main><script>
const $ = id => document.getElementById(id);
const query = new URLSearchParams(location.search);
let name = query.get('name') || localStorage.getItem('name') || '';
// the credential the server gave at sign-in (kept in this browser; the password is not)
let cred = localStorage.getItem('cred') || '';
if (name && cred.split('.')[0].toLowerCase() !== name.toLowerCase()) cred = '';
$('uname').value = name;
const title = w => w.charAt(0) + w.slice(1).toLowerCase();
const auth = () => cred ? { Authorization: 'Bearer ' + cred } : {};
async function ask(cmd) {
  const reply = await fetch('/draft?cmd=' + encodeURIComponent(cmd) + (cred ? '' : '&name=' + encodeURIComponent(name)),
    { cache: 'no-store', headers: auth() });
  return reply.text();
}
// a card's picture, from the host's server (fetched, not linked: an <img> could not send the sign-in)
const pictures = {};
async function picture(id) {
  if (pictures[id]) return pictures[id];
  const reply = await fetch('/card?id=' + encodeURIComponent(id), { headers: auth() });
  if (!reply.ok) throw new Error(reply.status);
  return pictures[id] = URL.createObjectURL(await reply.blob());
}
async function sign(create) {
  const body = new URLSearchParams({ name: $('uname').value.trim(), password: $('upass').value });
  if (create) body.set('new', '1');
  let text;
  try { text = await (await fetch('/login', { method: 'POST', body })).text(); } catch (e) { text = 'error: the server did not answer'; }
  if (!text.startsWith('ok ')) { $('sub').textContent = text.replace(/^error: /, ''); return; }
  cred = text.slice(3); name = cred.split('.')[0];
  localStorage.setItem('cred', cred); localStorage.setItem('name', name);
  $('upass').value = ''; go('status'); lobby(/^[A-Z0-9]{5}$/.test(invited) ? 'open ' + invited : '');
}
$('sign').onsubmit = e => { e.preventDefault(); sign(false); };
$('signup').onclick = () => sign(true);
// a new password: the credentials other devices have stop working
$('changeForm').onsubmit = async e => {
  e.preventDefault();
  let text;
  try { text = await (await fetch('/login', { method: 'POST', body: new URLSearchParams({ name, password: $('oldpass').value, change: $('newpass').value }) })).text(); }
  catch (x) { text = 'error: the server did not answer'; }
  if (text.startsWith('ok ')) { cred = text.slice(3); localStorage.setItem('cred', cred); $('oldpass').value = $('newpass').value = ''; }
  $('changed').textContent = text.startsWith('ok ') ? 'Password changed. Sign in again on your other devices and in the launcher.' : text.replace(/^error: /, '');
};
// rating from games against other players in the open queue, and the best ten
async function rating() {
  try {
    const mine = await ask('rating'), top = await ask('ladder'), bad = /^error/.test(mine);
    $('rating').textContent = bad ? '' : mine; $('ladder').textContent = bad || /^(error|no rated)/.test(top) ? '' : top;
  } catch (e) { }
}
let busy = false; // (a second click on a card would pick from the next three, unseen)
async function go(cmd) {
  if (busy) return;
  busy = true;
  rating();
  try { show(await ask(cmd), await ask('deck')); }
  catch (e) { $('head').textContent = 'The server did not answer'; $('sub').textContent = 'Is your friend still hosting?'; }
  finally { setTimeout(() => busy = false, 400); } // (nor right after: the next three have only just appeared)
}
function show(text, list) {
  const choices = [...text.matchAll(/^\s*([123])\)\s*(.+?)\s*$/gm)].map(m => m[2]);
  const picking = choices.length === 3;
  const pick = text.match(/pick (\d+) of 30 \((\w+)\)/), ready = text.match(/deck ready \((\w+), 30 cards\), record (\d+)-(\d+)/),
        over = text.match(/run is over at (\d+)-(\d+)/);
  const cards = $('cards'); cards.replaceChildren();
  choices.forEach((line, i) => {
    const at = line.lastIndexOf('@'), id = at < 0 ? '' : line.slice(at + 1).trim(), label = (at < 0 ? line : line.slice(0, at)).trim();
    const button = document.createElement('button'), img = document.createElement('img'), span = document.createElement('span');
    img.hidden = true; img.alt = ''; // (its text is below it, also when there is no picture)
    picture(id).then(url => { img.src = url; img.hidden = false; }, () => img.remove());
    span.textContent = label;
    button.append(img, span);
    button.onclick = () => go('pick ' + (i + 1));
    cards.append(button);
  });
  const lines = (ready || pick) ? list.split('\n').filter(l => /^\s*\d+x /.test(l)) : [];
  const total = lines.reduce((n, l) => n + parseInt(l), 0);
  $('deck').textContent = lines.map(l => l.trim()).join('\n'); $('deck').hidden = !lines.length;
  $('deckTitle').textContent = lines.length ? 'Your deck  ' + total + '/30' : '';
  const open = picking || !!ready;
  const signIn = /^error: (sign in first|that player name)/.test(text);
  $('sign').hidden = !signIn; $('change').hidden = signIn || !cred;
  $('start').hidden = open || signIn; $('auto').hidden = !!ready || !open; $('retire').hidden = !open;
  let msg = '';
  if (signIn) {
    $('head').textContent = 'Sign in'; $('sub').textContent = 'Your name and password, or create an account. Use a password you use nowhere else.';
  } else if (ready) {
    $('head').textContent = 'Your ' + title(ready[1]) + ' deck is ready';
    $('sub').textContent = 'Record ' + ready[2] + ' wins, ' + ready[3] + ' losses. Three losses end the run.';
    msg = 'Go back to the Terminal window and press Return: the game opens and goes straight to your starting hand.\n\n' +
          'In a lobby you wait for your friend. Without one, you get the nearest player: the game searches until someone comes.\n' +
          'For the next match, press Play in the game.';
  } else if (picking && pick) {
    $('head').textContent = 'Pick ' + pick[1] + ' of 30'; $('sub').textContent = title(pick[2]) + '. Click the card you want.';
  } else if (picking) {
    $('head').textContent = 'Choose your hero'; $('sub').textContent = 'Your deck is drafted from this class and the neutral cards.';
  } else if (over) {
    $('head').textContent = 'Run over: ' + over[1] + ' wins, ' + over[2] + ' losses'; $('sub').textContent = 'That deck is gone. Start a new run to play again.';
  } else if (/^error/i.test(text)) {
    $('head').textContent = 'Something went wrong'; $('sub').textContent = text.trim();
  } else {
    $('head').textContent = 'No run yet'; $('sub').textContent = 'Start a new run: pick a hero, then 30 cards.';
  }
  $('msg').textContent = msg;
}
$('start').onclick = () => go('start');
$('auto').onclick = () => go('auto');
$('retire').onclick = () => { if (confirm('Retire this run? The deck is deleted.')) go('retire'); };
// friendly lobby: two players who share a code are only matched with each other
async function lobby(cmd) {
  try { showLobby(await ask('lobby' + (cmd ? ' ' + cmd : ''))); } catch (e) { }
}
function showLobby(text) {
  const inLobby = /^lobby /.test(text);
  $('lobby').textContent = text.replace(/^error: /, '');
  $('lcreate').hidden = $('lcode').hidden = $('ljoin').hidden = inLobby;
  $('lleave').hidden = !inLobby;
}
$('source').onclick = async e => { // (a plain link could not send the sign-in)
  e.preventDefault();
  try {
    const reply = await fetch('/source', { headers: auth() });
    if (!reply.ok) throw new Error(await reply.text());
    const link = document.createElement('a');
    link.href = URL.createObjectURL(await reply.blob()); link.download = 'arena2014-source.zip'; link.click();
  } catch (err) { $('licence').append(' Not downloaded: ' + err.message + '.'); }
};
$('lcreate').onclick = () => lobby('create');
$('ljoin').onclick = () => { if ($('lcode').value.trim()) lobby('join ' + $('lcode').value.trim()); };
$('lleave').onclick = () => lobby('leave');
setInterval(() => { if (!$('lleave').hidden) lobby(''); }, 4000); // see the friend arrive
go('status');
const invited = (query.get('lobby') || '').toUpperCase(); // an invite's lobby, once signed in
lobby(cred && /^[A-Z0-9]{5}$/.test(invited) ? 'open ' + invited : '');
</script></body></html>
""";
}
