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
  lobby use the open queue (first two to press Play; the computer after 30 seconds alone).

- **Accounts with a password** (`Lobby/Logins.cs`): a server that is open to the network (`--host <address>`, or
  `--login` on this PC) asks every player to sign in. A name is registered with a password (8+ characters, stored as a
  salted PBKDF2 hash in the account's `auth.json`); signing in gives a credential `Name.expiry.signature`, valid 30 days,
  that the lobby logon, the draft port, the web page and the shop all check. Five wrong passwords lock a name for a
  minute. A server for this PC only (`--host 127.0.0.1`) still takes bare names.
  Nothing is encrypted on the wire yet (TLS comes with hosting): use a password you use nowhere else.

Tests: `dotnet test Server/tests/HsServer.Tests --filter "ArenaLobbyTests|LoginTests|PvpTimerTests"` covers lobbies, the waiting
queue, two bot clients playing a whole two-player game over the network (no game client needed), and who the login
lets in.

- **Ratings** (`Lobby/Ratings.cs`): a game between two players from the open queue moves both Elo ratings by the same
  amount (start 1000, K 32; `rating.json` in the account folder). Friendly lobby games and games against the computer
  are not rated; a player alone in a lobby is in the open queue. The draft commands `rating` and `ladder` (best ten)
  show them on the web page and in the launcher. The queue pairs the first two players whatever their ratings.

- **Turn timer and reconnect** (`Game/PvpGame.cs`): a two-player game from the queue or a lobby times each turn like the
  live game (45, 55, then 75 seconds, the rope for the last 19; after a turn that ran out untouched the next one is
  about 7 seconds) and the mulligan (80 seconds, then unanswered hands are kept). A player whose connection ends has
  120 seconds to come back, by the client's own retry or by logging in again, before conceding; their turns keep
  running out meanwhile.

Planned for the public service, not built yet: pairing by rating distance, TLS and
hosting on a Linux server, password change / reset, limits on new registrations. The tag `1v1-v1` is the version before lobbies.

Ports: 1119 lobby, 3724 game, 1122 shop, 1123 launcher draft, 1124 web draft. The admin port 1121 stays on this PC.

Not in this repository, by design: Hearthstone itself, the card database exported from your own game, accounts and run
state, logs, and any built program. `setup.bat` builds those from your own installed game.

Known gaps: a player whose opponent never connects to the game waits forever, a server restart loses games in progress, run rewards are empty, passwords and
credentials travel unencrypted, and the game client writes its credential into its own BepInEx log. The Mac path and internet hosting are untested.
