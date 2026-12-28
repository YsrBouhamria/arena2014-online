# Arena 2014 (online)

A fork of [OpenHS-Server](https://github.com/Renovice/OpenHS-Server) (AGPL-3.0, see LICENSE) that adds a 2014-style Arena
for two friends. Everything marked "local addition" in the source is from this fork.

What it adds:

- **Arena draft** from the 2014 card pool (Vanilla, Naxxramas, Goblins vs Gnomes): hero, 30 picks, 12 wins or 3 losses
  ends the run and deletes the deck (`Lobby/ArenaDrafts.cs`).
- **1v1 matches** between two real players on one server, random first player (`Game/PvpGame.cs`, `Sabber/PvpEngineGame.cs`).
- **Windows launcher** (`Launcher/`): host or join, draft with card pictures, start the game. Hosting works on a LAN,
  a VPN, or over the internet (public address, router ports via UPnP or forwarded by hand).
- **Mac players** join with one Terminal line served by the host and draft in the browser (`Admin/DraftWeb.cs`, port 1124).

- **Friendly lobbies** (`Game/ArenaLobbies.cs`): one player creates a lobby and shares its 5-character code; the two
  players in a lobby are only matched with each other and wait for each other without a time limit. Players outside a
  lobby use the open queue (see Ratings; the computer after 30 seconds alone).

- **Accounts with a password** (`Lobby/Logins.cs`): a server that is open to the network (`--host <address>`, or
  `--login` on this PC) asks every player to sign in. A name is registered with a password (8+ characters, stored as a
  salted PBKDF2 hash in the account's `auth.json`), at most 5 new names an hour from one address; signing in gives a credential `Name.expiry.signature`, valid 30 days,
  that the lobby logon, the draft port, the web page and the shop all check. Five wrong passwords lock a name for a
  minute, and 30 in ten minutes lock out the address. The launcher's Password button changes a password; for a forgotten
  one, whoever runs the server types `account password <name>` in its window and passes on the new one. Either way the
  old credentials stop working. A server for this PC only (`--host 127.0.0.1`) still takes bare names.
  Nothing is encrypted on the wire yet (TLS comes with hosting): use a password you use nowhere else.

Tests: `dotnet test Server/tests/HsServer.Tests --filter "ArenaLobbyTests|LoginTests|PvpTimerTests|GameJournalTests|ServerProcessTests"`
covers lobbies, the waiting queue, two bot clients playing a whole two-player game over the network (no game client
needed), who the login lets in, the clocks, and a real server process stopped in the middle of a game. In the whole suite 72
of the original project's tests fail: they need its author's private recordings, which are not in this repository.

- **Ratings** (`Lobby/Ratings.cs`): a game between two players from the open queue moves both Elo ratings by the same
  amount (start 1000, K 32; `rating.json` in the account folder). Friendly lobby games and games against the computer
  are not rated; a player alone in a lobby is in the open queue. The draft commands `rating` and `ladder` (best ten)
  show them on the web page and in the launcher. The queue pairs the nearest ratings first and accepts a wider gap the longer a player waits.

- **Turn timer and reconnect** (`Game/PvpGame.cs`): a two-player game from the queue or a lobby times each turn like the
  live game (45, 55, then 75 seconds, the rope for the last 19; after a turn that ran out untouched the next one is
  about 7 seconds) and the mulligan (80 seconds, the last 20 counted down on screen, then unanswered hands are kept). A
  player whose connection ends has 120 seconds to come back, by the client's own retry or by starting the game again from
  the launcher, before conceding; their turns keep running out meanwhile. If one player's game never connects, the match
  starts after 60 seconds and the same 120-second rule ends it.

- **Server restarts** (`Game/GameJournal.cs`): every move of a two-player game is written to `games/` in the state folder,
  and a restarted server plays the unfinished games back to where they were. The players see "You are currently offline":
  Reconnect closes the game, opens it again and puts them back on the board (Windows; on a Mac, quit the game and run the
  Terminal line again within 120 seconds). Pressed before the server is up again, it ends at a "Closed" page: press PLAY in
  the launcher. If neither is back within 120 seconds the
  game ends without a result.

Planned for the public service, not built yet: TLS and hosting on a Linux server. The tag `1v1-v1` is the version before lobbies.

Ports: 1119 lobby, 3724 game, 1122 shop, 1123 launcher draft, 1124 web draft. The admin port 1121 stays on this PC.
`--state <folder>` keeps accounts, runs and games in another folder (for a second or a test server); `--lobby-port`,
`--game-port`, `--draft-port`, `--web-port`, `--shop-port` and `--admin-port` move those ports.

Building the launcher: `Launcher/package.sh` (Git Bash) makes `Arena2014-build/Arena2014.exe` with the server and the client
plugin inside. Close the launcher, the server and the game first.

Not in this repository, by design: Hearthstone itself, the card database exported from your own game, accounts and run
state, logs, and any built program. `setup.bat` builds those from your own installed game.

Known gaps: run rewards are empty, passwords and credentials travel unencrypted, and the game client writes its credential into its own BepInEx log. The Mac path and internet hosting are untested.
