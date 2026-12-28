using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace HsServer.Admin;

/// <summary>
/// Local addition (not upstream OpenHS): the Arena draft as a web page, for players without the Windows launcher (Mac).
///   GET /                      the draft page (same commands and rules as the launcher's draft screen)
///   GET /draft?name=N&amp;cmd=C    one draft command, answered as text (ArenaServer.AnswerAsync)
///   GET /mac                   the Mac setup script: bash &lt;(curl -fsS http://HOST:1124/mac)
///   GET /files                 the client plugin and the Mono libraries the mod loader needs, as a zip (from this PC's game copy)
/// Listens where the lobby does. ponytail: hand-rolled GET-only HTTP, no keep-alive; swap for Kestrel if this ever grows.
/// </summary>
internal sealed class DraftWeb(ArenaServer arena, int port)
{
    public const int DefaultPort = 1124;

    public async Task RunAsync(CancellationToken ct)
    {
        var listener = new TcpListener(Program.BindAddress, port);
        try { listener.Start(); }
        catch (SocketException e)
        {
            Log.Warn("arena", $"web draft port {port} unavailable ({e.Message}): Mac players can't set up or draft");
            return;
        }
        Log.Info("arena", $"web draft page on {Program.BindAddress}:{port} (Mac players)");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => ServeAsync(client, ct), ct);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = client.SendTimeout = 15000;
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true);
                string[] request = (await reader.ReadLineAsync(ct) ?? "").Split(' ');
                string host = "", bearer = null;
                int length = 0;
                for (string line; !string.IsNullOrEmpty(line = await reader.ReadLineAsync(ct));)
                {
                    if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) host = line[5..].Trim().Split(':')[0];
                    if (line.StartsWith("Authorization: Bearer ", StringComparison.OrdinalIgnoreCase)) bearer = line[22..].Trim();
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) int.TryParse(line[15..].Trim(), out length);
                }
                static Dictionary<string, string> Form(string text) => text.Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
                    .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1].Replace('+', ' ')));
                if (request.Length < 2) return;
                string[] target = request[1].Split('?', 2);
                // POST /login, body name=..&password=..[&new=1 | &change=NEW PASSWORD]: "ok CREDENTIAL" or "error: ..." (the password never goes in a URL)
                if (request[0] == "POST" && target[0] == "/login" && length is > 0 and <= 2000)
                {
                    char[] body = new char[length]; // ponytail: counts chars, the form is ASCII after URL-encoding
                    int got = await reader.ReadBlockAsync(body, ct);
                    var form = Form(new string(body, 0, got));
                    string answer = form.TryGetValue("change", out string changed)
                        ? arena.ChangePassword(form.GetValueOrDefault("name"), form.GetValueOrDefault("password"), changed, ArenaServer.AddressOf(client))
                        : arena.SignIn(form.GetValueOrDefault("name"), form.ContainsKey("new"), form.GetValueOrDefault("password"), ArenaServer.AddressOf(client));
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
                    case "/mac":
                        // the host name goes into a shell script: only an address or a plain host name
                        if (!Regex.IsMatch(host, @"^[A-Za-z0-9.\-]{1,100}$")) { await SendAsync(stream, "400 Bad Request", "text/plain", "bad host"u8.ToArray(), ct); break; }
                        await SendAsync(stream, "200 OK", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(MacScript.Replace("__HOST__", host).Replace("\r\n", "\n")), ct);
                        Log.Info("arena", "Mac setup script sent");
                        break;
                    case "/files":
                        await SendAsync(stream, "200 OK", "application/zip", ClientFiles(), ct);
                        break;
                    default:
                        await SendAsync(stream, "404 Not Found", "text/plain", "not found"u8.ToArray(), ct);
                        break;
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or SocketException or FileNotFoundException or DirectoryNotFoundException or UriFormatException)
            {
                Log.Warn("arena", "web draft request failed: " + e.Message);
            }
        }
    }

    private static async Task SendAsync(NetworkStream stream, string status, string type, byte[] body, CancellationToken ct)
    {
        string head = $"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await stream.WriteAsync(body, ct);
    }

    // The plugin and the unstripped Mono libraries, taken from the modded game copy on this PC (the launcher put them there).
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

    private const string MacScript = """
#!/bin/bash
# Arena 2014 on a Mac: makes a private copy of your installed Hearthstone that joins your friend's server.
# Nothing is changed in /Applications. Everything goes to ~/Arena2014 and one launcher on the Desktop.
set -e
HOST="__HOST__"
SRC="/Applications/Hearthstone"
DIR="$HOME/Arena2014"
if [ ! -d "$SRC/Hearthstone.app" ]; then
  echo "Hearthstone is not in $SRC. Install it with Battle.net first, then run this line again."
  exit 1
fi
NAME=""
while ! [[ "$NAME" =~ ^[A-Za-z0-9_-]{1,24}$ ]]; do
  read -r -p "Your player name (letters, digits, - and _): " NAME </dev/tty
done
mkdir -p "$DIR/game"
echo "Copying Hearthstone (about 12 GB the first time, be patient)..."
rsync -a "$SRC/" "$DIR/game/"
echo "Getting the mod loader (BepInEx 5.4.23.6, from its GitHub releases)..."
curl -fsSL -o "$DIR/bepinex.zip" "https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.6/BepInEx_macos_universal_5.4.23.6.zip"
unzip -oq "$DIR/bepinex.zip" -d "$DIR/game"
echo "Getting the plugin from your friend's PC..."
curl -fsS -o "$DIR/plugin.zip" "http://$HOST:1124/files"
unzip -oq "$DIR/plugin.zip" -d "$DIR/game"
chmod +x "$DIR/game/run_bepinex.sh"
xattr -cr "$DIR/game" 2>/dev/null || true
# the copy is re-signed on this Mac, otherwise macOS refuses to load the mod loader into it
codesign --force --deep --sign - "$DIR/game/Hearthstone.app" >/dev/null 2>&1 || echo "Note: re-signing the copy failed. If the game opens but does not connect, this is why."
cat > "$HOME/Desktop/Arena 2014.command" <<EOF
#!/bin/bash
cd "$DIR/game"
open "http://$HOST:1124/?name=$NAME"
# the game signs in with a credential from the server; the password is asked here and not stored
CRED=""
until [[ "\$CRED" == ok\ * ]]; do
  [ -n "\$CRED" ] && echo "\$CRED"
  echo "No account yet? Create it on the page that just opened, then type its password here."
  read -r -s -p "Password for $NAME: " PASS </dev/tty; echo
  CRED=\$(curl -sS --data-urlencode "name=$NAME" --data-urlencode "password=\$PASS" "http://$HOST:1124/login" || echo "error: the server did not answer")
done
export HS_LOCAL_SERVER=1 HS_LOCAL_SERVER_HOST="$HOST" HS_LOCAL_SERVER_ACCOUNT="\${CRED#ok }"
exec ./run_bepinex.sh Hearthstone.app --doorstop-mono-dll-search-path-override "$DIR/game/BepInEx/unstripped_corlib" -launch
EOF
chmod +x "$HOME/Desktop/Arena 2014.command"
echo "Done. From now on, double-click \"Arena 2014\" on your Desktop."
exec "$HOME/Desktop/Arena 2014.command"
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
</main><script>
const $ = id => document.getElementById(id);
const query = new URLSearchParams(location.search);
let name = query.get('name') || localStorage.getItem('name') || '';
// the credential the server gave at sign-in (kept in this browser; the password is not)
let cred = localStorage.getItem('cred') || '';
if (name && cred.split('.')[0].toLowerCase() !== name.toLowerCase()) cred = '';
$('uname').value = name;
const title = w => w.charAt(0) + w.slice(1).toLowerCase();
async function ask(cmd) {
  const reply = await fetch('/draft?cmd=' + encodeURIComponent(cmd) + (cred ? '' : '&name=' + encodeURIComponent(name)),
    { cache: 'no-store', headers: cred ? { Authorization: 'Bearer ' + cred } : {} });
  return reply.text();
}
async function sign(create) {
  const body = new URLSearchParams({ name: $('uname').value.trim(), password: $('upass').value });
  if (create) body.set('new', '1');
  let text;
  try { text = await (await fetch('/login', { method: 'POST', body })).text(); } catch (e) { text = 'error: the server did not answer'; }
  if (!text.startsWith('ok ')) { $('sub').textContent = text.replace(/^error: /, ''); return; }
  cred = text.slice(3); name = cred.split('.')[0];
  localStorage.setItem('cred', cred); localStorage.setItem('name', name);
  $('upass').value = ''; go('status'); lobby('');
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
async function go(cmd) {
  rating();
  try { show(await ask(cmd), await ask('deck')); }
  catch (e) { $('head').textContent = 'The server did not answer'; $('sub').textContent = 'Is your friend still hosting?'; }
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
    img.alt = label; img.src = 'https://art.hearthstonejson.com/v1/render/latest/enUS/256x/' + encodeURIComponent(id) + '.png';
    img.onerror = () => img.remove();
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
    msg = 'In the game:\n\n   1.  Open Hearthstone\n   2.  Click the badge at the top right and choose Casual\n   3.  Pick the deck "Arena 2014"\n   4.  Press Play\n\n' +
          'You and your friend press Play within 30 seconds of each other.\nOn your own, you get a computer opponent.\n\n' +
          'The game always uses your drafted deck, whatever the deck screen shows.\nIf the deck is not there yet, close the game and open "Arena 2014" on your Desktop again.';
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
$('lcreate').onclick = () => lobby('create');
$('ljoin').onclick = () => { if ($('lcode').value.trim()) lobby('join ' + $('lcode').value.trim()); };
$('lleave').onclick = () => lobby('leave');
setInterval(() => { if (!$('lleave').hidden) lobby(''); }, 4000); // see the friend arrive
go('status'); lobby('');
</script></body></html>
""";
}
