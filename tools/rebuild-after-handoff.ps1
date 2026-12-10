# Rebuild the native helpers after the 2026-12-11 handoff fixes.
# Run this in a normal PowerShell window (NOT inside the agent sandbox).
#
# Fixes applied in source that this script compiles:
#   - deskicons.cs §1.1: right-click "Refresh" no longer broadcasts
#     SHChangeNotify(SHCNE_ASSOCCHANGED) to the WHOLE system (which refreshed
#     the user's real primary desktop); it now reloads only its own icon layer.
#
# Run from anywhere. Stops DSH first so the exe files are not locked.

$ErrorActionPreference = 'Stop'
$dev = 'C:\Users\19172\dsh-pub\inspect\dsh-virtual-desktop'
$installed = 'C:\Users\19172\.dsh\profiles\desktop\node_modules\@manbaout-08\dsh-virtual-desktop'
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

Write-Host '== 1. stop DSH and helpers =='
Get-Process 'DeepSeek Harness' -ErrorAction SilentlyContinue | Stop-Process -Force
foreach ($n in 'local-agent','vddhost','deskicons') {
  Get-Process $n -ErrorAction SilentlyContinue | Stop-Process -Force
}
Start-Sleep -Milliseconds 500

Write-Host '== 2. compile deskicons.exe =='
& $csc /nologo /target:winexe `
  /out:"$dev\tools\vdd\deskicons.exe" `
  /r:System.Windows.Forms.dll /r:System.Drawing.dll `
  "$dev\tools\vdd\deskicons.cs"
if ($LASTEXITCODE -ne 0) { throw "deskicons compile failed: $LASTEXITCODE" }

Write-Host '== 3. copy into installed profile =='
Copy-Item "$dev\tools\vdd\deskicons.exe" "$installed\tools\vdd\deskicons.exe" -Force
Write-Host '   deskicons.exe copied.'

Write-Host '== done. Start DSH normally. =='
