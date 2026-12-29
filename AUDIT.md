# Audit, 2026-12-28 (commit 27eb34e)

Three read-only reviews (security, launcher, dead code and docs) of this fork's additions, plus a package check.
Groups 1 and 2 are done (see there). Marks for the rest: **[checked]** = the code path was read a second time and holds; **[review]** = found by one review, not re-read;
**[needs test]** = cannot be settled without a second PC, a router or a Mac.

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

## 2. Before TCP 1125 is forwarded to the internet: changed in version 2.0.1

How each was checked is in brackets. The whole suite is as before (805 pass; the same 72 need the upstream recordings).
On 2026-12-28 the real game was started against the new server on this PC: it signed in, was matched with the computer and
took the longer seat password, with no error in the log. The 2.0.1 launcher hosted once in its own window (item 4).
The home-network test was run again after item 7. Nothing was tried from a second PC.

1. **An account without a password no longer goes to whoever registers its name first.** Its first password is set only on
   this PC's draft port (so by the host, in the launcher) or by the admin's reset, which now works for such an account
   ("New password for a friend"). Not from another PC, not from the web page, and not through the encrypted port from
   this PC's own address (a tunnel service on the host's PC passes everyone on from there; they also share one address
   for the sign-in limits now). A friend with such a name is told to ask the host. [`LoginTests`, `ServerProcessTests`.]
2. **What a stranger can send or hold open is limited.**
   - The log file starts over at 25 MB and keeps one older file (`Log.cs`): 50 MB at most for one run of the server.
     Older runs' logs are not cleaned up.
   - The shop answers nothing without a signed-in player, gives a connection 15 s to show one, and hangs up at the first
     line that does not (`CommerceServer.cs`).
   - The lobby gives 15 s for the handshake, then 30 s and at most 20 small messages for the logon (`LobbyServer.cs`,
     `LobbySession.cs`).
   - A game connection that claims no seat gets one log line, no stack trace (`GameServer.cs`).
   - `GET /files` is built once under a lock and sent to two at a time; a third is told to come back (`DraftWeb.cs`).
   [`ServerProcessTests`: each of these tried through the encrypted port, and no stack trace in the log afterwards;
   `LoginTests` for the log and the logon time. Not tried: many addresses at once. 25 of them with 40 connections each
   still fill the port (`SecureDoor.AtOnce`).]
3. **A socket error no longer ends a listener.** One helper for all seven accept loops (`LimitedLines.NextAsync`), and the
   launcher's tunnel goes on too. The `door` command stops saying the port is up once it is not. [Read again; such an
   error cannot be caused on demand here, so this one is not run.]
4. **The server ends with the launcher, however the launcher ends** (`Launcher/Job.cs`, a Windows job object), and a newer
   exe stops an older one's server before unpacking over it. [`FirewallTests`: a process in the job ends when the job's
   handle closes. And with the real 2.0.1 launcher on a test profile: an older server was running from the same folder, Host
   stopped it, unpacked over it and started its own; the launcher was then killed, and its server was gone 0.1 s later
   with no port left open.]
5. **The administrator step takes any path.** The path goes into the script as base64, so no kind of quote in it can end
   up as code. [`FirewallTests`: PowerShell's own parser finds no error and gives back a path with `’`, `'`, `“` and `$(...)` unchanged.]
6. **A game seat is guarded by 16 random bytes.** [`PvpTimerTests`, `ServerProcessTests`; a real game client took the longer one: see above.]
7. **The encrypted port listens on the address the host chose** when that is one of this PC's own (home network,
   Tailscale), and on all of them only for "Over the internet" (the router passes the port on). The router's port is closed
   again when the host switches away from "Over the internet". [`LoginTests` for the choice of address; `ServerProcessTests` on the home-network address
   (`ARENA2014_TEST_HOST`): passed, and while it ran the port listened on that address only, not on 0.0.0.0. The router
   part cannot be tried here: this router does no UPnP.]
8. **A player who floods a game concedes it.** Asking for the whole game again and refused moves are counted; at 200 the
   player concedes and the rest is dropped unseen (`PvpGame.cs`). Queueing again drops the player's earlier game against
   the computer that no client came for (`GameAllocations.DropUnclaimed`). [`PvpTimerTests`.]
9. **Low items.** Done: another web site can no longer post to the page's login (`Origin` is checked; `ServerProcessTests`);
   an invite from the clipboard that replaces another says so. Left as they are:
   - A stranger can keep a known name locked (5 wrong passwords, 1 minute) and learn which names exist. A saved sign-in
     still works while locked, and the best ten are public anyway. A lock per address instead would let many addresses guess at one name.
   - `lobby join` has no attempt limit and a lobby has no kick: the code is one of 60 million and only signed-in players can try.
   - A second account can lose on purpose for rating: there is nothing to win.
   - The Mac script downloads the mod loader from GitHub without a checksum: needs the real file's hash from a Mac setup.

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
