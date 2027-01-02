# Arena 2014

Hearthstone's Arena as it was in 2014, for you and a friend: draft thirty cards from Classic, Naxxramas and Goblins vs Gnomes,
then play each other in the real game until twelve wins or three losses. One of you hosts, the other pastes an invite.
The match runs on the host's PC, not on Blizzard's servers.

![Picking card 12 of 30 in the launcher](docs/draft.jpg)

It is a fork of [OpenHS-Server](https://github.com/Renovice/OpenHS-Server), a community Hearthstone server. The Arena, the
two-player matches and the Windows launcher are this fork's; the server and its rules engine are the original project's.

> Hearthstone is © Blizzard Entertainment. This project is not affiliated with or endorsed by Blizzard.
> No program files, pictures or sounds of the game are included: they are copied from **your own** Hearthstone install. The rules engine
> comes with a list of the cards (names, texts, numbers), as in the original project. The cards in the pictures on this page are Blizzard's.
> Mods are against Blizzard's terms of service. This one goes into a separate copy of the game; your real install is not changed.

**On this page:** [What you need](#what-you-need) · [Host a game](#host-a-game) · [Play online](#play-online) · [Join a friend](#join-a-friend) ·
[Draft and play](#draft-and-play) · [On a Mac](#on-a-mac) · [How to...](#how-to) · [When something goes wrong](#when-something-goes-wrong) ·
[How it works](#how-it-works) · [What has been tested](#what-has-been-tested) · [Build it yourself](#build-it-yourself) ·
[The original server](#the-original-server-without-the-arena) · [Licence](#licence)

## What you need

| For | You need |
|---|---|
| **Both players** | Hearthstone installed through Battle.net, the same version on both PCs |
| **Disk space** | About 15 GB free: the launcher makes its own copy of the game (about 12 GB) |
| **Windows** | 64-bit, and the same `Arena2014.exe` on both PCs. It needs nothing else: the server and .NET are inside |
| **A Mac** | Can join, not host. See [On a Mac](#on-a-mac) |

Download `Arena2014.exe` from [the latest release](../../releases/latest) or from [arena2014.top](https://arena2014.top), or
[build it yourself](#build-it-yourself). It is one file. It is not signed, so Windows SmartScreen may warn at the first start.

## Host a game

![The launcher's first page, set to host](docs/host.jpg)

1. Start `Arena2014.exe` and choose **Host a game**.
2. Choose how your friend reaches you:

   | Choice | For |
   |---|---|
   | **Over the internet** | A friend anywhere. Opens one encrypted port (TCP 1125) on your router while you host, and closes it afterwards |
   | **One of your networks** | A friend in your home, or on the same private network such as Tailscale or Hamachi |
   | **Only this PC** | Looking around on your own |

3. Type a name and a password of 8 or more characters, one you use nowhere else. The first time, that makes your account.
4. Press **Host**. The first time, the launcher copies Hearthstone, then opens the copy once to read the card data and closes it again. That takes several minutes.
5. Press **Invite a friend**. The invite is now in your clipboard: send it in any chat.
6. If the page says *Windows is keeping your friend out*, press **Let friends in** and confirm.

Keep the launcher open while you play: the server ends with it.

## Play online

The downloaded launcher has a third button, **Play online**, for the public server: type a name and a password, press **Go online**,
draft and press **PLAY**. You get a player whose wins and losses in this run, and rating, are close to yours. A launcher you build yourself has no such button
until you give it a server. How to run one: [ARENA2014.md](ARENA2014.md).

## Join a friend

1. Copy the invite your friend sent. It starts with `arena2014://`.
2. Start `Arena2014.exe` and choose **Join a friend**. The invite is filled in from the clipboard.
3. Type a name and a new password. That makes your account on your friend's server.
4. Press **Join**. The first time, the launcher copies Hearthstone. You land in your friend's lobby.

The same invite goes on working another day, as long as the host's address stays the same.

## Draft and play

1. Press **Start drafting**, choose one of three heroes, then one of three cards, thirty times: click, or press `1`, `2` or `3`.
   Picks 1, 10, 20 and 30 are rare or better. **Pick the rest for me** finishes the draft at random.
2. Press **PLAY**. Hearthstone opens and goes straight to your starting hand. For the next match, press Play in the game.
3. Twelve wins or three losses end the run and delete the deck. **Retire this run** ends it early.

![A finished deck with two wins and one loss, in a lobby with a friend](docs/ready.jpg)

| | Who you play | Rated |
|---|---|---|
| **In a lobby** | Only each other. PLAY waits for your friend for as long as it takes | No |
| **Without a lobby** | The player on this server with the closest record and rating. PLAY searches until someone comes: there is no computer opponent | Yes |

Turns are timed like the live game (75 seconds at most). If a connection drops, that player has 120 seconds to come back.

## On a Mac

A Mac player joins from the Terminal and drafts in the browser. This has not been tried on a real Mac yet.

1. The Windows host opens **Menu**, **Copy setup line for a friend on a Mac**, and sends it.
2. On the Mac, with Hearthstone installed in `/Applications`, paste the line into Terminal. It copies the game to `~/Arena2014` and puts *Arena 2014* on the Desktop.
3. The draft page opens in the browser: create the account and draft there.
4. Back in Terminal, type the password once, then press Return to play.

<img src="docs/web.jpg" alt="The draft page in the browser" width="640">

## How to...

| I want to | Do this |
|---|---|
| **Change my password** | Menu, *Change password* |
| **Get in after forgetting it (host)** | Type a new password on the first page, press *Host*, then *Forgot password* |
| **Help a friend who forgot theirs** | The host: Menu, *New password for a friend*. The friend types it once and can change it |
| **Play after a Hearthstone patch** | Both: update in Battle.net, then Menu, *Update the game copy* |
| **Join a lobby with only its code** | *I have a code*, on the same server |
| **See who is best** | Menu, *Ladder* |
| **Host differently, or join someone else** | Menu, *Host or join another game* |
| **Give cards, look at accounts, ban a player** | The commands in [Server/ADMIN.md](Server/ADMIN.md) |
| **Remove everything** | Delete `%LOCALAPPDATA%\Arena2014` (game copy, accounts, decks) and the *Arena 2014* rule in Windows Firewall |

## When something goes wrong

| What you see | What to do |
|---|---|
| *Your router did not open the port itself* | Forward TCP 1125 to the address it names, in your router's settings |
| *Your provider shares your public address with others* | Friends cannot reach you that way: use a private network such as Tailscale, and host on that |
| *Nobody answers there* | The host's launcher must be open and hosting. An invite for a home network only works on that network |
| *The mod loader (winhttp.dll) was removed* | Your antivirus did that: allow the folder it names, and try again |
| *Use the same Arena2014.exe on both PCs* | The two launchers differ: both take the newer one |
| *You are currently offline*, in a match | The server restarted. Press Reconnect within 120 seconds; if the game closes, press PLAY in the launcher |
| The server stopped while starting | Its log is in `Server\logs`, in the folder the message names |

## How it works

```mermaid
flowchart LR
  subgraph friend["Your friend's PC"]
    fg["Hearthstone (copy)"] <--> fl["Launcher<br/>127.0.0.2"]
  end
  subgraph host["Your PC"]
    door["Encrypted port<br/>TCP 1125"] <--> srv["Server"]
    srv <--> hg["Hearthstone (copy)"]
    hl["Launcher"] --> srv
  end
  fl <-->|"TLS, checked against<br/>the key in the invite"| door
```

- Only port 1125 is open to others. Before signing in, it gives a stranger the sign-in and the Mac setup files, nothing else. All the server's
  other ports listen on the host's PC only.
- The invite carries the server's key. A launcher sends nothing to a server with another one.
- Passwords are stored on the host as salted hashes. The launcher keeps a 30-day credential instead of the password, encrypted for your Windows user.
- What it contacts apart from your friend: `art.hearthstonejson.com` for card pictures (each once: the launcher and the host's server keep them on
  the PC, and a Mac gets them from the host), and `api.ipify.org` or
  `checkip.amazonaws.com` for your public address when you host over the internet. A Mac's setup also gets BepInEx from GitHub.

Lobbies, ratings, timers, restarts, ports and every option in detail: [ARENA2014.md](ARENA2014.md).

## What has been tested

| What | How |
|---|---|
| Accounts, lobbies, drafts, the encrypted port, and a whole match between two test players over it | Automatic tests, on one PC |
| The launcher's pages | Clicked through on one PC with Windows 11 |
| A match in Hearthstone itself | Two players: with earlier versions, not since 2.0.4. Against the computer: started with 2.0.10, not played through |
| The server on Linux: installing, updating, a crash, a ban, a backup put back, and a whole match with two test players from Windows | On Ubuntu 24.04 inside Windows ([how](ARENA2014.md)) |
| "Play online" in the launcher | Pressed through on one PC, up to the starting hand of a match against the computer (2.0.10) |
| A rented Linux server: a whole match over the internet, and 240 simulated players at once | With test players (2.0.11), not yet with Hearthstone itself |
| Two PCs, hosting over the internet from home, a real Mac | **Not yet** |

What is open, and what only a person can test: [AUDIT.md](AUDIT.md).

## Build it yourself

Needs Windows, Hearthstone, Git Bash, Python, the [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) (server) and the
[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (launcher).

1. Run `Server\setup.bat` once. It makes the game copy, builds the server and exports the card data from your game.
2. Commit your changes: the program carries the source of the last commit. Close the launcher, the server and the game.
3. In Git Bash:

   ```bash
   Launcher/package.sh
   ```

The result is `Arena2014-build/Arena2014.exe`.

**Tests:** `dotnet test Server/tests/HsServer.Tests`. 72 of the original project's tests fail here, because they need its author's
private recordings. The fork's own tests, and how to try two launchers on one PC, are in [ARENA2014.md](ARENA2014.md).

## The original server, without the Arena

OpenHS Server plays the real client against a local C# server: collection, decks, packs, crafting, quests, ranked, the
Dalaran Heist, the shop and events. Its goal is every card, mode and adventure working like the live game.

| Part | Where |
|---|---|
| **Rules engine**, a fork of SabberStone extended to the current cards | `Server/src/HsServer.Rules` |
| **Server** | `Server/src/HsServer` |
| **Client plugin** (BepInEx) that points a copy of the game at the server | `Server/client` |
| **Launcher** (this fork) | `Launcher` |

To use it on its own you need Windows, Hearthstone and the .NET 9 SDK:

1. Copy your Hearthstone folder somewhere else, e.g. `D:\PrivateHS`, and put this repository in a folder inside the copy.
   (Not inside a Hearthstone folder? Then `setup.bat` makes the copy itself, as `Hearthstone main game` next to `Server`.)
2. Run `Server\setup.bat` once. The copy of the game opens by itself and closes again.
3. Run `Server\run-local.bat`: the server starts and the copy opens, connected to it.

- **Accounts:** the first start makes the account `default`. `Server\account.bat` picks, makes, renames, deletes or restores one;
  `run-local.bat player Bob` starts as Bob.
- **Commands** for cards, currencies, events and resets: [Server/ADMIN.md](Server/ADMIN.md), typed in the server window or through `Server\admin.bat`.
- **After a Hearthstone patch:** close the game and run `Server\update.bat`.

## Contributing

- Card scripts are in `Server/src/HsServer.Rules/src/CardSets/HsServer/`. The rule: fix the shared mechanic, never one card by
  name. `Server/src/HsServer/Tools` has the checking tools (`HsServer golden`, `soak`, `livecheck`, `cards`...).
- The original project collects recordings of live games: [OpenHS Recorder](https://github.com/Renovice/OpenHS-Recorder) makes and packs them (BattleTags removed).
- In a pull request, describe what changed and how you checked it.

## Licence

AGPL-3.0, like the original project and the SabberStone rules engine: see `LICENSE` and `Server/src/HsServer.Rules/LICENSE-SabberStone.txt`.
The program carries its own source: Menu, *Licence and source code*, or the link at the bottom of the web draft page.

`Server/loader` holds other people's work, unmodified: BepInEx 5.4.23 and Unity Doorstop 4 (LGPL-2.1), and Mono libraries,
Newtonsoft.Json and UniTask (MIT). Their licences and sources are in `Server/loader/BepInEx/NOTICE.txt`.
