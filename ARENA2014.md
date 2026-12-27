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

Tests: `dotnet test Server/tests/HsServer.Tests --filter ArenaLobbyTests` covers lobbies, the waiting queue, and two bot
clients playing a whole two-player game over the network (no game client needed).

Planned for the public service, not built yet: real accounts and login, a rated queue (Elo), a turn timer and a
reconnect window, hosting on a Linux server. The tag `1v1-v1` is the version before lobbies.

Ports: 1119 lobby, 3724 game, 1122 shop, 1123 launcher draft, 1124 web draft. The admin port 1121 stays on this PC.

Not in this repository, by design: Hearthstone itself, the card database exported from your own game, accounts and run
state, logs, and any built program. `setup.bat` builds those from your own installed game.

Known gaps: no turn timer in 1v1, a disconnect counts as a concede, no login check (anyone who can reach the server can
play as any name), run rewards are empty. The Mac path and internet hosting are untested.
