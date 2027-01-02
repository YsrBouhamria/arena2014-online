@echo off
rem Opens the dashboard of an Arena 2014 server in the browser, over ssh. usage: dashboard.cmd SSH-NAME
if "%~1"=="" (echo usage: dashboard.cmd SSH-NAME & pause & exit /b 1)
title Arena 2014 dashboard
rem (open already: only the page again)
curl -s -o nul --max-time 4 http://127.0.0.1:11260/ && (start http://127.0.0.1:11260/ & exit /b)
echo The dashboard opens in your browser. Close this window when you are done with it.
start "" /b cmd /c "ping -n 4 127.0.0.1 >nul & start http://127.0.0.1:11260/"
:again
ssh -N -o BatchMode=yes -o ExitOnForwardFailure=yes -o ServerAliveInterval=15 -o ServerAliveCountMax=2 -L 127.0.0.1:11260:127.0.0.1:1126 %1
echo Not connected. Trying again...
ping -n 6 127.0.0.1 >nul
goto again
