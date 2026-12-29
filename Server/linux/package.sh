#!/usr/bin/env bash
# Packs the server for a Linux machine of your own: Arena2014-build/own-server/arena-server-linux.tar.gz (x64). Run it in Git Bash on the PC
# where Launcher/package.sh works. On the machine: tar -xzf arena-server-linux.tar.gz && sudo bash arena-server/install.sh ADDRESS
# It holds Blizzard's files (your game's card data and three of its libraries): for your own server, never to pass on.
set -euo pipefail
cd "$(dirname "$0")/../.."
[ -z "$(git status --porcelain)" ] || echo "WARNING: uncommitted changes. The source that players can download from the server is the last commit, not what is built here."
git archive --format=zip -o Server/source.zip HEAD
dotnet build Server/src/HsServer/HsServer.csproj -c Release -o Server/run -nologo -v q
dotnet build Server/client/HsLocalServer/HsLocalServer.csproj -c Release -nologo -v q
mkdir -p Arena2014-build/own-server # (not beside Arena2014.exe, which is there to be passed on)
python - <<'PY'
import glob, os, tarfile
game = next((g for g in ("Hearthstone main game", "..", ".") if os.path.exists(g + "/Hearthstone.exe")), None) or exit("no game copy found: run Server\\setup.bat")
cards = max(glob.glob("Server/data/dbf-*"), default=None) or exit("no card data found: run Server\\setup.bat")
def clean(i):
    i.uid = i.gid = 0; i.uname = i.gname = "root"; i.mode = 0o755 if i.isdir() else 0o644
    return i
with tarfile.open("Arena2014-build/own-server/arena-server-linux.tar.gz", "w:gz", compresslevel=6) as t:
    def add(path, to): t.add(path, "arena-server/" + to, filter=clean)
    add("Server/linux/install.sh", "install.sh")
    for f in ("HsServer.dll", "HsServer.Protocol.dll", "HsServer.Rules.dll", "HsServer.deps.json", "HsServer.runtimeconfig.json"): add("Server/run/" + f, "app/Server/run/" + f)
    for f in os.listdir("Server/data"):
        if not f.startswith(("dbf-", "hsjson")): add("Server/data/" + f, "app/Server/data/" + f)
    add(cards, "app/Server/data/" + os.path.basename(cards))
    add("Server/source.zip", "app/Server/source.zip")
    add("LICENSE", "app/Server/src/LICENSE") # (Server/src marks the root folder)
    for f in ("Google.Protobuf.dll", "blizzard.bgssdk.dll", "blizzard.bgsclient.dll"): add(game + "/Hearthstone_Data/Managed/" + f, "app/game/" + f)
    # what a Mac player's setup asks the server for (Admin/DraftWeb.cs)
    add("Server/loader/BepInEx/unstripped_corlib", "app/Hearthstone main game/BepInEx/unstripped_corlib")
    add("Server/client/HsLocalServer/bin/Release/net48/HsLocalServer.dll", "app/Hearthstone main game/BepInEx/plugins/HsLocalServer.dll")
PY
ls -l Arena2014-build/own-server/arena-server-linux.tar.gz
