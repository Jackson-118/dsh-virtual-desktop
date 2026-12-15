@echo off
title DSH Virtual Desktop - Build and Deploy f57 (dot / cursor size / z-order / edge)
:: Double-click this file on your own machine. Builds from this source dir.
:: ---------------------------------------------------------------------------
:: f57 (this script):
::  1) DOT POSITION: with a "background task N" capsule in the top bar the dot
::     sat ~66 px left of the capsule instead of hugging its left edge (10 px).
::     Root cause: the probe matched a TEXT node inside the capsule, the left
::     neighbour window (220 px) could catch the 675 px wide chat rows, and the
::     geometric fallback treated the capsule's wrapper div (wider than the
::     visible pill) as an obstacle and pushed the dot left again.
::     Fix (client.js only): resolve the visible capsule element (nearest
::     button/trigger ancestor) and place the dot from ITS border box; shrink
::     the neighbour window to 120 px and require a button-sized element;
::     ignore capsule ancestors / wide containers in the fallback; clear the
::     stale bgTaskActive flag when the capsule disappears.
::  2) CURSOR SIZE: f56 picked the 32 px frame from the clamped uiScale, so a
::     640x360 big window showing a 1920x1080 desktop drew a 32 px arrow (3x
::     too big). Now target px = clamp(round(32 * realScale), 8, 48) where
::     realScale = min(client/desktop) without the 0.6 clamp. Source frame is
::     still 32/48/64 (smallest frame >= target) and DrawIconEx scales it down
::     to target; hotspot (1,1) is scaled by target/32 so the tip stays on the
::     target point. Everything else (blue default, faint ring, 1 px sink,
::     scroll arrows, fade, click-through, no topmost, idle timer stop,
::     handle release, fallback arrow) is unchanged.
::  3) BIG WINDOW + SETTINGS: user clarified the big window must look EXACTLY
::     the same whether the settings dialog is open or not - same z-order,
::     same taskbar state, no parking behind DSH (f56), no raise-to-front on
::     close, no SW_HIDE. ParkBigBehindOwner is replaced by
::     EnsureBigVisibleInSettings (opacity fix + show-if-hidden only, zero
::     SetWindowPos). SyncSuspend resume no longer calls RaiseBig(false).
::     The suspended flag / keyboard-forwarding gate is untouched.
::  4) EDGE: read-only diagnostics only. LogEdgeStateOnce prints one line on
::     the first EnterBig with msedge counts per session plus whether the
::     default Edge profile is exclusively locked by the console-session
::     browser (Chromium <User Data>\lockfile). That lock is what stops Edge
::     from opening inside the virtual desktop while the user's own Edge is
::     running on the main desktop (same user, same profile, two sessions).
::     guestkey.cs is UNCHANGED (tag stays f43-killapps) -> NO child re-login.
::  Output renamed to 0.5.22f57. This script NEVER kills any process.
::  Close DSH yourself first.
:: ---------------------------------------------------------------------------
cd /d "C:\Users\19172\dsh-pub\inspect\dsh-virtual-desktop\tools"
set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "SRC=dsvd.cs"
set "GSRC=guestkey.cs"
set "OUT=dsvd_0.5.22f57.exe"
set "GOUT=guestkey.exe"
set "PROFILE=C:\Users\19172\.dsh\profiles\desktop\node_modules\@manbaout-08\dsh-virtual-desktop\tools"
set "DEPLOY=%APPDATA%\dsh-virtual-desktop"
set "TAG=f43-killapps"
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
if not exist "dsh.ico" (
  echo ICON NOT FOUND: %CD%\dsh.ico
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

echo == 2/5  compile dsvd.cs - host: f57 cursor size / z-order / edge diag ==
"%CSC%" /nologo /target:winexe /out:"%OUT%" /win32icon:dsh.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll "%SRC%"
if errorlevel 1 (
  echo.
  echo BUILD FAILED in dsvd.cs - copy the red error text to WorkBuddy.
  pause
  exit /b 1
)

echo == 3/5  compile guestkey.cs - child agent: unchanged f43-killapps source ==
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

:: COMPATIBILITY: guestkey.cs source did not change in f57, so the deployed tag
:: must stay f43-killapps. The child session keeps its current guestkey.exe and
:: does NOT need a sign-out / re-login.
if not exist "%DEPLOY%" mkdir "%DEPLOY%" >nul 2>nul
copy /Y "%GOUT%" "%DEPLOY%\guestkey.exe" >nul 2>nul
if errorlevel 1 (
  echo NOTE: "%DEPLOY%\guestkey.exe" is in use by the child session (expected).
  echo       The running guestkey.exe is already f43-killapps and compatible.
  echo       dsvd.exe re-copies it on next start if a refresh is ever needed.
) else (
  >"%DEPLOY%\guestkey.version" echo %TAG%
  echo guestkey deployed to %DEPLOY% with tag %TAG%
)

echo == 5/5  done ==
echo.
echo DONE. Start DSH normally, with NO --remote-debugging-port.
echo f57 changes dsvd.exe + client.js (hard link loads on DSH restart); index.js untouched.
echo Cursor assets are copied to %PROFILE%\assets\cursors\ (blue.cur is default).
echo NO child-session sign-out needed. dsvd.exe is a hard link: restart DSH.
echo.
echo Test 1: top bar - start a background task so the "background task N" capsule
echo         appears. The dot must sit right next to the capsule's left edge
echo         (10 px gap, same row, vertically centred), NOT far to the left.
echo         Remove the task: the dot slides back to the anchor, no flying.
echo Test 2: vd_move - the arrow in the 640x360 big window is now about 11 px
echo         (was 32 px). mini 320x180 -> 8 px. 1:1 fullscreen -> 32 px.
echo         Tip still lands on the target point; ring + 1 px sink unchanged.
echo Test 3: big window + open DSH settings: big window keeps its EXACT
echo         z-order, position and taskbar button (no parking behind DSH, no
echo         jumping to front when settings close). Keyboard still not
echo         forwarded into the virtual desktop while settings are open.
echo Test 4: dsvd.log gets ONE line "edge state (enter-big): total=... 
echo         console(...)=... child(...)=... defaultProfileLock=...".
echo Test 5: REGRESSION - dot on sidebar open (hidden), dot colour logic,
echo         vd_* tools, page ownership, KILLAPPS on real DSH exit.
pause
