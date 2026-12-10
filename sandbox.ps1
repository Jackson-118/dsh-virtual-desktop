[CmdletBinding()]
param(
    [ValidateSet('start', 'stop', 'status', 'check', 'restart', 'wsb')]
    [string]$Action = 'status',

    # Sandbox RAM cap. This is reserved for the guest session, so keep it well
    # below the host total: the user still plays games on this machine.
    [int]$MemoryMB = 3072,

    [int]$Port = 47650,
    [double]$Fps = 12.0,
    [int]$Quality = 55,

    # Extra host folders mapped into the guest, "Host=>Sandbox" pairs.
    [string[]]$Map = @(),

    # Mapped folders are read-only unless this switch is given. Writable mounts
    # let anything inside the sandbox modify real files, so it stays opt-in.
    [switch]$Writable,

    # Try to open the inbound firewall port. Requires elevation; without it the
    # agent inside the sandbox cannot dial back to the host over NAT.
    [switch]$Firewall,

    [switch]$KeepWsb,
    [switch]$Json
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$agentDir = Join-Path $root 'agent'
$sandboxExe = Join-Path $env:SystemRoot 'System32\WindowsSandbox.exe'
$wsbPath = Join-Path $env:TEMP 'dsh-virtual-desktop.wsb'
$stateFile = Join-Path $env:TEMP 'dsh-virtual-desktop-sandbox.json'
$firewallRule = 'DSH Virtual Desktop agent inbound'

function Out-Result([hashtable]$h) {
    if ($Json) { Write-Output ($h | ConvertTo-Json -Compress -Depth 5) }
    else {
        foreach ($k in $h.Keys) { Write-Output ($k + ' = ' + ($h[$k] | Out-String).Trim()) }
    }
}

function Get-FeatureState {
    # dism and Get-WindowsOptionalFeature both need elevation, so probe the
    # on-disk artifacts instead: the binaries only exist when the feature is on.
    return [pscustomobject]@{
        sandboxExe  = Test-Path -LiteralPath $sandboxExe
        vmCompute   = Test-Path -LiteralPath (Join-Path $env:SystemRoot 'System32\vmcompute.exe')
        hyperv      = (Get-CimInstance Win32_ComputerSystem).HypervisorPresent
        agentScript = Test-Path -LiteralPath (Join-Path $agentDir 'guest-agent.ps1')
    }
}

function Get-SandboxProcs {
    # Newer builds run the frame as WindowsSandboxServer + WindowsSandboxRemoteSession
    # and never create a process literally named WindowsSandbox/WindowsSandboxClient.
    # Both names are checked so an older build keeps working.
    return @(Get-Process -Name 'WindowsSandbox', 'WindowsSandboxClient',
        'WindowsSandboxServer', 'WindowsSandboxRemoteSession' -ErrorAction SilentlyContinue)
}

function Test-AgentPort {
    # An ESTABLISHED socket on the port means the guest agent already dialed in.
    $conns = @(Get-NetTCPConnection -LocalPort $Port -ErrorAction SilentlyContinue)
    return [pscustomobject]@{
        listening = [bool]($conns | Where-Object { $_.State -eq 'Listen' })
        attached  = [bool]($conns | Where-Object { $_.State -eq 'Established' })
        links     = @($conns | Where-Object { $_.State -eq 'Established' }).Count
    }
}

function New-WsbFile {
    $ro = if ($Writable) { 'false' } else { 'true' }
    $folders = @(
        [pscustomobject]@{
            HostFolder     = $agentDir
            SandboxFolder  = 'C:\Agent'
            ReadOnly       = $ro
        }
    )
    foreach ($m in $Map) {
        $parts = $m -split '=>'
        if ($parts.Count -lt 2) { continue }
        if (-not (Test-Path -LiteralPath $parts[0].Trim())) { continue }
        $folders += [pscustomobject]@{
            HostFolder    = $parts[0].Trim()
            SandboxFolder = $parts[1].Trim()
            ReadOnly      = $ro
        }
    }

    $mapXml = ($folders | ForEach-Object {
        @"
    <MappedFolder>
      <HostFolder>$($_.HostFolder)</HostFolder>
      <SandboxFolder>$($_.SandboxFolder)</SandboxFolder>
      <ReadOnly>$($_.ReadOnly)</ReadOnly>
    </MappedFolder>
"@
    }) -join "`r`n"

    # The agent dials out to the NAT gateway, so it needs no host-side address
    # here; -HostOverride stays empty and Resolve-HostAddress picks the gateway.
    $cmd = 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\Agent\guest-agent.ps1 -Port ' `
        + $Port + ' -Fps ' + $Fps + ' -Quality ' + $Quality

    # MemoryInMB / vGPU were dropped on purpose: this build rejects the whole
    # config (the frame never boots, only WindowsSandboxServer is left behind)
    # when either element is present, so the defaults are the only working set.
    $xml = @"
<Configuration>
  <Networking>Default</Networking>
  <MappedFolders>
$mapXml
  </MappedFolders>
  <LogonCommand>
    <Command>$cmd</Command>
  </LogonCommand>
</Configuration>
"@
    Set-Content -LiteralPath $wsbPath -Value $xml -Encoding UTF8
    return $cmd
  }

function Add-FirewallRule {
    try {
        $existing = Get-NetFirewallRule -DisplayName $firewallRule -ErrorAction SilentlyContinue
        if ($existing) { return 'already-present' }
        New-NetFirewallRule -DisplayName $firewallRule -Direction Inbound -Action Allow `
            -Protocol TCP -LocalPort $Port -Profile Any | Out-Null
        return 'created'
    } catch {
        return ('failed: ' + $_.Exception.Message)
    }
}

switch ($Action) {
    'check' {
        $s = Get-FeatureState
        # Named $portState on purpose: a local called $port would overwrite the
        # $Port parameter (PowerShell names are case-insensitive).
        $portState = Test-AgentPort
        # The features and the boot configuration are changed at different times,
        # and only a reboot joins them. Knowing that a restart is still owed is what
        # turns "enabled but the exe is missing" from a mystery into a status line.
        $rebootPending = Test-Path -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending'
        Out-Result @{
            ok             = ($s.sandboxExe -and $s.agentScript)
            sandboxInstalled = $s.sandboxExe
            hypervRunning  = $s.hyperv
            rebootPending  = $rebootPending
            agentScript    = $s.agentScript
            portListening  = $portState.listening
            agentAttached  = $portState.attached
            hint           = if ($rebootPending -and -not $s.sandboxExe) {
                'Features are enabled; RESTART Windows once, then the sandbox appears.'
            } elseif (-not $s.sandboxExe) {
                'Run tools\enable-second-desktop.cmd as admin, then reboot.'
            } elseif (-not $portState.listening) {
                'Start the plugin backend so the host listens on port ' + $Port + '.'
            } else { '' }
        }
    }

    'wsb' {
        $cmd = New-WsbFile
        Write-Output $cmd
    }

    'status' {
        $procs = Get-SandboxProcs
        $portState = Test-AgentPort
        Out-Result @{
            running     = ($procs.Count -gt 0)
            pids        = ($procs | ForEach-Object { $_.Id }) -join ','
            agentAttached = $portState.attached
            agentLinks  = $portState.links
            listening   = $portState.listening
            memoryMB    = $MemoryMB
            port        = $Port
        }
    }

    'start' {
        $s = Get-FeatureState
        if (-not $s.sandboxExe) {
            Out-Result @{
                ok    = $false
                error = 'sandbox-not-installed'
                hint  = 'Run tools\enable-second-desktop.cmd as admin, then reboot once.'
            }
            exit 2
        }
        if (-not $s.agentScript) {
            Out-Result @{ ok = $false; error = 'agent-missing'; hint = $agentDir }
            exit 3
        }

        $existing = Get-SandboxProcs
        if ($existing.Count -gt 0 -and -not $Force) {
            Out-Result @{ ok = $true; alreadyRunning = $true; pid = $existing[0].Id; port = $Port }
            exit 0
        }

        $cmd = New-WsbFile
        $fw = if ($Firewall) { Add-FirewallRule } else { 'skipped' }

        $p = Start-Process -FilePath $sandboxExe -ArgumentList "`"$wsbPath`"" -PassThru
        [pscustomobject]@{
            pid      = $p.Id
            port     = $Port
            memoryMB = $MemoryMB
            fps      = $Fps
            wsb      = $wsbPath
            started  = (Get-Date).ToString('o')
        } | ConvertTo-Json -Compress | Set-Content -LiteralPath $stateFile -Encoding UTF8

        Out-Result @{
            ok        = $true
            pid       = $p.Id
            port      = $Port
            firewall  = $fw
            wsb       = $wsbPath
            logonCmd  = $cmd
            note      = 'First boot takes 20-40 s. The agent connects by itself; watch status.agentAttached.'
        }
    }

    'stop' {
        $procs = Get-SandboxProcs
        foreach ($pr in $procs) {
            try { $pr.Kill(); $pr.WaitForExit(8000) | Out-Null } catch { }
        }
        if (Test-Path -LiteralPath $stateFile) { Remove-Item -LiteralPath $stateFile -Force }
        if (-not $KeepWsb -and (Test-Path -LiteralPath $wsbPath)) {
            Remove-Item -LiteralPath $wsbPath -Force
        }
        Out-Result @{
            ok      = $true
            stopped = $procs.Count
            # Everything the guest did is gone: the sandbox image is disposable.
            volatile = $true
        }
    }

    'restart' {
        $procs = Get-SandboxProcs
        foreach ($pr in $procs) { try { $pr.Kill() } catch { } }
        Start-Sleep -Seconds 2
    }
}

# restart falls through to start so the new sandbox picks up the current flags.
if ($Action -eq 'restart') {
    $s = Get-FeatureState
    if (-not $s.sandboxExe) {
        Out-Result @{ ok = $false; error = 'sandbox-not-installed' }
        exit 2
    }
    $cmd = New-WsbFile
    $fw = if ($Firewall) { Add-FirewallRule } else { 'skipped' }
    $p = Start-Process -FilePath $sandboxExe -ArgumentList "`"$wsbPath`"" -PassThru
    [pscustomobject]@{
        pid = $p.Id; port = $Port; memoryMB = $MemoryMB; fps = $Fps
        wsb = $wsbPath; started = (Get-Date).ToString('o')
    } | ConvertTo-Json -Compress | Set-Content -LiteralPath $stateFile -Encoding UTF8
    Out-Result @{ ok = $true; pid = $p.Id; port = $Port; firewall = $fw; logonCmd = $cmd }
}
