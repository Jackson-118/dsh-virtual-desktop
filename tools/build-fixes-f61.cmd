@echo off
title DSH Virtual Desktop - Build and Deploy f61 (public desktop Edge icon fallback)
:: Double-click this file on your own machine. Builds from this source dir.
:: ---------------------------------------------------------------------------
:: f61 (this script): one real-machine fix -- the Edge icon on the SHARED/Public
:: desktop still opens Edge with the default profile (and silently exits).
::
::  Evidence from f60: FIXEDGE patched 4 .lnk files, but
::  C:\Users\Public\Desktop\Microsoft Edge.lnk could NOT be saved: its ACL gives
::  INTERACTIVE only ReadAndExecute, so opening it ReadWrite throws
::  UnauthorizedAccessException. That icon still carries only
::  --source-shortcut-location=desktop and collides with the console session's
::  default User Data\lockfile (f57 section 29.4). No elevation, no ACL change,
::  no writing to Public Desktop is allowed -- a hard constraint.
::
::  Fix (guestkey.cs only, dsvd.cs tag only): a WMI process-start EVENT guard in
::  the child session (not a polling loop). It intercepts an msedge.exe launch
::  ONLY when ALL of these hold:
::    - SessionId equals the child session (console Edge is never touched), and
::    - the command line contains --source-shortcut-location=, and
::    - the command line has no --user-data-dir.
::  It then ends that process and reuses f59's DoOpenEdge() to relaunch Edge with
::  the isolated %LOCALAPPDATA%\EdgeVD profile. Strict whitelist means f59 EDGE,
::  the 4 .lnk files already fixed in f60, Edge startup-boost, Chromium child
::  processes, URL launches and the console session are all left alone. Any WMI
::  failure is logged only and cannot affect pipes, input or other commands.
::
::  BuildTag f60-edge -> f61-edge in BOTH guestkey.cs and dsvd.cs so the host
::  re-deploys guestkey.exe on next start. FIXEDGE queueing is UNCHANGED from f60.
::
::  CHILD SESSION SIGN-OUT / RE-LOGIN IS REQUIRED ONCE after running this: the
::  running guestkey.exe in the child session must be replaced before the guard
::  and the new build tag take effect.
::
::  NOTE: index.js / client.js are NOT changed; f59 vd_open_edge still works.
::  This script NEVER kills any process. Close DSH yourself first.
:: ---------------------------------------------------------------------------
cd /d "C:\Users\19172\dsh-pub\inspect\dsh-virtual-desktop\tools"
set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "SRC=dsvd.cs"
set "GSRC=guestkey.cs"
set "OUT=dsvd_0.5.22f61.exe"
set "GOUT=guestkey.exe"
set "PROFILE=C:\Users\19172\.dsh\profiles\desktop\node_modules\@manbaout-08\dsh-virtual-desktop\tools"
set "DEPLOY=%APPDATA%\dsh-virtual-desktop"
set "TAG=f61-edge"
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

echo == 2/5  compile dsvd.cs - host: f61 (tag f61-edge, FIXEDGE queue unchanged) ==
"%CSC%" /nologo /target:winexe /out:"%OUT%" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll "%SRC%"
if errorlevel 1 (
  echo.
  echo BUILD FAILED in dsvd.cs - copy the red error text to WorkBuddy.
  pause
  exit /b 1
)

echo == 3/5  compile guestkey.cs - child agent: f61-edge (WMI Edge launch guard) ==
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

:: f61: guestkey.cs DID change (tag f61-edge). Copy to DEPLOY + stamp version so
:: the host's ProbeGuestKeyVersion() sees the mismatch and refreshes it on start.
if not exist "%DEPLOY%" mkdir "%DEPLOY%" >nul 2>nul
copy /Y "%GOUT%" "%DEPLOY%\guestkey.exe" >nul 2>nul
if errorlevel 1 (
  echo NOTE: "%DEPLOY%\guestkey.exe" is in use by the running child session.
  echo       THIS IS EXPECTED. Sign out / re-enter the virtual desktop once so the
  echo       child session loads the new f61-edge guestkey.
) else (
  >"%DEPLOY%\guestkey.version" echo %TAG%
  echo guestkey deployed to %DEPLOY% with tag %TAG%
)

echo == 5/5  done ==
echo.
echo DONE. Start DSH normally, with NO --remote-debugging-port.
echo IMPORTANT: sign out / re-enter the virtual desktop ONCE after this build,
echo            otherwise the old guestkey runs and the guard never starts.
echo The host sends FIXEDGE on connect exactly as in f60; no Win+R typing needed.
echo index.js / client.js were NOT changed in f61 (f59 vd_open_edge still works).
echo Cursor assets are copied to %PROFILE%\assets\cursors\ (blue.cur is default).
echo.
echo Test A: inside the virtual desktop, click the Edge icon on the PUBLIC desktop
echo          -> Edge opens with %LOCALAPPDATA%\EdgeVD profile. guestkey.log shows
echo          "guestkey build f61-edge", "EDGEGUARD started", "EDGEGUARD hit",
echo          then "EDGEGUARD relaunch ... via f59 DoOpenEdge".
echo Test B: real-desktop Edge that is already running keeps working (not killed).
echo Test C: REGRESSION - f59 vd_open_edge / EDGE, f60 FIXEDGE on the 4 writable
echo          .lnk files, keyboard forwarding (f27), KILLAPPS (f43), page detect.
echo Test D: if WMI is unavailable, guestkey.log shows "EDGEGUARD start failed";
echo          every other command still works exactly as in f60.
pause
