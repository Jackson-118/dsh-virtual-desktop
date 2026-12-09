param(
    [int]$IntervalMs = 80
)

# Independent borderless full-screen picture box for dsh-virtual-desktop.
# It captures the same physical screen as capture.ps1 and paints it on a
# top-most WinForms window covering the primary monitor. Escape or a host
# stop request closes it. No files, no network, no third-party modules.

$ErrorActionPreference = 'Stop'

$pinvoke = @'
using System;
using System.Runtime.InteropServices;
public static class VdFullscreenDpi {
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
}
'@
$pinvokeReady = $false
try {
    Add-Type -TypeDefinition $pinvoke -ErrorAction Stop
    $pinvokeReady = $true
} catch {
    $pinvokeReady = $false
}

try {
    Add-Type -AssemblyName System.Drawing -ErrorAction Stop
    Add-Type -AssemblyName System.Windows.Forms -ErrorAction Stop
    if ($pinvokeReady) { [void][VdFullscreenDpi]::SetProcessDPIAware() }

    $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds

    $form = New-Object System.Windows.Forms.Form
    $form.FormBorderStyle = [System.Windows.Forms.FormBorderStyle]::None
    $form.StartPosition = [System.Windows.Forms.FormStartPosition]::Manual
    $form.Location = $bounds.Location
    $form.Size = $bounds.Size
    $form.TopMost = $true
    $form.ShowInTaskbar = $false
    $form.BackColor = [System.Drawing.Color]::Black
    $form.KeyPreview = $true

    $picture = New-Object System.Windows.Forms.PictureBox
    $picture.Dock = [System.Windows.Forms.DockStyle]::Fill
    $picture.SizeMode = [System.Windows.Forms.PictureBoxSizeMode]::StretchImage
    $form.Controls.Add($picture)

    $previous = $null
    $timer = New-Object System.Windows.Forms.Timer
    $timer.Interval = [Math]::Max(33, $IntervalMs)
    $timer.Add_Tick({
        try {
            $bitmap = New-Object System.Drawing.Bitmap($bounds.Width, $bounds.Height)
            $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
            try {
                $graphics.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
                $picture.Image = $bitmap
                if ($null -ne $previous) { $previous.Dispose() }
                $previous = $bitmap
            } finally {
                $graphics.Dispose()
            }
        } catch {
            $timer.Stop()
        }
    })

    $form.Add_KeyDown({
        if ($_.KeyCode -eq [System.Windows.Forms.Keys]::Escape) { $form.Close() }
    })
    $form.Add_FormClosed({
        $timer.Stop()
        if ($null -ne $previous) { $previous.Dispose() }
        [Console]::Out.WriteLine('CLOSED')
        [Console]::Out.Flush()
    })

    [Console]::Out.WriteLine('READY')
    [Console]::Out.Flush()
    $timer.Start()
    [void][System.Windows.Forms.Application]::Run($form)
} catch {
    [Console]::Out.WriteLine('ERR:' + $_.Exception.Message)
    [Console]::Out.Flush()
    exit 1
}
