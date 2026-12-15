@echo off
title DSH Virtual Desktop - Build and Deploy f58 (drop the whale icon)
:: Double-click this file on your own machine. Builds from this source dir.
:: ---------------------------------------------------------------------------
:: f58 (this script):
::  The virtual-desktop host window (dsvd.exe) no longer shows the DSH whale
::  icon. In Task Manager > Apps the "DeepSeek Harness" group listed a second
::  child entry (the host) carrying the same whale icon as the DSH main
::  process; the user asked to drop that icon.
::
::  dsvd.cs changes (no behaviour change other than the icon):
::   - new const UseDshIcon = false (one-line rollback switch);
::   - Run(): with UseDshIcon=false it does NOT read dsh.ico, does NOT set
::     form.Icon, sets form.ShowIcon = false;
::   - ApplyWindowIcon() is a no-op while UseDshIcon=false, so none of the
::     show paths (Run / EnterBig / animation callbacks) can send
::     WM_SETICON (0x80) with the whale icon again;
::   - EnterBig() sets form.ShowIcon = UseDshIcon instead of true;
::   - SetCurrentProcessExplicitAppUserModelID(HostAumid) is KEPT -> the
::     taskbar still groups the host with DSH (only the icon is removed).
::
::  This script: the csc line for dsvd.cs no longer passes /win32icon:dsh.ico
::  (so the exe itself has no embedded whale icon) and the hard check for
::  dsh.ico is removed. tools\dsh.ico and package.json files[] are untouched
::  (the file just stays on disk for a possible rollback).
::  guestkey.cs is UNCHANGED (tag stays f43-killapps) -> NO child re-login.
::  Output renamed to 0.5.22f58. This script NEVER kills any process.
::  Close DSH yourself first.
:: ---------------------------------------------------------------------------
cd /d "C:\Users\19172\dsh-pub\inspect\dsh-virtual-desktop\tools"
set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "SRC=dsvd.cs"
set "GSRC=guestkey.cs"
set "OUT=dsvd_0.5.22f58.exe"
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

echo == 2/5  compile dsvd.cs - host: f58 no whale icon (no /win32icon) ==
"%CSC%" /nologo /target:winexe /out:"%OUT%" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll "%SRC%"
if errorlevel 1 (
  echo.
  echo BUILD FAILED in dsvd.cs - copy the red error text to WorkBuddy.
  pause
  exit /b 1
)

if exist "dsh.ico" (
  echo NOTE: tools\dsh.ico still exists on disk on purpose. This build does NOT
  echo       embed it and the host does NOT load it (UseDshIcon=false).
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

:: COMPATIBILITY: guestkey.cs source did not change in f58, so the deployed tag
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
echo f58 changes dsvd.exe only (client.js / index.js are unchanged since f57).
echo Cursor assets are copied to %PROFILE%\assets\cursors\ (blue.cur is default).
echo NO child-session sign-out needed. dsvd.exe is a hard link: restart DSH.
echo.
echo Test 1: Task Manager -^> Apps -^> expand "DeepSeek Harness": the child entry
echo         that is the host window has NO whale icon any more (and no icon
echo         in its title bar either). The DSH main window keeps its whale.
echo Test 2: taskbar - the host still groups with DSH (same taskbar button,
echo         hover shows both thumbnails); icon grouping behaviour unchanged.
echo Test 3: dsvd.log shows one line at start -
echo         "window icon: disabled (f58 UseDshIcon=false, ...)".
echo Test 4: REGRESSION - big/mini toggle, dot, virtual cursor, settings
echo         z-order (f57), vd_* tools, KILLAPPS on real DSH exit.
pause
