@echo off
title DSH Virtual Desktop - Build and Deploy f56 (edge/cursor/z-order fixes)
:: Double-click this file on your own machine. Builds from this source dir.
:: ---------------------------------------------------------------------------
:: f56 (this script):
::  1) EDGE BUG: f55 fired KILLAPPS at the FIRST frame DSH disappeared, so a
::     short DSH process-name gap (restart/update) killed apps the user had
::     just opened inside the virtual desktop (Edge among them). dsvd.cs now
::     arms the cleanup at first detection and only sends KILLAPPS after a
::     400 ms (2 x 200 ms Poll ticks) confirmation that DSH is still gone.
::     If DSH comes back inside the window the cleanup is cancelled. Real
::     DSH exits are far longer than 400 ms, so the f55 stale-app fix is kept.
::     Read-only diagnostics log each msedge pid/session/title seen at kill
::     time. guestkey.cs is UNCHANGED (tag stays f43-killapps).
::  2) BIG WINDOW + SETTINGS: user clarified the big window must STAY in the
::     Windows taskbar (visible, opacity 1) but sit BEHIND the DSH main window
::     (not float above it). RaiseBigAboveOwner is replaced by
::     ParkBigBehindOwner: SetWindowPos(form, dshOwner, SWP_NOMOVE|SWP_NOSIZE|
::     SWP_NOACTIVATE) - no SW_HIDE, no HWND_TOPMOST/NOTOPMOST two-step raise.
::     Closing settings uses RaiseBig(false) to raise it back without focus.
::  3) VIRTUAL CURSOR: the GDI+ arrow is replaced by the user's solid-arrow
::     .cur assets (tools\assets\cursors\*.cur, 32/48/64 px, hotspot (1,1)).
::     blue.cur is the default (visible on light and dark backgrounds); change
::     the single const CursorAsset in dsvd.cs to switch color. LoadImage picks
::     the right frame, DrawIconEx + AlphaBlend draw into the existing layered
::     window path. Ripples are weakened to one faint ring; the 1 px click sink
::     is kept. Handles are released with DestroyCursor on exit.
::  guestkey.cs source UNCHANGED (tag still f43-killapps) -> NO child re-login.
::  Output renamed to 0.5.22f56. This script NEVER kills any process.
::  Close DSH yourself first.
:: ---------------------------------------------------------------------------
cd /d "C:\Users\19172\dsh-pub\inspect\dsh-virtual-desktop\tools"
set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "SRC=dsvd.cs"
set "GSRC=guestkey.cs"
set "OUT=dsvd_0.5.22f56.exe"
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

echo == 2/5  compile dsvd.cs - host: f56 edge/cursor/z-order fixes ==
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

:: COMPATIBILITY: guestkey.cs source did not change in f56, so the deployed tag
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
echo f56 changes dsvd.exe + index.js (client.js untouched; hard link loads on DSH restart).
echo Cursor assets are copied to %PROFILE%\assets\cursors\ (blue.cur is default).
echo NO child-session sign-out needed. dsvd.exe is a hard link: restart DSH.
echo.
echo Test 1: open Edge in the virtual desktop, then close DSH normally.
echo         guestkey.log should show cmd KILLAPPS once, ~400ms AFTER DSH is
echo         really gone; dsvd.log should show "KILLAPPS armed" then
echo         "dsh gone confirmed ... killing child session apps".
echo Test 2: open Big + DSH settings: big window must stay in the taskbar and
echo         sit BEHIND the DSH main window (not float above the settings card).
echo         Close settings: it comes back in front without stealing focus.
echo Test 3: vd_move / vd_click - the solid blue arrow tip lands exactly on the
echo         target point; click shows one faint ring + 1 px sink only.
echo Test 4: drag / resize the big window - cursor follows within one frame.
echo Test 5: click on top of the cursor -> click goes through (WS_EX_TRANSPARENT).
echo Test 6: idle ~5 min - dsvd.exe CPU ~0 (timer stops when queue is empty).
echo Test 7: REGRESSION - keyboard forwarding, page ownership, occupancy lock,
echo          vd_* tools, dot (f51/f53), stale-app cleanup after DSH restart.
pause
