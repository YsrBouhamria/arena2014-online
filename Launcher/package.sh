#!/usr/bin/env bash
# Builds Arena2014.exe from this repository: the server, the client plugin, payload.zip (mod loader + plugin), server.zip
# (built server, its data and its source), then the launcher around them. Run from Git Bash; needs Python, the .NET 9 and
# 10 SDKs and Server/data (setup.bat exports it from your own game). Nothing of the game itself goes in.
# usage: Launcher/package.sh [output folder, default Arena2014-build]
set -euo pipefail
cd "$(dirname "$0")/.."
out="${1:-Arena2014-build}"
dotnet build Server/src/HsServer/HsServer.csproj -c Release -o Server/run -nologo -v q &
server=$!
dotnet build Server/client/HsLocalServer/HsLocalServer.csproj -c Release -nologo -v q
wait $server
python - <<'PY'
import os, zipfile
def tree(z, root, prefix, skip=()):
    for d, dirs, files in os.walk(root):
        dirs[:] = [x for x in dirs if x not in ("bin", "obj") and x not in skip]
        for f in files:
            if f == "local.json" or f.endswith(".pdb"): continue
            p = os.path.join(d, f)
            z.write(p, prefix + os.path.relpath(p, root).replace(os.sep, "/"))
with zipfile.ZipFile("Launcher/payload.zip", "w", zipfile.ZIP_DEFLATED) as z:
    tree(z, "Server/loader", "", skip=("plugins",))
    z.write("Server/client/HsLocalServer/bin/Release/net48/HsLocalServer.dll", "BepInEx/plugins/HsLocalServer.dll")
with zipfile.ZipFile("Launcher/server.zip", "w", zipfile.ZIP_DEFLATED) as z:
    # run/local.json is this PC's own setup (written at each start): left out
    for d in ("src", "data", "run", "client"):
        tree(z, "Server/" + d, "Server/" + d + "/", skip=("logs", "state"))
    for f in ("Directory.Build.props", "HsServer.sln", "ADMIN.md"):
        z.write("Server/" + f, "Server/" + f)
    z.write("LICENSE", "Server/LICENSE")
    for f in ("Program.cs", "Arena2014.csproj"):
        z.write("Launcher/" + f, "Launcher/" + f)
PY
dotnet publish Launcher/Arena2014.csproj -c Release -o "$out" -nologo -v q
ls -l "$out/Arena2014.exe"
