#Requires -Version 5.1
<#
  enable-second-desktop.ps1
  Prepares this PC for a real second desktop (Windows Sandbox backend) used by the
  DSH dsh-virtual-desktop plugin.

  Must run elevated; use enable-second-desktop.cmd, which raises UAC for you.

  What it changes (all three are required, and two of them were missing before):
    1. Windows Sandbox feature            Containers-DisposableClientVM
    2. Virtual Machine Platform           VirtualMachinePlatform
    3. Hypervisor launch type             bcdedit /set hypervisorlaunchtype auto
  Step 3 is the one people forget. Without it the machine boots without the
  hypervisor, and then the sandbox reports "enabled" in the feature list while
  WindowsSandbox.exe never appears and nothing can start - which is exactly the
  "the second desktop is empty / still shows my desktop" state.

  Nothing here deletes or changes your files, your programs or your login.
  A RESTART is required afterwards, once.

  Side effects to know about (they come with any hypervisor, not with this plugin):
    - VMware / VirtualBox / Android emulators switch to the WHP backend and may
      get slower or need an update.
    - Some kernel anti-cheat games refuse to run while the hypervisor is on
      (Valorant is the classic case). If a game stops launching, this is the
      first thing to undo: run with -Undo, then restart.
#>
[CmdletBinding()]
param(
    [switch]$Sandbox,
    [switch]$HyperV,
    [switch]$Undo
)

$ErrorActionPreference = 'Stop'

function Assert-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $p = New-Object Security.Principal.WindowsPrincipal($id)
    if (-not $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        Write-Host 'ERROR: administrator rights required. Run enable-second-desktop.cmd instead.' -ForegroundColor Red
        exit 2
    }
}

function Show-State([string]$label) {
    $null = $label
    $sandboxExe = Test-Path -LiteralPath "$env:SystemRoot\System32\WindowsSandbox.exe"
    $vmCompute = Test-Path -LiteralPath "$env:SystemRoot\System32\vmcompute.exe"
    $hyperv = (Get-CimInstance Win32_ComputerSystem).HypervisorPresent
    Write-Host ("  WindowsSandbox.exe present : " + $sandboxExe)
    Write-Host ("  vmcompute.exe present      : " + $vmCompute)
    Write-Host ("  hypervisor running now     : " + $hyperv + "   (becomes true only after a restart)")
}

function Invoke-Feature([string]$name, [string]$human) {
    Write-Host ''
    Write-Host ("  enabling " + $human + " (" + $name + ")...") -ForegroundColor Yellow
    & dism.exe /Online /Enable-Feature /FeatureName:$name /All /NoRestart /Quiet
    Write-Host ("    dism exit code: " + $LASTEXITCODE)
}

function Invoke-FeatureOff([string]$name, [string]$human) {
    Write-Host ''
    Write-Host ("  disabling " + $human + " (" + $name + ")...") -ForegroundColor Yellow
    & dism.exe /Online /Disable-Feature /FeatureName:$name /NoRestart /Quiet
    Write-Host ("    dism exit code: " + $LASTEXITCODE)
}

Assert-Admin

$featuresSandbox = @('Containers-DisposableClientVM', 'VirtualMachinePlatform')

$log = Join-Path $env:TEMP ('dsh-vdesk-enable-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.log')
Start-Transcript -Path $log -Force | Out-Null

try {
    $os = Get-CimInstance Win32_OperatingSystem
    Write-Host '== DSH second-desktop backend setup ==' -ForegroundColor Cyan
    Write-Host ("OS: " + $os.Caption + ' build ' + $os.BuildNumber)
    Write-Host ''
    # Recorded because it is the single most common reason a "already enabled"
    # sandbox still has no WindowsSandbox.exe: the boot configuration simply
    # refuses to load the hypervisor.
    try {
        $bcd = & bcdedit.exe /enum '{current}' 2>&1 | Out-String
        $line = ($bcd -split "`r?`n" | Where-Object { $_ -match 'hypervisorlaunchtype' }) -join ' '
        Write-Host ("current hypervisorlaunchtype: " + $(if ($line.Trim()) { $line.Trim() } else { 'not set (defaults to off on this machine)' })) -ForegroundColor DarkGray
    } catch {
        Write-Host ('  bcdedit read failed: ' + $_.Exception.Message) -ForegroundColor DarkGray
    }
    Write-Host ''
    Write-Host 'Before:' -ForegroundColor DarkGray
    Show-State 'before'

    if ($Undo) {
        Write-Host ''
        Write-Host 'UNDO: putting the machine back the way it was.' -ForegroundColor Red
        foreach ($f in $featuresSandbox) { Invoke-FeatureOff $f 'sandbox backend' }
        & bcdedit.exe /set hypervisorlaunchtype off | Out-Null
        Write-Host ("    bcdedit hypervisorlaunchtype off, exit code: " + $LASTEXITCODE)
        try {
            Remove-NetFirewallRule -DisplayName 'DSH Virtual Desktop agent inbound' -ErrorAction Stop | Out-Null
            Write-Host '    firewall rule removed'
        } catch {
            Write-Host ('    firewall rule not removed: ' + $_.Exception.Message)
        }
    } else {
        foreach ($f in $featuresSandbox) { Invoke-Feature $f 'sandbox backend' }
        Write-Host ''
        Write-Host '  setting hypervisorlaunchtype = auto ...' -ForegroundColor Yellow
        & bcdedit.exe /set hypervisorlaunchtype auto | Out-Null
        Write-Host ("    bcdedit exit code: " + $LASTEXITCODE)
    }

    Write-Host ''
    Write-Host 'After (still needs the restart):' -ForegroundColor DarkGray
    Show-State 'after'

    # The sandbox talks to the plugin over TCP 47650. Creating the inbound rule
    # here, while this window is elevated, is what makes the plugin's own
    # start button work later without ever needing admin again. Restricted to
    # the 172.16/12 range, which is where the sandbox NAT subnet always lands,
    # so the port is not opened to the whole network.
    Write-Host ''
    Write-Host '  opening TCP 47650 to the sandbox subnet (172.16.0.0/12)...' -ForegroundColor Yellow
    try {
        $ruleName = 'DSH Virtual Desktop agent inbound'
        if (Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue) {
            Write-Host '    firewall rule already present'
        } else {
            New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Action Allow `
                -Protocol TCP -LocalPort 47650 -RemoteAddress 172.16.0.0/12 -Profile Any | Out-Null
            Write-Host '    firewall rule created' -ForegroundColor Green
        }
    } catch {
        Write-Host ('    firewall rule failed: ' + $_.Exception.Message) -ForegroundColor Red
        Write-Host '    (the plugin will try again on start; if the agent never attaches, add this rule manually)'
    }

    Write-Host ''
    if ($Undo) {
        Write-Host 'DONE - RESTART to drop the hypervisor.' -ForegroundColor Green
    } else {
        Write-Host 'DONE. RESTART Windows once, then the plugin button becomes real.' -ForegroundColor Green
        Write-Host 'After the restart, verify in PowerShell:' -ForegroundColor White
        Write-Host '  Test-Path C:\Windows\System32\WindowsSandbox.exe   # True' -ForegroundColor White
        Write-Host '  (Get-CimInstance Win32_ComputerSystem).HypervisorPresent  # True' -ForegroundColor White
    }
    Write-Host ''
    Write-Host ("Log: " + $log) -ForegroundColor DarkGray
    Write-Host ''
    Write-Host 'This window stays open until you close it; nothing here restarts the PC by itself.' -ForegroundColor DarkGray
    try {
        while ($true) { Start-Sleep -Seconds 3 }
    } catch { }
} catch {
    Write-Host ('FAILED: ' + $_.Exception.Message) -ForegroundColor Red
    exit 1
} finally {
    Stop-Transcript | Out-Null
}
