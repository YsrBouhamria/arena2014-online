@echo off
rem Local addition (friend play): start THIS PC's private Hearthstone copy connected to a friend's OpenHS server.
rem   join-friend.bat <host address> <your name>
rem The host starts their server with:  run-local.bat host <their address>
rem This PC needs its own game copy with the OpenHS loader and plugin (setup.bat steps 1-3), but runs no server.
setlocal
if "%~2"=="" (
  echo Usage: join-friend.bat ^<host address^> ^<your name^>
  echo   e.g. join-friend.bat 192.168.1.20 Bob
  pause
  exit /b 1
)
set "SERVER=%~dp0"
set "SERVER=%SERVER:~0,-1%"
set "GAME=%SERVER%\..\Hearthstone main game"
if not exist "%GAME%\Hearthstone.exe" if exist "%SERVER%\..\..\Hearthstone.exe" for %%I in ("%SERVER%\..\..") do set "GAME=%%~fI"
if not exist "%GAME%\Hearthstone.exe" if exist "%SERVER%\..\Hearthstone.exe" for %%I in ("%SERVER%\..") do set "GAME=%%~fI"
if not exist "%GAME%\Hearthstone.exe" (
  echo The private game copy was not found next to this folder.
  pause
  exit /b 1
)
if not exist "%GAME%\BepInEx\plugins\HsLocalServer.dll" (
  echo The OpenHS plugin is not in "%GAME%" yet: run setup.bat first.
  pause
  exit /b 1
)
set "HS_LOCAL_SERVER=1"
set "HS_LOCAL_SERVER_HOST=%~1"
set "HS_LOCAL_SERVER_ACCOUNT=%~2"
rem a profile of its own per player name, so two game windows on one PC do not share settings and caches
set "APPDATA=%SERVER%\run\profile-%~2\Roaming"
set "LOCALAPPDATA=%SERVER%\run\profile-%~2\Local"
if not exist "%APPDATA%" mkdir "%APPDATA%"
if not exist "%LOCALAPPDATA%\Blizzard\Hearthstone" mkdir "%LOCALAPPDATA%\Blizzard\Hearthstone"
echo Connecting to %~1 as %~2 ...
start "" /d "%GAME%" "%GAME%\Hearthstone.exe" -launch
exit /b 0
