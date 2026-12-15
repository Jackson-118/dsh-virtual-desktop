@echo off
title DSH Virtual Desktop - Build and Deploy f59 (dot floor / big-settings / Edge tool)
:: Double-click this file on your own machine. Builds from this source dir.
:: ---------------------------------------------------------------------------
:: f59 (this script): three real-machine fixes + new Edge tool.
::
::  Problem A (client.js only, takes effect on DSH restart; hard link):
::   - final hard floor for mode=1: dot.left >= pill.left - 24 - clearance - 6
::     (closes "dot runs 65px away from the background-task pill" regardless of which
::     upstream step mis-computes). One-shot console.debug on floor fire.
::
::  Problem B (dsvd.cs + index.js):
::   - index.js writeUi(): area-only /view no longer rewrites a stale 'mini'
::     ui.json mode while the host is big (root cause of "close settings ->
::     big window snaps back to mini");
::   - dsvd.cs CheckUi(): ignores big->mini switch requests while the big
::     window is visible (defensive second gate). User-initiated mini paths
::     (X / title dblclick / settings) bypass ui.json and are untouched.
::   - NOTE: the big-window z-order decoupling vs settings was ALREADY in
::     f57 source (EnsureBigVisibleInSettings, no SetWindowPos). The user's
::     "goes behind DSH" report was from the still-deployed f56 exe. THIS
::     script rebuilds dsvd.exe so f57+f58+f59 all take effect together.
::
::  Problem C (guestkey.cs + dsvd.cs + index.js):
::   - new tool vd_open_edge -> vd-cmd.json {op:'edge'} -> host -> pipe "EDGE"
::     -> guestkey Process.Start msedge.exe --user-data-dir=%LOCALAPPDATA%\EdgeVD
::        --no-first-run  (separate profile, no cross-session lock fight).
::   - BuildTag f43-killapps -> f59-edge in BOTH dsvd.cs and guestkey.cs.
::
::  CHILD SESSION SIGN-OUT / RE-LOGIN IS REQUIRED ONCE after running this:
::  the running guestkey.exe in the child session must be replaced to understand
::  the new EDGE command. Re-enter the virtual desktop (log out/in of the child
::  session) one time; after that vd_open_edge works.
::
::  This script NEVER kills any process. Close DSH yourself first.
:: ---------------------------------------------------------------------------
cd /d "C:\Users\19172\dsh-pub\inspect\dsh-virtual-desktop\tools"
set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "SRC=dsvd.cs"
set "GSRC=guestkey.cs"
set "OUT=dsvd_0.5.22f59.exe"
set "GOUT=guestkey.exe"
set "PROFILE=C:\Users\19172\.dsh\profiles\desktop\node_modules\@manbaout-08\dsh-virtual-desktop\tools"
set "DEPLOY=%APPDATA%\dsh-virtual-desktop"
set "TAG=f59-edge"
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

echo == 1/5  check running processes, nothing will be killed ==
tasklist /FI "IMAGENAME eq dsvd.exe" 2>nul | find /I "dsvd.exe" >nul
if not errorlevel 1 (
  echo.
  echo dsvd.exe is RUNNING. Close DSH normally first, then press any key.
  echo This script never kills a process; the copy below would fail otherwise.
  pause
)

echo == 2/5  compile dsvd.cs - host: f59 (big-settings guard + edge op, no whale icon) ==
"%CSC%" /nologo /target:winexe /out:"%OUT%" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll "%SRC%"
if errorlevel 1 (
  echo.
  echo BUILD FAILED in dsvd.cs - copy the red error text to WorkBuddy.
  pause
  exit /b 1
)

echo == 3/5  compile guestkey.cs - child agent: f59-edge (new EDGE command) ==
"%CSC%" /nologo /target:winexe /out:"%GOUT%" "%GSRC%"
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

:: f59: guestkey.cs DID change (tag f59-edge). Copy to DEPLOY + stamp version so
:: the host's ProbeGuestKeyVersion() sees the mismatch and refreshes it on start.
if not exist "%DEPLOY%" mkdir "%DEPLOY%" >nul 2>nul
copy /Y "%GOUT%" "%DEPLOY%\guestkey.exe" >nul 2>nul
if errorlevel 1 (
  echo NOTE: "%DEPLOY%\guestkey.exe" is in use by the running child session.
  echo       THIS IS EXPECTED. Sign out / re-enter the virtual desktop once so the
  echo       child session loads the new f59-edge guestkey (needed for vd_open_edge).
) else (
  >"%DEPLOY%\guestkey.version" echo %TAG%
  echo guestkey deployed to %DEPLOY% with tag %TAG%
)

echo == 5/5  done ==
echo.
echo DONE. Start DSH normally, with NO --remote-debugging-port.
echo IMPORTANT: sign out / re-enter the virtual desktop ONCE after this build,
echo            otherwise the old guestkey will ignore the new EDGE command.
echo client.js / index.js are hard links: DSH restart loads them (no rebuild).
echo Cursor assets are copied to %PROFILE%\assets\cursors\ (blue.cur is default).
echo.
echo Test A: background task pill visible -> dot stays ~10px to its left, not 65px.
echo          If it still runs far, read dot-diag.json bg.floorLeft / bg.floorFired
echo          and the one-shot console line "[dvd] dot f59 floor: ...".
echo Test B: mini -^> big (window mode) -^> open/close settings: big window stays
echo          big and keeps its z-order (no snap back to mini, no drop behind DSH).
echo Test C: ask the AI to call vd_open_edge -> Edge opens in the virtual desktop
echo          with an isolated %LOCALAPPDATA%\EdgeVD profile; real desktop Edge
echo          is untouched. guestkey.log shows "guestkey build f59-edge" + EDGE.
echo Test D: REGRESSION - dot render, keyboard forwarding, page detect, occupancy
echo          lock, vd_* tools, KILLAPPS on real DSH exit, f58 no whale icon.
pause
