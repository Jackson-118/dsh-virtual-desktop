@echo off
title DSH Virtual Desktop - Build and Deploy f60 (Edge icon -> isolated profile)
:: Double-click this file on your own machine. Builds from this source dir.
:: ---------------------------------------------------------------------------
:: f60 (this script): one real-machine fix -- clicking the Edge icon inside the
:: virtual desktop (RDP child session) now opens Edge with an isolated profile,
:: no need to type a long command in Win+R.
::
::  Root cause (f57 section 29.4): the console session's Edge holds the default
::  User Data\lockfile. A shortcut in the child session uses the default profile,
::  the cross-session ProcessSingleton cannot hand the window over, Edge exits
::  silently. f59's vd_open_edge avoided it only for AI-initiated launches.
::
::  Fix (guestkey.cs + dsvd.cs):
::   - new child command FIXEDGE: rewrite every msedge.exe .lnk in Public Desktop,
::     user Desktop, Start Menu, Quick Launch and TaskBar pins to carry
::     --user-data-dir=%LOCALAPPDATA%\EdgeVD --no-first-run. Idempotent.
::   - host queues FIXEDGE once after each successful child-session connection
::     (after a PING confirms the pipe), so re-login / Edge upgrades self-heal.
::   - BuildTag f59-edge -> f60-edge in BOTH dsvd.cs and guestkey.cs.
::
::  CHILD SESSION SIGN-OUT / RE-LOGIN IS REQUIRED ONCE after running this:
::  the running guestkey.exe in the child session must be replaced to understand
::  the new FIXEDGE command. Re-enter the virtual desktop (log out/in of the
::  child session) one time; after that clicking the Edge icon works directly.
::
::  NOTE: shortcuts live in the shared user profile, so clicking Edge on the
::  REAL desktop also uses the isolated EdgeVD profile afterwards. The already
::  running real-desktop Edge process and its default profile are untouched.
::
::  This script NEVER kills any process. Close DSH yourself first.
:: ---------------------------------------------------------------------------
cd /d "C:\Users\19172\dsh-pub\inspect\dsh-virtual-desktop\tools"
set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "SRC=dsvd.cs"
set "GSRC=guestkey.cs"
set "OUT=dsvd_0.5.22f60.exe"
set "GOUT=guestkey.exe"
set "PROFILE=C:\Users\19172\.dsh\profiles\desktop\node_modules\@manbaout-08\dsh-virtual-desktop\tools"
set "DEPLOY=%APPDATA%\dsh-virtual-desktop"
set "TAG=f60-edge"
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

echo == 2/5  compile dsvd.cs - host: f60 (auto FIXEDGE on connect, tag f60-edge) ==
"%CSC%" /nologo /target:winexe /out:"%OUT%" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll "%SRC%"
if errorlevel 1 (
  echo.
  echo BUILD FAILED in dsvd.cs - copy the red error text to WorkBuddy.
  pause
  exit /b 1
)

echo == 3/5  compile guestkey.cs - child agent: f60-edge (new FIXEDGE command) ==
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

:: f60: guestkey.cs DID change (tag f60-edge). Copy to DEPLOY + stamp version so
:: the host's ProbeGuestKeyVersion() sees the mismatch and refreshes it on start.
if not exist "%DEPLOY%" mkdir "%DEPLOY%" >nul 2>nul
copy /Y "%GOUT%" "%DEPLOY%\guestkey.exe" >nul 2>nul
if errorlevel 1 (
  echo NOTE: "%DEPLOY%\guestkey.exe" is in use by the running child session.
  echo       THIS IS EXPECTED. Sign out / re-enter the virtual desktop once so the
  echo       child session loads the new f60-edge guestkey (needed for FIXEDGE).
) else (
  >"%DEPLOY%\guestkey.version" echo %TAG%
  echo guestkey deployed to %DEPLOY% with tag %TAG%
)

echo == 5/5  done ==
echo.
echo DONE. Start DSH normally, with NO --remote-debugging-port.
echo IMPORTANT: sign out / re-enter the virtual desktop ONCE after this build,
echo            otherwise the old guestkey will ignore the new FIXEDGE command.
echo The host then sends FIXEDGE automatically on connect; no Win+R typing needed.
echo index.js / client.js were NOT changed in f60 (f59 vd_open_edge still works).
echo Cursor assets are copied to %PROFILE%\assets\cursors\ (blue.cur is default).
echo.
echo Test A: inside the virtual desktop, click the Edge icon on the taskbar /
echo          desktop / Start Menu -> Edge opens with %LOCALAPPDATA%\EdgeVD profile.
echo          guestkey.log shows "guestkey build f60-edge" + "FIXEDGE done patched=N".
echo Test B: real-desktop Edge that is already running keeps working (not killed).
echo Test C: REGRESSION - vd_open_edge (f59), keyboard forwarding (f27), KILLAPPS
echo          (f43), page detect, occupancy lock, f58 no whale icon.
pause
