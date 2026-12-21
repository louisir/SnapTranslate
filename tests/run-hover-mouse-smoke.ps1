param(
    [string]$Configuration = "Debug",
    [string]$ArtifactsDir = "",
    [int]$HoverDelayMs = 150
)

$ErrorActionPreference = "Stop"

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$projectPath = Join-Path $repoRoot "src\SnapTranslate\SnapTranslate.csproj"

if ([string]::IsNullOrWhiteSpace($ArtifactsDir)) {
    $stamp = Get-Date -Format "yyyyMMdd-HHmmss"
    $ArtifactsDir = Join-Path $env:TEMP "snaptranslate-hover-smoke-$stamp"
}

$ArtifactsDir = [System.IO.Path]::GetFullPath($ArtifactsDir)
$buildDir = Join-Path $ArtifactsDir "app"
$readyPath = Join-Path $ArtifactsDir "window-ready.json"
$stopPath = Join-Path $ArtifactsDir "window-stop.signal"
$windowScriptPath = Join-Path $ArtifactsDir "hover-window.ps1"
$summaryPath = Join-Path $ArtifactsDir "summary.json"
$diagnosticsPath = Join-Path $env:APPDATA "SnapTranslate\selection-diagnostics.log"

New-Item -ItemType Directory -Path $ArtifactsDir, $buildDir -Force | Out-Null

$windowScript = @'
param(
    [string]$ReadyPath,
    [string]$StopPath
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()

$form = [System.Windows.Forms.Form]::new()
$form.Text = "SnapTranslate Hover Smoke"
$form.StartPosition = [System.Windows.Forms.FormStartPosition]::Manual
$form.Location = [System.Drawing.Point]::new(240, 240)
$form.Size = [System.Drawing.Size]::new(720, 220)
$form.TopMost = $true
$form.BackColor = [System.Drawing.Color]::White

$label = [System.Windows.Forms.Label]::new()
$label.Text = "alpha beta delta123"
$label.AutoSize = $true
$label.Font = [System.Drawing.Font]::new("Segoe UI", 36, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
$label.Location = [System.Drawing.Point]::new(48, 72)
$label.ForeColor = [System.Drawing.Color]::Black
$form.Controls.Add($label)

$startedAt = [DateTimeOffset]::UtcNow
$timer = [System.Windows.Forms.Timer]::new()
$timer.Interval = 200
$timer.Add_Tick({
    if ((Test-Path $StopPath) -or ([DateTimeOffset]::UtcNow - $startedAt).TotalSeconds -gt 60) {
        $form.Close()
    }
})

$form.Add_Shown({
    $form.Activate()
    $targetPoint = $label.PointToScreen([System.Drawing.Point]::new(45, 30))
    $payload = [pscustomobject]@{
        Hwnd = $form.Handle.ToInt64()
        Text = $label.Text
        TargetX = $targetPoint.X
        TargetY = $targetPoint.Y
        WindowLeft = $form.Left
        WindowTop = $form.Top
        WindowWidth = $form.Width
        WindowHeight = $form.Height
    }
    $payload | ConvertTo-Json -Depth 4 | Set-Content -Path $ReadyPath -Encoding UTF8
    $timer.Start()
})

[System.Windows.Forms.Application]::Run($form)
'@

Set-Content -Path $windowScriptPath -Value $windowScript -Encoding UTF8

Add-Type @"
using System;
using System.Runtime.InteropServices;

public static class SnapTranslateMouseSmokeNative
{
    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    public static extern bool SetCursorPos(int x, int y);
}
"@

function Get-DiagnosticsTextFromOffset {
    param(
        [string]$Path,
        [long]$Offset
    )

    if (-not (Test-Path $Path)) {
        return ""
    }

    $stream = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
    try {
        if ($Offset -gt 0 -and $Offset -lt $stream.Length) {
            $stream.Seek($Offset, [System.IO.SeekOrigin]::Begin) | Out-Null
        }
        elseif ($Offset -eq $stream.Length) {
            return ""
        }

        $reader = [System.IO.StreamReader]::new($stream, [System.Text.Encoding]::UTF8, $true, 1024, $true)
        try {
            return $reader.ReadToEnd()
        }
        finally {
            $reader.Dispose()
        }
    }
    finally {
        $stream.Dispose()
    }
}

$existingSnapTranslate = @(Get-Process SnapTranslate -ErrorAction SilentlyContinue)
if ($existingSnapTranslate.Count -gt 0) {
    throw "SnapTranslate is already running. Stop it before running hover mouse smoke to avoid duplicate hooks."
}

$originalPoint = [SnapTranslateMouseSmokeNative+POINT]::new()
[void][SnapTranslateMouseSmokeNative]::GetCursorPos([ref]$originalPoint)

$appProcess = $null
$windowProcess = $null
$passed = $false
$logExcerpt = ""
$errorMessage = $null

try {
    Write-Host "Building SnapTranslate hover smoke target..."
    dotnet build $projectPath -c $Configuration -o $buildDir | Write-Host

    $exePath = Join-Path $buildDir "SnapTranslate.exe"
    if (-not (Test-Path $exePath)) {
        throw "Build did not produce $exePath"
    }

    $windowProcess = Start-Process `
        -FilePath "pwsh" `
        -ArgumentList @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", $windowScriptPath, "-ReadyPath", $readyPath, "-StopPath", $stopPath) `
        -PassThru

    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(10)
    while (-not (Test-Path $readyPath)) {
        if ($windowProcess.HasExited) {
            throw "Controlled hover test window exited early with code $($windowProcess.ExitCode)."
        }
        if ([DateTimeOffset]::UtcNow -gt $deadline) {
            throw "Controlled hover test window did not become ready."
        }
        Start-Sleep -Milliseconds 100
    }

    $windowInfo = Get-Content -Path $readyPath -Raw | ConvertFrom-Json
    $logStartedAt = Get-Date

    $env:SNAPTRANSLATE_HOVER_DELAY_MS = "$HoverDelayMs"
    $env:SNAPTRANSLATE_SELECTION_DIAGNOSTICS = "1"
    $env:SNAPTRANSLATE_HOVER_MODIFIER_KEY = "None"
    $env:SNAPTRANSLATE_MICROSOFT_TRANSLATOR_KEY = "hover-smoke-key"
    $env:SNAPTRANSLATE_MICROSOFT_TRANSLATOR_ENDPOINT = "http://127.0.0.1:9"
    $env:SNAPTRANSLATE_MICROSOFT_TRANSLATOR_REGION = "hover-smoke"
    $env:SNAPTRANSLATE_MICROSOFT_TRANSLATOR_TO = "zh-Hans"

    $appProcess = Start-Process -FilePath $exePath -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 700
    if ($appProcess.HasExited) {
        throw "SnapTranslate exited early with code $($appProcess.ExitCode)."
    }

    [void][SnapTranslateMouseSmokeNative]::SetCursorPos([int]$windowInfo.TargetX, [int]$windowInfo.TargetY)

    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(8)
    while ([DateTimeOffset]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 250
        $newLog = ""
        if ((Test-Path $diagnosticsPath) -and (Get-Item $diagnosticsPath).LastWriteTime -ge $logStartedAt) {
            $newLog = Get-Content -Path $diagnosticsPath -Raw
        }
        if ($newLog -match "point\.uia\.\w+ text=<length=5>") {
            $passed = $true
            $logExcerpt = ($newLog -split "`r?`n" | Where-Object { $_ -match "point\.uia\." } | Select-Object -Last 5) -join "`n"
            break
        }
    }

    if (-not $passed) {
        $newLog = if (Test-Path $diagnosticsPath) { Get-Content -Path $diagnosticsPath -Raw } else { "" }
        $logExcerpt = ($newLog -split "`r?`n" | Select-Object -Last 12) -join "`n"
        throw "Hover smoke did not observe a five-character UIA hit in diagnostics."
    }
}
catch {
    $errorMessage = $_.Exception.Message
}
finally {
    if ($appProcess -and -not $appProcess.HasExited) {
        Stop-Process -Id $appProcess.Id -Force -ErrorAction SilentlyContinue
    }

    [void][SnapTranslateMouseSmokeNative]::SetCursorPos($originalPoint.X, $originalPoint.Y)

    New-Item -ItemType File -Path $stopPath -Force | Out-Null
    if ($windowProcess -and -not $windowProcess.HasExited) {
        if (-not $windowProcess.WaitForExit(3000)) {
            Stop-Process -Id $windowProcess.Id -Force -ErrorAction SilentlyContinue
        }
    }
}

$summary = [pscustomobject]@{
    Passed = $passed
    ArtifactsDir = $ArtifactsDir
    HoverDelayMs = $HoverDelayMs
    DiagnosticsPath = $diagnosticsPath
    LogExcerpt = $logExcerpt
    Error = $errorMessage
}

$summary | ConvertTo-Json -Depth 5 | Set-Content -Path $summaryPath -Encoding UTF8
$summary | ConvertTo-Json -Depth 5

if (-not $passed) {
    exit 1
}
