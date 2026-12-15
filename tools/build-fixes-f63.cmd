@echo off
title DSH Virtual Desktop - Build and Deploy f63 (recreate missing user-desktop Edge shortcut)
:: Double-click this file on your own machine. Builds from this source dir.
:: ---------------------------------------------------------------------------
:: f63 (this script): automatic recovery for "no Edge icon on any desktop".
::
::  Real event chain (fixed manually by lead before this build):
::    - f62 deleted C:\Users\Public\Desktop\Microsoft Edge.lnk (unwritable ACL);
::    - the user then manually deleted the USER-desktop copy
::      (C:\Users\19172\Desktop\Microsoft Edge.lnk) inside the virtual desktop
::      AND emptied the Recycle Bin, so that .lnk was gone for good;
::    - the lead restored it by copying the Start Menu master
::      (%APPDATA%\Microsoft\Windows\Start Menu\Programs\Microsoft Edge.lnk,
::      already patched in f60 with --user-data-dir=...\EdgeVD --no-first-run)
::      back to the user desktop - proving "copy the master" works and is simple.
::
::  Fix (guestkey.cs only, dsvd.cs tag only): DoFixEdgeShortcuts() gains a
::  recreate branch AFTER its scan loop. Trigger (conservative guard): the USER
::  desktop directory contains NO .lnk whose file name contains "edge"
::  (case-insensitive). If ANY Edge .lnk exists - including user-customized or
::  renamed ones - NOTHING is recreated or overwritten.
::  Master priority:
::    1. a Start Menu\Programs hit collected during the scan whose Arguments
::       already contain --user-data-dir=;
::    2. the fixed path %APPDATA%\...\Start Menu\Programs\Microsoft Edge.lnk;
::    3. a Start Menu\Programs hit without arguments (after copying, the same
::       argument-fix COM sequence is applied to the copy).
::  Copy uses File.Copy(master, <user desktop>\Microsoft Edge.lnk, overwrite:false).
::  Success logs "automation FIXEDGE recreated <target> (from <master>)";
::  every failure is log-only and never affects the scan.
::
::  Accepted side effect (decided in f60): host and child session share the same
::  Windows user, so the recreated .lnk appears on BOTH the real desktop and the
::  virtual desktop, launching Edge with the isolated EdgeVD profile.
::
::  BuildTag f62-edge -> f63-edge in BOTH guestkey.cs and dsvd.cs so the host
::  re-deploys guestkey.exe on next start. FIXEDGE queueing, EDGEGUARD and all
::  f27/f30/f42/f43/f45/f47/f57/f59/f60/f61/f62 behavior are UNCHANGED.
::
::  CHILD SESSION SIGN-OUT / RE-LOGIN IS REQUIRED ONCE after running this: the
::  running guestkey.exe in the child session must be replaced before the new
::  recreate branch and the new build tag take effect.
::
::  NOTE: index.js / client.js are NOT changed; f59 vd_open_edge still works.
::  This script NEVER kills any process. Close DSH yourself first.
:: ---------------------------------------------------------------------------
cd /d "C:\Users\19172\dsh-pub\inspect\dsh-virtual-desktop\tools"
set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "SRC=dsvd.cs"
set "GSRC=guestkey.cs"
set "OUT=dsvd_0.5.22f63.exe"
set "GOUT=guestkey.exe"
set "PROFILE=C:\Users\19172\.dsh\profiles\desktop\node_modules\@manbaout-08\dsh-virtual-desktop\tools"
set "DEPLOY=%APPDATA%\dsh-virtual-desktop"
set "TAG=f63-edge"
if not exist "%SRC%" (
  echo SOURCE NOT FOUND: %CD%\%SRC%
  pause
  exit /b 1
)
if not exist "%GSRC%" (
  echo SOURCE NOT FOUND: %CD%\%GSRC%
  pause
  exit /b 1
)
if not exist "assets\cursors\blue.cur" (
  echo CURSOR ASSET NOT FOUND: %CD%\assets\cursors\blue.cur
  pause
  exit /b 1
)
if not exist "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Management.dll" (
  echo WMI ASSEMBLY NOT FOUND: System.Management.dll
  pause
  exit /b 1
)

echo == 1/5  check running processes, nothing will be killed ==
tasklist /FI "IMAGENAME eq dsvd.exe" 2>nul | find /I "dsvd.exe" >nul
if not errorlevel 1 (
  echo.
  echo dsvd.exe is RUNNING. Close DSH normally first, then press any key.
  echo This script never kills a process; the copy below would fail otherwise.
  pause
)

echo == 2/5  compile dsvd.cs - host: f63 (tag f63-edge, FIXEDGE queue unchanged) ==
"%CSC%" /nologo /target:winexe /out:"%OUT%" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll "%SRC%"
if errorlevel 1 (
  echo.
  echo BUILD FAILED in dsvd.cs - copy the red error text to WorkBuddy.
  pause
  exit /b 1
)

echo == 3/5  compile guestkey.cs - child agent: f63-edge (FIXEDGE recreate branch) ==
"%CSC%" /nologo /target:winexe /out:"%GOUT%" /r:System.Management.dll "%GSRC%"
if errorlevel 1 (
  echo.
  echo BUILD FAILED in guestkey.cs - copy the red error text to WorkBuddy.
  pause
  exit /b 1
)

echo == 4/5  deploy dsvd.exe / guestkey.exe and cursor assets ==
copy /Y "%OUT%" "dsvd.exe" >nul
if errorlevel 1 (
  echo COPY TO DEV FAILED - DSH may still be running. Close it and retry.
  pause
  exit /b 1
)
copy /Y "dsvd.exe" "%PROFILE%\dsvd.exe" >nul
if errorlevel 1 (
  echo COPY TO PROFILE FAILED for dsvd.exe
  pause
  exit /b 1
)
xcopy /Y /I /Q "assets\cursors" "%PROFILE%\assets\cursors" >nul
if errorlevel 1 (
  echo COPY TO PROFILE FAILED for cursor assets
  pause
  exit /b 1
)
copy /Y "%GOUT%" "%PROFILE%\guestkey.exe" >nul
if errorlevel 1 (
  echo COPY TO PROFILE FAILED for guestkey.exe
  pause
  exit /b 1
)

:: f63: guestkey.cs DID change (tag f63-edge). Copy to DEPLOY + stamp version so
:: the host's ProbeGuestKeyVersion() sees the mismatch and refreshes it on start.
if not exist "%DEPLOY%" mkdir "%DEPLOY%" >nul 2>nul
copy /Y "%GOUT%" "%DEPLOY%\guestkey.exe" >nul 2>nul
if errorlevel 1 (
  echo NOTE: "%DEPLOY%\guestkey.exe" is in use by the running child session.
  echo       THIS IS EXPECTED. Sign out / re-enter the virtual desktop once so the
  echo       child session loads the new f63-edge guestkey.
) else (
  >"%DEPLOY%\guestkey.version" echo %TAG%
  echo guestkey deployed to %DEPLOY% with tag %TAG%
)

echo == 5/5  done ==
echo.
echo DONE. Start DSH normally, with NO --remote-debugging-port.
echo IMPORTANT: sign out / re-enter the virtual desktop ONCE after this build,
echo            otherwise the old guestkey runs and the recreate branch never runs.
echo The host sends FIXEDGE on connect exactly as in f60/f61/f62; no Win+R typing.
echo index.js / client.js were NOT changed in f63 (f59 vd_open_edge still works).
echo Cursor assets are copied to %PROFILE%\assets\cursors\ (blue.cur is default).
echo.
echo Test A (recreate): delete C:\Users\19172\Desktop\Microsoft Edge.lnk, restart
echo          DSH and reconnect. guestkey.log must show
echo          "automation FIXEDGE recreated C:\Users\19172\Desktop\Microsoft
echo          Edge.lnk (from ...Start Menu\Programs\Microsoft Edge.lnk)" and the
echo          desktop icon is back; its Arguments contain --user-data-dir=...EdgeVD.
echo Test B (guard): with any Edge .lnk still present on the user desktop, the
echo          log shows "FIXEDGE recreate skipped: user desktop still has an
echo          Edge .lnk" and NOTHING is copied or overwritten.
echo Test C (idempotent): on the next FIXEDGE scan the file exists, so the log
echo          shows "FIXEDGE recreate skipped: target already exists" or the
echo          guard line - recreated stays 0. No duplicates ever appear.
echo Test D (regression): f59 vd_open_edge / EDGE, f60 FIXEDGE on the writable
echo          .lnk files (idempotent skip), f62 delete fallback on the public
echo          copy (only when the user-desktop copy with EdgeVD args is missing),
echo          keyboard forwarding (f27), KILLAPPS (f43), page detect.
echo Test E: the recreated icon appears on BOTH the real desktop and the virtual
echo          desktop (shared desktop directory - accepted side effect since f60).
pause
