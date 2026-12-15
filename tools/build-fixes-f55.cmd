@echo off
title DSH Virtual Desktop - Build and Deploy f55 (stale app cleanup + perf)
:: Double-click this file on your own machine. Builds from this source dir.
:: ---------------------------------------------------------------------------
:: f55 (this script):
::  1) Virtual mouse cursor overlay on the HOST side (design: tools\f53-virtual-
::     cursor-design.md). dsvd.cs gains ONE new owned layered window class
::     (CursorOverlay : Form, Owner = host form, WS_EX_LAYERED | WS_EX_TRANSPARENT
::     | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW) that only covers the host form's
::     CLIENT area. It is NEVER an independent topmost / full-screen click-
::     through window (handoff 8, rule 1): it can never float over other apps.
::  2) vd_move / vd_click / vd_scroll now also push ONE visual notification into
::     the host-side animation state machine (CursorAnim: queue cap 32, 16 ms
::     timer that only runs while animating, idle = zero CPU / zero repaint).
::     move = ~140 ms easeOutCubic slide, click = double ripple ~420 ms + 1 px
::     sink, scroll = up/down chevron ~360 ms.
::  3) The bytes sent to guestkey are UNCHANGED (batches.Add lines untouched),
::     guestkey.cs SOURCE IS UNCHANGED (tag stays f43-killapps), DSH internals
::     untouched, no RDP ActiveX change -> NO sign-out / re-login needed.
::  f55 (this round):
::   1) BUGFIX: stale child-session apps after "quit DSH -> reopen DSH".
::      - dsvd.cs: KILLAPPS now fires at FIRST detection of DSH gone (not only
::        at the 4s exit), so a <4s DSH restart can no longer skip the cleanup.
::      - index.js: stopHost()/resetForDshSession() send KILLAPPS through the
::        guestkey named pipe BEFORE taskkill /F (force-kill bypasses host exit).
::   2) PERF: RaiseBigAboveOwner skips redundant z-order writes when already
::      directly above DSH; FindDshOwner log throttled to 2s.
::   guestkey.cs source UNCHANGED (tag still f43-killapps) -> NO child re-login.
::  4) Coordinates: x/y are CHILD-SESSION PIXELS (same domain as vd_*), mapped
::     with scale = min(cw/dw, ch/dh) + centered offset (SmartSizing). If a real
::     machine test shows SmartSizing STRETCHES instead, flip the single const
::     UniformScale in CursorOverlay (see design 2.3).
::  Output renamed to 0.5.22f55. This script NEVER kills any process.
::  Close DSH yourself first.
:: ---------------------------------------------------------------------------
cd /d "C:\Users\19172\dsh-pub\inspect\dsh-virtual-desktop\tools"
set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "SRC=dsvd.cs"
set "GSRC=guestkey.cs"
set "OUT=dsvd_0.5.22f55.exe"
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

echo == 1/4  check running processes, nothing will be killed ==
tasklist /FI "IMAGENAME eq dsvd.exe" 2>nul | find /I "dsvd.exe" >nul
if not errorlevel 1 (
  echo.
  echo dsvd.exe is RUNNING. Close DSH normally first, then press any key.
  echo This script never kills a process; the copy below would fail otherwise.
  pause
)

echo == 2/4  compile dsvd.cs - host: f55 stale app cleanup + perf ==
"%CSC%" /nologo /target:winexe /out:"%OUT%" /win32icon:dsh.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll "%SRC%"
if errorlevel 1 (
  echo.
  echo BUILD FAILED in dsvd.cs - copy the red error text to WorkBuddy.
  pause
  exit /b 1
)

echo == 3/4  compile guestkey.cs - child agent: unchanged f43-killapps source ==
"%CSC%" /nologo /target:winexe /out:"%GOUT%" "%GSRC%"
if errorlevel 1 (
  echo.
  echo BUILD FAILED in guestkey.cs - copy the red error text to WorkBuddy.
  pause
  exit /b 1
)

echo == 4/4  deploy dsvd.exe and guestkey.exe ==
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
copy /Y "%GOUT%" "%PROFILE%\guestkey.exe" >nul
if errorlevel 1 (
  echo COPY TO PROFILE FAILED for guestkey.exe
  pause
  exit /b 1
)

:: COMPATIBILITY: guestkey.cs source did not change in f55, so the deployed tag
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

echo.
echo DONE. Start DSH normally, with NO --remote-debugging-port.
echo f55 changes dsvd.exe + index.js (client.js untouched; hard link loads on DSH restart).
echo NO child-session sign-out needed. dsvd.exe is a hard link: restart DSH.
echo.
echo Test 1: vd_move to a point - the virtual arrow must SLIDE there (not jump).
echo Test 2: vd_click - ripple rings at the click point + arrow sinks 1 px;
echo         a double click shows two separate ripples.
echo Test 3: vd_scroll - up/down chevron next to the cursor.
echo Test 4: position check - vd_click a desktop icon in mini AND in big;
echo         also drag the big window to a non 16:9 shape and click again.
echo         If the arrow is offset, SmartSizing stretches instead of scaling
echo         uniformly: flip const UniformScale to false in CursorOverlay,
echo         rebuild and retest.
echo Test 5: big + settings open - cursor stays INSIDE the big window client
echo         area only (never draws over DSH or the settings card).
echo Test 6: click on top of the cursor -> click goes through to the window
echo         below (WS_EX_TRANSPARENT), virtual desktop stays clickable.
echo Test 7: drag / resize the big window - cursor follows within one frame.
echo Test 8: idle ~5 min - dsvd.exe CPU in Task Manager must be ~0 (timer stops
echo         when the animation queue is empty).
echo Test 9: close the virtual desktop - cursor layer disappears with it,
echo         nothing left behind on screen.
echo Test 10: REGRESSION - keyboard forwarding (Win / Alt+Tab / Alt+F4),
echo          page ownership, occupancy lock, vd_* tools, dot (f51/f53),
echo          big-window z-order above DSH while settings are open (f53).
pause
