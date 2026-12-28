# Audit, 2026-12-28 (commit 27eb34e)

Three read-only reviews (security, launcher, dead code and docs) of this fork's additions, plus a package check.
Group 1 is done (see there). Marks for the rest: **[checked]** = the code path was read a second time and holds; **[review]** = found by one review, not re-read;
**[needs test]** = cannot be settled without a second PC, a router or a Mac. Nothing here has been fixed yet.

What is fine: no high-severity hole, no way past the sign-in, no command that acts on another player's account, the invite's
key check holds on Windows and in the Mac script, passwords and credentials are never logged, the web page cannot be made to
run a player's text as script, and no package has a known vulnerability (`dotnet list package --vulnerable`).

## 1. Before the exe is sent to anyone again: changed in version 2.0.0

How each was checked is in brackets. On 2026-12-28 the built launcher was clicked through on test profiles: a first
hosting from the packed server (the copy going on, the mod loader, the card data read from the game, the server, the saved
sign-in), a friend joining from the clipboard's invite, a draft, both PLAY and the match starting, "Update the game copy",
"New password for a friend", and the texts below. Not seen in the window: anything that needs a password typed (a first
account, a wrong password, "Forgot password"); those were run against the server by hand.

1. **The card database is out of the exe.** `package.sh` leaves out `data/dbf-*` and `data/hsjson` and stops if a package
   holds game files. At the first hosting the launcher has the server read the card data from the host's own game copy
   (`HsServer update --no-client-sync --no-cross-check`; the recorder plugin is in the copy for that run only).
   [A clean folder: the packed server unpacked, a fresh 12 GB copy, the export took 38 s and gave the same card table as
   the existing one; the server started on it and drafted a deck. The recorder was gone afterwards, nothing was downloaded.]
   Still inside: `CardDefs.xml` (23 MB) from the upstream project, built into `HsServer.Rules.dll`. Open.
2. **The game copy can be cut short.** `Launcher/GameCopy.cs`: whole files only, a mark when all is there, free space
   checked first, a warning when closing during the copy; other mods and logs of the real install are not copied (item 3.8).
   "Update the game copy" in the menu uses the same code. [`GameCopyTests`; the real copy killed at 75 % and started again:
   it went on, and a third run found nothing to do.]
3. **A second click on a draft card is ignored** while the first is on its way, in the launcher and on the web page.
   Nor for 0.4 s after the next three appear. [A double click in the launcher and on the page picked one card each.]
4. **A version number** (`Server/Version.props`): in the window's title, and the launcher asks the server's at connect and
   says so while they differ. Only the newer launcher notices: an older one joining a 2.0.0 host says nothing.
   [`ServerProcessTests` for the answer; the title seen once.]
5. **Sign-ins renew themselves** at every connect; a host resets their own password with "Forgot password", a friend's
   with "New password for a friend". A reset password is no longer written to the server's log.
   A Mac player's sign-in on the web page still ends after 30 days.
   [`ServerProcessTests` for renewing and for old credentials dying; the reset and the log against a real server by hand.]
6. **The two games' versions are compared** at connect (first two numbers) and the difference is said, with what to do.
   [The server's answer seen (`game 37.2.2.260747`); the warning seen with a changed version file on one side; two really different games never met: needs a second PC.]
7. **Invites that cannot work say so.** "Only this PC" and home-network invites say where they work when copied; a friend
   who cannot connect with a home-network invite is told why; the router warnings stay up until a friend is in.
   [`Invite.Private` tested; the "this PC only" text seen, the home-network and router texts not.]

Also done on the way: a host's password is asked for before the long part (3.6), an invite in the clipboard no longer
switches the mode during a connect (3.5), a missing mod loader is put back (3.2).

## 2. Before TCP 1125 is forwarded to the internet

1. **[checked] An account without a password goes to whoever registers its name first.** `Logins.cs:77-92`. This PC's
   server has two such accounts from before passwords. Fix: refuse unless the request comes from this PC. Cost: the host
   claims their own old name here; for a friend's old name the host sets the password (item 1.5).
2. **[checked] A stranger can fill the disk and hold every connection.**
   - The log has no size limit and the launcher's server logs verbosely (`Log.cs:21,39`, `LocalRun.cs:37,49`). Lines a
     stranger can cause without limit: `CommerceServer.cs:85,119`; a wrong game handshake logs a whole stack trace
     (`GameServer.cs:105-108,136-139`).
   - The shop answers `pages`/`products` without sign-in and never times out (`CommerceServer.cs:41-60,84-88`).
     **[review]** The lobby waits for ever for a logon with a 4 MB buffer (`WebSocketAcceptor.cs:51-64`, `LobbySession.cs:76-91`).
   - `GET /files` is 18 MB without sign-in, and the first requests after a start each build their own copy
     (`DraftWeb.cs:56,137-150`).
   - Fix: cap the log (about 50 MB); sign-in before any shop answer; 15 s for the handshake and 30 s for the logon;
     build `/files` under a lock and send at most two at a time.
3. **[checked] One socket error ends a listener for good while the server stays up.** `SecureDoor.cs:67-76`,
   `ArenaServer.cs:44-53`, `DraftWeb.cs:32-41`, `Tunnel.cs:68-72`. The launcher never notices. Fix: catch `SocketException` in the loop and go on.
4. **[review] A launcher that crashes or is killed leaves a hidden server with 1125 open** until the next hosting or reboot
   (`Program.cs:1075-1081`). A newer exe then fails on the locked files (`975-990`). Fix: a job object that ends the
   server with the launcher; `local --stop` before unpacking.
5. **[review, not run] The administrator step does not escape curly quotes.** `Firewall.cs:89` doubles `'` only; PowerShell
   also ends a string at U+2018 to U+201B. A user name such as O’Brien in the server's path breaks the script. Fix: refuse such a path.
6. **[checked] A game seat is guarded by 32 random bits with no limit on guesses.** `GameServer.cs:42-43`. Fix: 16 bytes.
7. **[review] The encrypted port listens on every network whatever the host chose** (`Program.cs:70`), and the router's
   port stays open after switching from "Over the internet" to another way (`Program.cs:1053`).
8. **[review] A signed-in player can grow a game's journal and the log without limit** (`PvpGame.cs:146-150,163-167`,
   `GameJournal.cs:56,77`) and leak game allocations by queueing in a loop (`Matchmaker.cs:133-142`, `GameServer.cs:38-48`).
9. **[review] Low:** a stranger can keep a known name locked out and learn which names exist (`Logins.cs:141-151`); any web
   site can post to `http://127.0.0.1:1124/login` (`DraftWeb.cs:79-100`, no Host check); an invite in the clipboard replaces
   the friend's without a word (`Program.cs:828-838`); `lobby join` has no attempt limit and a lobby has no kick
   (`ArenaLobbies.cs:31-56`); a second account can lose on purpose for rating (`Ratings.cs:64-71`); the Mac script downloads
   the mod loader without a checksum (`DraftWeb.cs:181-185`).

Accepted, not planned: the admin port 1121 and the draft port 1123 trust any program on the host's own PC. A program
running as that user can already read the accounts folder, so a token there would protect nothing.

## 3. Smoother

All **[review]** unless marked.

1. The public address comes from one service; when it fails the player sees raw error text (`Program.cs:943,1030`).
2. Only the plugin file is checked, not the mod loader: an antivirus that removes `winhttp.dll` leaves the game unmodded without a word (`Program.cs:1144,1165-1173`).
3. The last lobby code is opened again on another server or under another name (`Program.cs:1319-1320`).
4. **[checked]** The router-port marker is written before the start-up cleanup has finished (`Program.cs:947-948`): the port can stay open after exit. Swap the two lines.
5. **[checked]** An invite arriving in the clipboard during a running "Host" switches the mode mid-way; the name box stays editable (`Program.cs:550,828-838,1007-1027`).
6. Messages that leave a player stuck: "Could not connect:" in front of every failure (`1030`); Hearthstone not found has no folder picker (`1147`); "see Server\logs" without a path (`1085`); a taken name reads "wrong name or password" (`1236`); a host's too-short password shows only after the long part (`1222-1232`).
7. Two launchers on one profile stop each other's server; switching from hosting to joining leaves the server and the router port; `SaveSettings` can throw in the leave handler (`764`).
8. The launcher copies the installed game whole, other mods included (`1150-1162`); `setup.bat:53` leaves out BepInEx, winhttp.dll and HsMod.
9. Screen readers and keyboard: the Join/Host tiles do not say which is chosen, a card's name lacks cost and stats, the deck list has no text, no keys 1/2/3 for picks.
10. Mac, all **[needs test]**: `perl` from PATH instead of `/usr/bin/perl` (`DraftWeb.cs:167,244`); the Desktop file is written last under `set -e` (`240-244`); minutes of silence during `codesign` (`264`); a password prompt in a loop when the host is not reachable (`249-259`); whether the system Perl has `X509_get_X509_PUBKEY`, the mod loader's download name, and Apple Silicon.

## 4. Cleanup

Docs and licence:

- README.md is the upstream project's: it never mentions the launcher or ARENA2014.md, and names the wrong clone address.
- ARENA2014.md against the code: a this-PC server does not take bare names when the launcher starts it; the ladder is on the web page only; the `--*-port` options work under `serve`, not `local` (`LocalRun.cs:49-62`); the password reset (item 1.5).
- AGPL: no licence or source line in the launcher, the page or the Mac script; LICENSE is only unpacked for hosts; the source inside the exe lacks `package.sh`, the .bat files, the docs and the tests; `Server/loader` (BepInEx, LGPL-2.1) has no licence texts; `server.zip` now also carries `HsRecorder.dll`, an upstream binary without its source. Fix: pack the source with `git archive`, add the texts, one line in the menu.
- `test.bat` and README run the whole suite with its 72 known failures; build needs (Python, .NET 9 and 10 SDKs, `setup.bat` first) are not in one place; the `arena` admin command and `--host/--door/--state` are not in ADMIN.md or the usage text; ADMIN.md names `admin.bat`, which is not packed.

Over-engineering (`ponytail-audit`), biggest cut first:

- `delete:` `NameFromToken`, no caller but an upstream test. Point the test at `NameForLogon`. [Server/src/HsServer/Lobby/AccountStore.cs:80-88]
- `delete:` `RoundButton.Detail`, never set. One `DrawString`. [Launcher/Program.cs:129,162-169]
- `shrink:` run start and pick exist twice. `Run NewRun()` and `int Take(Run, int)`. [Server/src/HsServer/Lobby/ArenaDrafts.cs:188-193,214-216,306-310,324-326]
- `shrink:` five copies of "find option, pass it on". One loop over the option names, which also fixes the `--*-port` gap. [Server/src/HsServer/Tools/LocalRun.cs:53-62]
- `yagni:` `--login`: every caller also passes `--door`, which already requires sign-in. Drop the flag. [Server/src/HsServer/Program.cs:50-52,75]
- `delete:` bare-name fallback in `AskAsync`: the launcher's server always wants a sign-in. [Launcher/Program.cs:1202]
- `delete:` `run-local.bat host <addr>`: its client cannot sign in any more. [Server/run-local.bat:33]
- `delete:` `OlderPorts` and the plain-credential migration, once both players have run this launcher once. [Launcher/Program.cs:887,928,872-877]
- `delete:` the in-game Arena-screen draft packets, which the code's own comment says do not work. Keep `Session()`. [Server/src/HsServer/Lobby/ArenaDrafts.cs:158-251, LobbySession.cs:298-327]
- `stdlib:` hand-rolled query parser. `HttpUtility.ParseQueryString` (not built). [Server/src/HsServer/Admin/DraftWeb.cs:85-87]
- `shrink:` leftovers: empty block [Shop/CommerceServer.cs:43,59]; `OpenHS-Server\Server` probe [Launcher/Program.cs:958]; `/Arena2014/` ignore line; `local.hs.recorder.cfg` in the payload; a misplaced summary [AccountStore.cs:94-97].

net: -175 lines possible. The Mac path and the ratings stay: both were asked for.

## 5. Only a person can test

- A second PC, on the same and on a newer game version than the host's.
- A clean PC: SmartScreen on the unsigned exe, antivirus on the mod loader, under 15 GB free, a user name with non-ASCII letters, Hearthstone on another drive.
- The internet: a router with UPnP on and off, a shared provider address, the friend on another network, the port gone after a normal exit and after a kill.
- The network cut in the middle of a match for 30 seconds and for 3 minutes.
- A Mac, Intel and Apple Silicon.
- Display scaling at 125, 150 and 175 percent; one pass with Narrator and the keyboard only.
