param(
    [int]$IntervalMs = 167,
    [int]$Quality = 72,
    [double]$Scale = 0.85
)

# Local screen capture helper for dsh-virtual-desktop.
# Emits one base64 JPEG per line: "SIZE:w h dpiScale", then "DATA:<base64>...".
# No files, no network, no third-party modules. The host kills this process.

$ErrorActionPreference = 'Stop'

$pinvoke = @'
using System;
using System.Runtime.InteropServices;
public static class VdCaptureDpi {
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
    if ($pinvokeReady) { [void][VdCaptureDpi]::SetProcessDPIAware() }

    $screen = [System.Windows.Forms.Screen]::PrimaryScreen
    $bounds = $screen.Bounds
    $dpiScale = 1.0
    try {
        $graphics = [System.Drawing.Graphics]::FromHwnd([IntPtr]::Zero)
        $dpiScale = [Math]::Max(0.5, [double]$graphics.DpiX / 96.0)
        $graphics.Dispose()
    } catch {
        $dpiScale = 1.0
    }

    [Console]::Out.WriteLine('SIZE:' + $bounds.Width + ' ' + $bounds.Height + ' ' + $dpiScale.ToString([System.Globalization.CultureInfo]::InvariantCulture))
    [Console]::Out.Flush()

    $width = [Math]::Max(1, [int]($bounds.Width * $Scale))
    $height = [Math]::Max(1, [int]($bounds.Height * $Scale))

    $jpegCodec = $null
    foreach ($codec in [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders()) {
        if ($codec.MimeType -eq 'image/jpeg') { $jpegCodec = $codec; break }
    }
    if ($null -eq $jpegCodec) { throw 'jpeg-codec-unavailable' }

    $encoderParams = New-Object System.Drawing.Imaging.EncoderParameters(1)
    $encoderParams.Param[0] = New-Object System.Drawing.Imaging.EncoderParameter([System.Drawing.Imaging.Encoder]::Quality, [long]$Quality)

    $full = New-Object System.Drawing.Bitmap($bounds.Width, $bounds.Height)
    $small = New-Object System.Drawing.Bitmap($width, $height)
    $fullGraphics = [System.Drawing.Graphics]::FromImage($full)
    $smallGraphics = [System.Drawing.Graphics]::FromImage($small)
    $smallGraphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic

    try {
        while ($true) {
            $fullGraphics.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
            $smallGraphics.DrawImage($full, 0, 0, $width, $height)
            $stream = New-Object System.IO.MemoryStream
            try {
                $small.Save($stream, $jpegCodec, $encoderParams)
                [Console]::Out.WriteLine('DATA:' + [Convert]::ToBase64String($stream.ToArray()))
                [Console]::Out.Flush()
            } finally {
                $stream.Dispose()
            }
            Start-Sleep -Milliseconds ([Math]::Max(33, $IntervalMs))
        }
    } finally {
        $smallGraphics.Dispose()
        $fullGraphics.Dispose()
        $small.Dispose()
        $full.Dispose()
        $encoderParams.Dispose()
    }
} catch {
    [Console]::Out.WriteLine('ERR:' + $_.Exception.Message)
    [Console]::Out.Flush()
    exit 1
}
