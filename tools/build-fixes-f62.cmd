@echo off
title DSH Virtual Desktop - Build and Deploy f62 (delete denied public Edge shortcut fallback)
:: Double-click this file on your own machine. Builds from this source dir.
:: ---------------------------------------------------------------------------
:: f62 (this script): removes the last real-machine leftover from f61.
::
::  f61 real-machine log evidence (%TEMP%\vd\guestkey.log 21:26-21:27):
::    - "EDGEGUARD start failed ManagementException Access denied": the
::      Win32_ProcessStartTrace WMI EVENT subscription REQUIRES ADMIN. A normal
::      (non-elevated) guestkey can never start it. The f61 guard code is kept
::      (its failure path degrades correctly and the log now says
::      "requires admin; skipped") -- it simply does nothing without elevation.
::    - "FIXEDGE patch failed C:\Users\Public\Desktop\Microsoft Edge.lnk
::      TargetInvocationException": the 4 writable .lnk files were already fixed
::      in f60 (idempotent skip), only the PUBLIC desktop copy remains unfixable
::      (ACL gives INTERACTIVE ReadAndExecute only, user has Delete but no Write).
::
::  Fix (guestkey.cs only, dsvd.cs tag only): when FIXEDGE cannot patch a
::  whitelisted msedge.exe .lnk, it now falls back to File.Delete on that .lnk.
::  Guards (ALL must hold, otherwise log-only skip):
::    - TargetPath was read successfully and ends with msedge.exe (whitelist);
::    - a same-name .lnk exists on the USER desktop;
::    - that copy's Arguments already contain --user-data-dir= (verified via the
::      same WScript.Shell COM reflection).
::  The user-desktop copy (fixed in f60, --user-data-dir=...\EdgeVD) remains, so
::  the merged desktop view still has exactly one working Edge icon and clicking
::  it opens the isolated profile. Delete failure is log-only. Idempotent: the
::  file is gone on the next scan (scanned count drops by 1, expected).
::
::  BuildTag f61-edge -> f62-edge in BOTH guestkey.cs and dsvd.cs so the host
::  re-deploys guestkey.exe on next start. FIXEDGE queueing and EDGEGUARD code
::  are UNCHANGED.
::
::  CHILD SESSION SIGN-OUT / RE-LOGIN IS REQUIRED ONCE after running this: the
::  running guestkey.exe in the child session must be replaced before the new
::  FIXEDGE fallback and the new build tag take effect.
::
::  NOTE: index.js / client.js are NOT changed; f59 vd_open_edge still works.
::  This script NEVER kills any process. Close DSH yourself first.
:: ---------------------------------------------------------------------------
cd /d "C:\Users\19172\dsh-pub\inspect\dsh-virtual-desktop\tools"
set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "SRC=dsvd.cs"
set "GSRC=guestkey.cs"
set "OUT=dsvd_0.5.22f62.exe"
set "GOUT=guestkey.exe"
set "PROFILE=C:\Users\19172\.dsh\profiles\desktop\node_modules\@manbaout-08\dsh-virtual-desktop\tools"
set "DEPLOY=%APPDATA%\dsh-virtual-desktop"
set "TAG=f62-edge"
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

echo == 2/5  compile dsvd.cs - host: f62 (tag f62-edge, FIXEDGE queue unchanged) ==
"%CSC%" /nologo /target:winexe /out:"%OUT%" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll "%SRC%"
if errorlevel 1 (
  echo.
  echo BUILD FAILED in dsvd.cs - copy the red error text to WorkBuddy.
  pause
  exit /b 1
)

echo == 3/5  compile guestkey.cs - child agent: f62-edge (FIXEDGE delete fallback) ==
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

:: f62: guestkey.cs DID change (tag f62-edge). Copy to DEPLOY + stamp version so
:: the host's ProbeGuestKeyVersion() sees the mismatch and refreshes it on start.
if not exist "%DEPLOY%" mkdir "%DEPLOY%" >nul 2>nul
copy /Y "%GOUT%" "%DEPLOY%\guestkey.exe" >nul 2>nul
if errorlevel 1 (
  echo NOTE: "%DEPLOY%\guestkey.exe" is in use by the running child session.
  echo       THIS IS EXPECTED. Sign out / re-enter the virtual desktop once so the
  echo       child session loads the new f62-edge guestkey.
) else (
  >"%DEPLOY%\guestkey.version" echo %TAG%
  echo guestkey deployed to %DEPLOY% with tag %TAG%
)

echo == 5/5  done ==
echo.
echo DONE. Start DSH normally, with NO --remote-debugging-port.
echo IMPORTANT: sign out / re-enter the virtual desktop ONCE after this build,
echo            otherwise the old guestkey runs and the fallback never runs.
echo The host sends FIXEDGE on connect exactly as in f60/f61; no Win+R typing.
echo index.js / client.js were NOT changed in f62 (f59 vd_open_edge still works).
echo Cursor assets are copied to %PROFILE%\assets\cursors\ (blue.cur is default).
echo.
echo Test A: after re-login + reconnect, guestkey.log shows "EDGEGUARD start
echo          failed ... (requires admin; skipped)" (expected, harmless), then
echo          "FIXEDGE patch failed C:\Users\Public\Desktop\Microsoft Edge.lnk"
echo          followed by "FIXEDGE removed C:\Users\Public\Desktop\Microsoft
echo          Edge.lnk (patch denied, deleted; user-desktop copy with EdgeVD
echo          args remains)". On later scans the file is gone: scanned drops by
echo          1 and there is no patch-failed line (idempotent).
echo Test B: the merged desktop then shows exactly ONE Edge icon (the user-
echo          desktop copy fixed in f60); clicking it opens Edge with the
echo          isolated %LOCALAPPDATA%\EdgeVD profile. The console desktop losing
echo          the public icon is an accepted shared side effect.
echo Test C: REGRESSION - f59 vd_open_edge / EDGE, f60 FIXEDGE on the 4 writable
echo          .lnk files (idempotent skip), keyboard forwarding (f27), KILLAPPS
echo          (f43), page detect.
echo Test D: if the user-desktop same-name copy is ever missing or lacks
echo          --user-data-dir=, the fallback logs "FIXEDGE removed skipped ..."
echo          and deletes NOTHING (conservative by design).
pause
