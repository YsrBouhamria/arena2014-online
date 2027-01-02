# Audit, 2026-12-28 (commit 27eb34e)

Three read-only reviews (security, launcher, dead code and docs) of this fork's additions, plus a package check.
Groups 1 to 4 are done (see there). Marks for the rest: **[checked]** = the code path was read a second time and holds; **[review]** = found by one review, not re-read;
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

## 3. Smoother: changed in versions 2.0.2 and 2.0.3

How each was checked is in brackets. Seen in the built launcher without a click (demo mode and a fresh test profile,
read through Windows' accessibility interface and from a picture of the window): the title, a second start, the names a
screen reader gets. On 2026-12-29 the built 2.0.2 launcher was clicked through on three test profiles (a host on this PC
only, a second one joining it, a third with an invite nobody answers) with a second test server on its own ports;
"seen in the window" below is that run. It found the fault of item 11, fixed in 2.0.3.

1. **The public address** is asked of two services (`Invite.PublicAddressAsync`: api.ipify.org, then
   checkip.amazonaws.com; IPv4 only), then the router's own word is taken. With neither, one sentence says so and what to
   choose instead. [`FirewallTests`: a closed port, a service that never answers, a sign-in page and an IPv6 answer are
   passed over for the next one; nothing answering gives no address. Not hosted "Over the internet": that asks the router.]
2. **The mod loader** was already put back when missing (2.0.0). New: if `winhttp.dll` is gone again 1.5 s after it was
   installed, the launcher says that an antivirus most likely removed it and which folder to allow. [Read; no antivirus here removes it.]
3. **The lobby of the last server or name** is no longer opened again: the launcher forgets the lobby it showed when a new
   connect starts. Found on the way: a player who changes their name kept a seat in the lobby under the old name, and the
   new name could not get in ("that lobby is full"); the old name now leaves its lobby first. [Seen in the window: the
   joiner sat in the host's lobby, changed its name and pressed Join with no password: "Type your password.", and the
   server then had the host waiting alone and the old name in no lobby. The host that then joined the second server
   got a fresh draft and no lobby there.]
4. **The router-port mark** is written after the start-up cleanup has finished, not before: the cleanup removed the fresh
   mark, and the port then stayed open after the exit. [Read; this router does no UPnP.]
5. **While connecting** the name, the invite and the password cannot be edited and the way in cannot be changed (they
   are read at every step). The mode switch by a clipboard invite was fixed in 2.0.0. [Seen in the window: during
   "Connecting..." both tiles and Join are grey, letters typed into the name box do not arrive, a click on "Host a game"
   changes nothing; afterwards all of it works again. The invite and password boxes were not typed into while it connected: read only.]
6. **Messages.** A failure of the network or the disk is named after its step ("Could not set up the game copy: ...",
   "Could not start the server: ..."), not "Could not connect" for all. Hearthstone not found: a folder picker, the choice
   kept in `hearthstone-folder.txt`. A server that stops while starting gives the full path of its logs. The taken-name
   and short-password texts were done in 2.0.0 and 2.0.1. [Seen in the window: an invite
   to a home address nobody answers ends in "Could not connect: nobody answers there. This invite only works on your
   friend's own network...". The folder picker and the other step names: read only; this PC has Hearthstone, and it was not hidden for the test.]
7. **One launcher per profile**: a second start brings the first window forward and ends. Switching from hosting to
   joining stops the server this window started and closes its router port. `SaveSettings` no longer throws.
   [Seen: the second start on one profile ended by itself within 8 s and the first stayed; one on another profile stayed open.
   Seen in the window: with the first window minimised, a second start brought it back up and ended (three times, two
   profiles). Not seen: the first window coming in front of another program's open window (nothing else was on the screen). A host that joined the second test server landed on its draft page; its own server process was gone and
   nothing listened on 1123 or 1125 any more.]
8. **Other mods are not copied** with the game: done in 2.0.0 (`GameCopy.NotTheGame`, the same list as `setup.bat`). [`GameCopyTests`.]
9. **Screen readers and keyboard.** The chosen tile says ", selected"; a card's name carries cost and stats; the deck list
   and the run's record have a text (both were drawn only, and the record's older name never reached a screen reader);
   1, 2 and 3 take a draft choice (a key held down takes one), said under the heading. [Seen through the accessibility interface: "Join a friend, selected",
   "Piloted Shredder, cost 4, Neutral Minion, 4 / 3, ...", "Your deck: 2 Mana Wyrm cost 1, ...", "2 wins, 1 loss";
   the window looks as before. Seen in the window: 1 took the first hero, then 1, 3 and 2 each took that one card (deck 1, 2, 3 of 30).
   A key held down: not testable with the tool used, which sends one press however long it holds. No pass with Narrator itself.]
10. **Mac**, only changes that cannot be worse than before: the Mac's own `/usr/bin/perl` first, the one in the PATH if it
    lacks what is needed; a line before `codesign`; the launcher is written into `~/Arena2014` and copied to the Desktop,
    so a Desktop that macOS keeps Terminal out of no longer ends the setup without a word; the launcher checks that the
    host answers before it asks for a password, and stops asking when the host is gone.
    [`LoginTests`: bash finds no syntax error in the script or in the launcher it writes, and the launcher starts the Perl
    the setup found. `perl -c` on the tunnel script. The mod loader's download name answers at GitHub (not downloaded).]
    Still **[needs test]** on a real Mac: all of it running, whether the system Perl has `X509_get_X509_PUBKEY`, Apple Silicon.
11. **After a minimise the page lost its title and its glow** (2.0.3; found in the click-through, there since the redesign):
    on the draft page the cards then sat in black squares until the page changed. The background picture was made again
    whenever the window's size changed, and a minimised window has none. It is now made once, at the window's one size.
    [Seen in the window: before the fix, gone after each of three restores (connect page twice, draft page once). With the
    fix: once, on the connect page, in a build of the same source; title and glow stayed. The draft page was not looked
    at again, and the packaged 2.0.3 was started only for its title.]

Open in this group: the folder picker (needs a PC without Hearthstone), a key held down, and the two items that need a
router with UPnP (4) or an antivirus (2).

## 4. Cleanup: changed in version 2.0.4

How each was checked is in brackets. Nothing here was clicked in the launcher's window.

Docs and licence:

- **README.md** now starts with what this fork is and points to ARENA2014.md and this file; the clone address of the
  original project is only named as that. [Read.]
- **ARENA2014.md** against the code: sign-in is asked whenever there is an encrypted port (`--door`, or `--host` with a
  network address); the ladder is on the web page only; the `--*-port` options now also work under `local`; the build needs
  are in one place. The password reset was described in 2.0.0. [Read against the code; the ports: see below.]
- **AGPL.** `package.sh` packs the last commit whole (`git archive`, `Server/source.zip`: with `package.sh`, the .bat
  files, the docs, the tests and the loader) and warns when there are uncommitted changes. The launcher has a menu line,
  "Licence and source code", that names the licence and puts that zip next to the settings. The server gives it to a
  signed-in player (`GET /source` on the web port: a link at the bottom of the draft page, named in the Mac script).
  `Server/loader/BepInEx` has the LGPL-2.1 text and a NOTICE that says what each part is and where its source is.
  [The zips: listed after packaging, see "Checked" below. The menu line: compiled, not clicked.]
  Version 2.0.5 adds the licence files of the loader's MIT-licensed parts, downloaded from each project at the version
  used here (`LICENSES-MIT.txt`). Two are not tied to a version: the original Harmony's (tag v2.0.4.0) and Mono's own
  (`LICENSE-Mono.txt`, the head of Unity's main branch).
  Version 2.0.6 adds UniTask's (the head of its main branch: the files here name no version).
  Open: HsRecorder has no licence file to add, its repository has none.
  `HsRecorder.dll` is still a binary from the original project without its source here; the public repository has the
  source of the same version (1.7.0), but not the commit the file names. `GET /files` (18 MB for a Mac's setup) still has 60 s for everything: too little on a slow connection.
- `test.bat` and README say that 72 tests fail without the recordings; `admin.bat` is packed next to the server; ADMIN.md
  has the `arena` commands and `--host`, `--door`, `--state`; the usage text names this fork's options.

Over-engineering (`ponytail-audit`):

- Done: `NameFromToken` deleted (its refusals are now asserted on `NameForLogon`, in `LoginTests`); `RoundButton.Detail`
  deleted; a run's start and a pick exist once (`ArenaDrafts.NewRun`, `Take`); `LocalRun` passes every option with a value
  on in one loop, the ports too; `--login` is gone (an encrypted port means sign-in); the launcher sends no bare name;
  `run-local.bat host` is gone; the empty block in `CommerceServer`, the `OpenHS-Server\Server` probe, the `/Arena2014/`
  ignore line, the recorder's settings file in the payload and the misplaced summary in `AccountStore` are gone.
- Kept, with the reason:
  - `OlderPorts` and the plain-credential migration: they close what an older launcher left open on a router, and no
    second PC has run this launcher yet.
  - The in-game Arena-screen packets: without them the lobby would answer the game's own Arena button with a generic
    reply, and what the game does with that has not been seen. Only their two duplicates are merged.
  - The hand-written form parser in `DraftWeb`: the library one treats repeated and nameless fields differently, on input
    from the network, to save two lines.

Checked: the full suite has the same 72 failures (801 pass: six cases of the deleted function's test are now one
assertion). After packaging: `source.zip` has 789 files, among them `package.sh`, the .bat files, the docs, the tests
and the licence texts, and nothing from the state, log, run or card-data folders; `server.zip` has it, `admin.bat` and
LICENSE; `payload.zip` has the two licence texts and no recorder settings. The built server, started with `local`,
`--door` and all seven port options on this PC only: every port moved, a bare name was refused ("sign in first"), a
whole draft ran, `GET /source` gave 403 without a sign-in and, with one, the same bytes as the packed file; the page
has the licence line. The same download at 300 KB/s took 55 s and arrived whole; on this PC that does not show
that the send's own time limit (10 minutes, apart from the request's 30 s) is what a slow connection needs: the system
takes the whole file at once here. Not done: the menu line clicked, the link clicked in a browser, a game started with Hearthstone
itself against this version (the bot players of `ServerProcessTests` play a whole game), and the Mac script on a Mac.

Version 2.0.5 changes no code of the server or the launcher. A test failed once that is not among the 72
(`A_named_login_token_logs_in_as_that_player`): `LoginTests` turns sign-in on for the whole test process while that test
logged in with a bare name beside it. An old clash between tests, made to happen on purpose to be sure; the classes that
touch that switch now run after all the others. The four licence texts are in `payload.zip` and `source.zip`, unchanged.

Version 2.0.7: the web draft page showed no card pictures, only their text. Since 2026-12-28 it sent no referrer, and the picture
service answers such a page with 403. It now sends its origin only. [Seen in a browser before and after.
Replaced in 2.0.8.] The pictures in the README show the launcher's sample data and a test server's web page.

Version 2.0.8: the web page no longer needs that service itself. The host's server fetches each card picture once, keeps it in its
state folder and gives it to signed-in players, for the draft's cards and heroes only; the page sends no referrer again. [Seen in a
browser, signed in: every picture there, all of the page's requests to the host's server only; all nine heroes; a card outside the
draft and a request without a sign-in refused. `CardPicturesTests` and `ServerProcessTests`.]

The server on Linux (2026-12-29, Ubuntu 24.04 under WSL, .NET 9.0.23): the whole test suite gives 801 passes, the same 72 failures as
Windows, and one more, `FirewallTests.What_is_in_the_job_ends_with_it` (a Windows job object of the launcher). `ServerProcessTests` also passed
on two cores with only three of the game's libraries there. Found and fixed: the server's private key and the password hashes were
readable by every user of the machine; they are now written for the server's own user only (`StateFiles.WriteAtomic`; no
difference on Windows). Not done: a rented machine, ARM, several matches at once.

Version 2.0.9, "Play online" (2026-12-29): the launcher joins the server whose invite was in `Launcher/online.txt` when it was built, and is
otherwise as before. Tested against `Server/linux/install.sh` on Ubuntu 24.04 under WSL, on this PC's own address: a whole match by two test
players from Windows through the encrypted port; the server killed (back in seconds, sign-ins valid); a ban (signed out, right password
refused) and its end; a backup, all data deleted, restored (same key, same runs, old sign-in valid); an ordinary user of the machine kept out of
the files of the data and backups, but not of the admin commands (the admin port on 127.0.0.1 asks for no password: documented, not fixed);
card pictures fetched and kept inside the locked-down service; the installer run again; the system restarted. Seen in the launcher: the first page in each way, with and without the button.
Found there and fixed: an old invite in the clipboard moved an online player to "Join a friend" at each start.
Not done: another Linux than Ubuntu 24.04, a rented machine, more than two players at once, bans by address.

Version 2.0.10 (2026-12-29), "Play online" used in the launcher itself, against the server on the test Linux with other ports than the usual:
Play online, Go online, Start drafting, Invite a friend, Leave lobby, Ladder and PLAY pressed; Hearthstone 37.2.0.0 opened on the starting hand
of a match against the computer. Found and fixed: a server started with another `--game-port` told players from elsewhere that port, which
their end of the tunnel does not have, so no match opened (the usual port was never affected); PLAY of someone banned or with a new password
opened a game that only said "offline". A ban takes a player out of a running match at once; the text said otherwise.

Version 2.0.11 (2026-12-29), a rented machine (6 cores, 12 GB, Ubuntu 24.04): installed with `Server/linux/install.sh`, comes back after a reboot,
a whole match by two test players over the internet through the encrypted port. Load, from one PC through SSH to the inner ports (the encrypted
port allows 40 connections an address): 100 players with a move a second, 95% answered in 141 ms; 240 players with five moves a second, 95% in
114 ms, no errors, two of six cores and 640 MB at most. Getting in is slower: about 10 new accounts or 7 whole automatic drafts a second (one
after the other, on purpose for passwords); more at once than that wait. `Many_players_at_once` in the tests does this again.
Found and fixed: a new draft waited without end for a connected game that had frozen or lost its network; now three seconds.

Version 2.0.12 (2026-12-29): the server has a domain, and the launcher and the website use it; the downloaded launcher signed in and got real
Hearthstone into a match by that name. Found and fixed on the way: an account deleted while its last match was still running came back when
the match ended (without a password, so nobody could sign in to it, but its name was taken for good), and a deleted player's draft stayed for
whoever took the name next.

Version 2.0.13 (2026-12-29): the open queue matches by the run's wins and losses together with the rating (four players on a real server process:
2-0 got 2-0, 0-0 got 1-0). The delete of 2.0.12 was tried on the rented server: a player deleted during a match was still gone after it ended.

Version 2.0.14 (2026-12-29): a PC on another network could not look up the server's name (hours old then). The launcher now tries the server's
number when the name fails in any way; the key is checked all the same. The website's download is the file of the GitHub release.

Version 2.0.15 (2027-01-01): no computer opponent in the open queue any more. Who is alone goes on searching, without a limit.
And a dashboard for whoever runs the server (`Admin/Dashboard.cs`): read only, on 127.0.0.1, off without `--dashboard-port`, not a service of the encrypted
port, and it answers only to the host names 127.0.0.1 and localhost (a web site cannot point its own name there).

## 5. Only a person can test

- A second PC, on the same and on a newer game version than the host's.
- A clean PC: SmartScreen on the unsigned exe, antivirus on the mod loader, under 15 GB free, a user name with non-ASCII letters, Hearthstone on another drive.
- The internet: a router with UPnP on and off, a shared provider address, the friend on another network, the port gone after a normal exit and after a kill.
- The network cut in the middle of a match for 30 seconds and for 3 minutes.
- A Mac, Intel and Apple Silicon.
- Display scaling at 125, 150 and 175 percent; one pass with Narrator and the keyboard only.
