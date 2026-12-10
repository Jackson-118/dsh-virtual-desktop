@echo off
setlocal
rem One-click elevated launcher for the DSH second-desktop backend.
rem Default: enable Windows Sandbox (feature + VM platform + hypervisorlaunchtype), then restart once.
rem   enable-second-desktop.cmd            -> enable
rem   enable-second-desktop.cmd hyperv     -> also enable the full Hyper-V role
rem   enable-second-desktop.cmd undo       -> put everything back (then restart)
set "PS1=%~dp0enable-second-desktop.ps1"
set "ARGS=-NoProfile -ExecutionPolicy Bypass -File \"%PS1%\" -Sandbox"
if /I "%~1"=="hyperv" set "ARGS=-NoProfile -ExecutionPolicy Bypass -File \"%PS1%\" -Sandbox -HyperV"
if /I "%~1"=="undo" set "ARGS=-NoProfile -ExecutionPolicy Bypass -File \"%PS1%\" -Undo"
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "Start-Process powershell.exe -Verb RunAs -ArgumentList '%ARGS%'"
endlocal
