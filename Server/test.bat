@echo off
rem Build and run all server tests. 72 of the original project's tests fail here: they need its author's private
rem recordings. The tests of this fork alone: see ARENA2014.md.
dotnet test "%~dp0tests\HsServer.Tests" -c Release -nologo
if errorlevel 1 pause
