@echo off
rem Double-click: makes the one AmxEventsFormPoc.exe, with .NET built in, and opens its folder.
rem Copy that exe to any 64-bit Windows PC and run it: nothing to install.
cd /d "%~dp0"
dotnet publish AmxEventsFormPoc -c Release -o publish
if errorlevel 1 (
  echo.
  echo Publish failed: the reason is in the lines above.
  pause
  exit /b 1
)
rem A debug-symbols file a package ships; not needed to run.
del /q publish\*.pdb 2>nul
start "" explorer publish
