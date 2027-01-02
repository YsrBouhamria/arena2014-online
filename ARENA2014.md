# Arena 2014 (online)

How to play is in [README.md](README.md). This page is how it works, every option, and how to try and test it.

A fork of [OpenHS-Server](https://github.com/Renovice/OpenHS-Server) (AGPL-3.0, see LICENSE) that adds a 2014-style Arena
for two friends. Everything marked "local addition" in the source is from this fork.

What it adds:

- **Arena draft** from the 2014 card pool (Vanilla, Naxxramas, Goblins vs Gnomes): hero, 30 picks, 12 wins or 3 losses
  ends the run and deletes the deck (`Lobby/ArenaDrafts.cs`).
- **1v1 matches** between two real players on one server, random first player (`Game/PvpGame.cs`, `Sabber/PvpEngineGame.cs`).
- **Windows launcher** (`Launcher/`): one file. Host a game (over the internet, on a home or private network, or for this
  PC only) or paste a friend's invite, draft with card pictures (a click, or the keys 1, 2 and 3), press PLAY. The server inside brings its own .NET.
- **One invite**: "Invite a friend" copies `arena2014://ADDRESS:1125/KEY/LOBBY`. The friend's launcher takes it from the
  clipboard, connects, and is in the same lobby. An invite goes on working after a server restart, as long as the host's address stays the same.
- **PLAY goes straight to the starting hand** (`client/HsLocalServer/AutoStart.cs`): the game opens and queues the
  drafted deck by itself (`HS_LOCAL_AUTOPLAY=1`), or goes back into a match that is still running.
- **Encrypted connection** (`Net/SecureDoor.cs`, `Launcher/Tunnel.cs`): all the server's ports listen on this PC only.
  Other PCs come in through one TLS port, 1125. Its certificate is made at the first start and kept as `door.pfx` in the state
  folder; the invite carries the SHA-256 of its public key, and a launcher sends nothing to a server with another key.
  The game client itself only speaks unencrypted, so it talks to 127.0.0.2 (the launcher's end), and the launcher must stay open while playing.
  Whoever copies `door.pfx` can pose as that server; delete it and restart for a new key (and send new invites).
- **The game copy and the card data** (`Launcher/GameCopy.cs`): the launcher copies the installed game once (about 12 GB),
  whole file by whole file, so a copy cut short goes on where it stopped; "Update the game copy" in the menu brings it up to
  a game that Battle.net has patched. A game that is not where Battle.net says is asked for once (a folder picker;
  kept in `hearthstone-folder.txt`). The card database exported from the game is not inside the launcher: at the first hosting the server's card
  database is read from the host's own copy (`HsServer update --no-client-sync --no-cross-check`: the game opens once and
  closes; the recorder plugin goes into the copy for that run only). `package.sh` stops if a package holds game files.
- **Versions** (`Server/Version.props`): one number for the launcher and the server, in the window's title. At connect the
  launcher asks `version` and says so for as long as the two launchers, or the two games (first two numbers), differ.
- **Windows Firewall** (`Launcher/Firewall.cs`): its prompt dismissed once blocks the server for good, without a word. While
  hosting for others the launcher reads the rules (no administrator needed), warns, and "Let friends in" opens TCP 1125 for this
  program on this kind of network. Windows asks for an administrator first; on a public network the launcher asks too.
- **Mac players** paste one Terminal line (launcher: Menu) that sets up the game copy and the same encrypted tunnel (a
  small Perl script), and draft in the browser at `http://127.0.0.1:1124` (`Admin/DraftWeb.cs`). Its card pictures come
  from the host's server (`GET /card?id=ID`, signed in, only the draft's own cards): fetched once from HearthstoneJSON's image service, then kept in
  `cards` in the state folder (`Admin/CardPictures.cs`). Without the service, cards not fetched yet show as text.

- **Friendly lobbies** (`Game/ArenaLobbies.cs`): one player creates a lobby and shares its 5-character code; the two
  players in a lobby are only matched with each other and wait for each other without a time limit, also before the friend has joined. Players outside a
  lobby use the open queue (see Ratings) and wait there until someone comes.

- **Accounts with a password** (`Lobby/Logins.cs`): a server that is open to the network (`--host <address>`, or
  `--door` on this PC) asks every player to sign in. A name is registered with a password (8+ characters, stored as a
  salted PBKDF2 hash in the account's `auth.json`), at most 5 new names an hour from one address; signing in gives a credential `Name.expiry.signature`, valid 30 days,
  that the lobby logon, the draft port, the web page and the shop all check. Five wrong passwords lock a name for a
  minute, and 30 in ten minutes lock out the address. "Change password" in the launcher's menu changes it. For a forgotten
  one: the host presses "Forgot password" on the start page for their own, and makes a friend a new one with "New password
  for a friend" in the menu (both use the admin port; by hand: `HsServer.exe admin account password NAME` next to the
  running server). Either way the old credentials stop working. A credential lasts 30 days and the launcher gets a fresh
  one at every connect (`renew`), so playing keeps a player signed in; a stolen one lasts as long, until the password changes.
  A server for this PC only (`--host 127.0.0.1`) still takes bare names, unless `--door` is given, as the launcher does.
  The launcher keeps the credential, not the password, encrypted for the Windows user (DPAPI), one per server.
  An account from before passwords gets its first one only in the host's own launcher, or from "New password for a friend":
  from another PC or the web page its name is "taken".

Tests: `dotnet test Server/tests/HsServer.Tests --filter "ArenaLobbyTests|LoginTests|FirewallTests|GameCopyTests|PvpTimerTests|GameJournalTests|ServerProcessTests"`
covers lobbies, the waiting queue, two bot clients playing a whole two-player game over the network (no game client
needed), who the login lets in, the clocks, and a real server process stopped in the middle of a game. In the whole suite 72
of the original project's tests fail: they need its author's private recordings, which are not in this repository.

- **Ratings** (`Lobby/Ratings.cs`): a game between two players from the open queue moves both Elo ratings by the same
  amount (start 1000, K 32; `rating.json` in the account folder). Friendly lobby games and games against the computer
  are not rated. The draft command `rating` shows a player's own, in the
  launcher and on the web page; `ladder` (best ten) is on the web page only. The queue pairs the closest first and accepts a wider gap
  the longer a player waits. Each win and each loss two runs differ by counts as 150 rating points (`Matchmaker.Apart`): the same record at once,
  2-0 against 1-0 after about three seconds, anyone after 29. Who is alone goes on waiting; only a server without `--host`, for one PC, plays the computer.

- **Turn timer and reconnect** (`Game/PvpGame.cs`): a two-player game from the queue or a lobby times each turn like the
  live game (45, 55, then 75 seconds, the rope for the last 19; after a turn that ran out untouched the next one is
  about 7 seconds) and the mulligan (80 seconds, the last 20 counted down on screen, then unanswered hands are kept). A
  player whose connection ends has 120 seconds to come back, by the client's own retry or by starting the game again from
  the launcher, before conceding; their turns keep running out meanwhile. If one player's game never connects, the match
  starts after 60 seconds and the same 120-second rule ends it.

- **Server restarts** (`Game/GameJournal.cs`): every move of a two-player game is written to `games/` in the state folder,
  and a restarted server plays the unfinished games back to where they were. The players see "You are currently offline":
  Reconnect closes the game, opens it again and puts them back on the board (Windows; on a Mac, quit the game and press
  Return in the Terminal window within 120 seconds). Pressed before the server is up again, it ends at a "Closed" page: press PLAY in
  the launcher. If neither is back within 120 seconds the
  game ends without a result. The launcher starts a server that stopped by itself again.

**A server for everyone, and "Play online"**: the server also runs on Linux (x64, .NET 9), on a machine that is always on. Tried on
Ubuntu 24.04 inside Windows (WSL) only, not on a rented machine, and not with many players at once. One match takes about 610 MB of
memory at most on two cores.

1. `Server/linux/package.sh` makes `Arena2014-build/own-server/arena-server-linux.tar.gz`. It holds your game's card data and three of its libraries,
   which are Blizzard's: for your own machine, never to pass on.
2. On the machine: `tar -xzf arena-server-linux.tar.gz && sudo bash arena-server/install.sh ADDRESS`, with its public IP address.
   It gets .NET from Microsoft, starts the server (also after a reboot or a crash; matches go on, as above) and prints its invite. The same
   line again updates it. TCP 1125 must be open in the provider's firewall, if it has one.
3. Put the invite into `Launcher/online.txt` (not in git) and run `Launcher/package.sh`. With a domain: the invite with the domain's name
   first, and the one with the number on a second line, for networks that do not know the name. That program has a third button, **Play online**;
   without the file there is none. A host name of yours in place of the number lets the machine move later without a new program.
   To try a server first, start the launcher with `ARENA2014_ONLINE=<invite>`.

The machine is for this alone: **anyone who can log in to it, also without `sudo`, can use the admin commands** (they go to a port on
the machine itself that asks for no password; it is closed to the outside).

On the machine: `arena2014-admin account list`, `account ban NAME`, `account unban NAME`, `account password NAME` and the rest of
[ADMIN.md](Server/ADMIN.md). A ban is by name: someone may come back under another one (five new accounts an hour for one address), so
block a stubborn one's address in the firewall. `sudo arena2014-restore` lists the backups and puts one back. They are made every day, the last 14
stay, on the same machine: copy one elsewhere now and then. **The server's key is in them. Without it every "Play online" program and
every invite is worth nothing**, and whoever has it can pose as your server.
The server's log: `journalctl -u arena2014`.

**The dashboard**: `Server/linux/dashboard.cmd SSH-NAME` on your Windows PC opens it in the browser, over ssh: matches now, who searches, the last
results, processor, memory, disk, connections, warnings, and seven days of numbers. It only shows; it changes nothing. On the machine it is on
127.0.0.1:1126 (`--dashboard-port`), closed to the outside. The numbers stay in `telemetry.csv` in the state folder, without names.

A page that tells people how to play, with the download: `Server/linux/site/publish.sh SSH-NAME SITE-NAME [OLD-NAME...]` (Caddy, HTTPS by itself, ports 80 and
443). The download itself is the file of the GitHub release `vVERSION`: first `Launcher/package.sh`, then `gh release create`, then this.

After a Hearthstone update: export the card data of the new version, then `Server/linux/package.sh` and the install line again, or players
with the updated game do not match the server.

A whole match against any running server, by its invite (two accounts named `test-...` stay there, nothing is rated):
`ARENA2014_TEST_INVITE=<invite> dotnet test Server/tests/HsServer.Tests --filter "FullyQualifiedName~server_of_an_invite"`

The tag `1v1-v1` is the version before lobbies.

Ports: 1125 is the only one to forward (TCP). On this PC only: 1119 lobby, 3724 game, 1122 shop, 1123 launcher draft,
1124 web draft, 1121 admin, and with `--dashboard-port` the dashboard. `--host <address>` opens 1125 to the network (on that address when it is one of this PC's own,
on every address for a public one that the router passes on), `--door` on this PC only.
The server started by the launcher ends with it, however the launcher ends, and when that launcher joins another game.
One launcher runs per profile: a second start brings the first window forward. Its log (`Server/logs`) starts over at 25 MB and keeps one older file.
What a stranger on 1125 gets before signing in: 10 s for the first line, 15 s for a lobby, game or shop handshake, 30 s for
the lobby logon, at most 40 connections from one address, and a log line at most.
`--state <folder>` keeps accounts, runs and games in another folder (for a second or a test server); `--lobby-port`,
`--game-port`, `--door-port`, `--draft-port`, `--web-port`, `--shop-port` and `--admin-port` move those ports (under `serve` and `local` alike).

Building the launcher: `Launcher/package.sh` makes `Arena2014-build/Arena2014.exe` with the server and the client
plugin inside. It needs Git Bash, Python, the .NET 9 SDK (server) and the .NET 10 SDK (launcher), and `Server/setup.bat` run
once before. Commit first, and close the launcher, the server and the game.

Licence and source (AGPL-3.0): the program carries the source of the commit it was built from (`Server/source.zip`, made
by `git archive`, without the README's pictures). The launcher puts it next to its settings (Menu, "Licence and source code"), and the server gives it to
a signed-in player (`GET /source`: the link at the bottom of the web draft page, which the Mac setup script names). The
mod loader is other people's work: `Server/loader/BepInEx/NOTICE.txt`.

Not in this repository, by design: Hearthstone itself, the card database exported from your own game, accounts and run
state, logs, and any built program. `setup.bat` builds those from your own installed game.

Trying the launcher: `ARENA2014_HOME=<folder>` gives it its own settings and accounts (two of them on one PC can host and
join each other), `ARENA2014_DEMO=pick|hero|ready|blocked` shows the draft screens without a server, `ARENA2014_SCALE=1.5` a display scaling,
`ARENA2014_PACKED=1` uses the server packed inside the exe although a repository is around it (with `ARENA2014_HOME`: a first install).

`ARENA2014_TEST_HOST=<this PC's network address>` makes `ServerProcessTests` run the launcher's copy of the server open to the
network on port 1125 for about a minute, with one player coming in over that address.

Known gaps: run rewards are empty. The rules engine still has a card definitions file from the upstream project built in
(`Server/src/HsServer.Rules/resources/Data/CardDefs.xml`). The Mac setup is tested only as far as Windows allows (the
download, the key check and the tunnel, not the game), and hosting has not been tried from a second PC or over the internet
yet. AUDIT.md lists what is open.
