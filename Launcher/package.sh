#!/usr/bin/env bash
# Builds Arena2014.exe from this repository: the server, the client plugin, payload.zip (mod loader + plugin), server.zip
# (built server with its own .NET, its own data files and its source; never the card data exported from the game), then the launcher around them.
# Needs: Git Bash, Python, the .NET 9 SDK (server) and the .NET 10 SDK (launcher), and Server/setup.bat run once (the game
# copy and Server/data). Nothing of the game itself goes in.
# The source that goes with the program (AGPL) is the last commit, whole (Server/source.zip): commit before packaging.
# usage: Launcher/package.sh [output folder, default Arena2014-build]
set -euo pipefail
cd "$(dirname "$0")/.."
out="${1:-Arena2014-build}"
# "Play online" goes to the address in Launcher/online.txt. Not to one that only works here (a test).
if [ -f Launcher/online.txt ]; then
  ! grep -qvE '^arena2014://[A-Za-z0-9.-]+:[0-9]+/[A-Za-z0-9_-]{43}[[:space:]]*$' Launcher/online.txt || { echo "Launcher/online.txt has a line that is not an invite"; exit 1; }
  if grep -qE '//(localhost|0\.|127\.|10\.|192\.168\.|169\.254\.|172\.(1[6-9]|2[0-9]|3[01])\.|100\.(6[4-9]|[7-9][0-9]|1[01][0-9]|12[0-7])\.)' Launcher/online.txt; then echo "Launcher/online.txt has a private address: nobody else could reach it"; exit 1; fi
else echo "No Launcher/online.txt: this program gets no \"Play online\" button."; fi
[ -z "$(git status --porcelain)" ] || echo "WARNING: uncommitted changes. The source packed with the program is the last commit, not what is built here."
git archive --format=zip -o Server/source.zip HEAD
dotnet build Server/src/HsServer/HsServer.csproj -c Release -o Server/run -nologo -v q
rm -rf Launcher/obj/run
dotnet publish Server/src/HsServer/HsServer.csproj -c Release -r win-x64 --self-contained -p:SatelliteResourceLanguages=en -o Launcher/obj/run -nologo -v q
dotnet build Server/client/HsLocalServer/HsLocalServer.csproj -c Release -nologo -v q
python - <<'PY'
import os, zipfile
def tree(z, root, prefix, skip=("\0",)):
    for d, dirs, files in os.walk(root):
        dirs[:] = [x for x in dirs if x not in ("bin", "obj") and not x.startswith(skip)]
        for f in files:
            if f in ("local.json", "local.hs.recorder.cfg") or f.endswith(".pdb"): continue  # (the recorder's settings: `HsServer update` writes its own)
            p = os.path.join(d, f)
            z.write(p, prefix + os.path.relpath(p, root).replace(os.sep, "/"))
with zipfile.ZipFile("Launcher/payload.zip", "w", zipfile.ZIP_DEFLATED) as z:
    tree(z, "Server/loader", "", skip=("plugins",))
    z.write("Server/client/HsLocalServer/bin/Release/net48/HsLocalServer.dll", "BepInEx/plugins/HsLocalServer.dll")
with zipfile.ZipFile("Launcher/server.zip", "w", zipfile.ZIP_DEFLATED) as z:
    # run/local.json is this PC's own setup (written at each start): left out. So is everything exported from the game
    # (data/dbf-*, and data/hsjson, a download to check it against): a host's launcher reads it from their own game.
    for d in ("src", "data", "client"):
        tree(z, "Server/" + d, "Server/" + d + "/", skip=("logs", "state", "dbf-", "hsjson"))
    # (the tool that reads it: put into the game copy for that one run only, `HsServer update`)
    z.write("Server/loader/BepInEx/plugins/HsRecorder.dll", "Server/loader/BepInEx/plugins/HsRecorder.dll")
    tree(z, "Launcher/obj/run", "Server/run/")
    for f in ("Directory.Build.props", "Version.props", "HsServer.sln", "ADMIN.md", "admin.bat", "source.zip"):
        z.write("Server/" + f, "Server/" + f)
    z.write("LICENSE", "Server/LICENSE")
    for f in ("Program.cs", "Tunnel.cs", "Firewall.cs", "GameCopy.cs", "Job.cs", "Arena2014.csproj", "Arena2014.ico"):
        z.write("Launcher/" + f, "Launcher/" + f)
# nothing of the game may be in what gets sent around: its card data, its own program files
for name in ("Launcher/server.zip", "Launcher/payload.zip", "Server/source.zip"):
    bad = [n for n in zipfile.ZipFile(name).namelist() if "/dbf-" in n or "/hsjson/" in n or os.path.basename(n).lower() in
           ("assembly-csharp.dll", "hearthstone.exe", "dbf.unity3d", ".product.db") or "blizzard" in n.lower() and n.lower().endswith(".dll")]
    if bad: raise SystemExit(f"{name} holds game files: {bad[:5]}")
PY
dotnet publish Launcher/Arena2014.csproj -c Release -o "$out" -nologo -v q
ls -l "$out/Arena2014.exe"
