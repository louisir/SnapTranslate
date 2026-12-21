param(
    [string]$Configuration = "Debug",
    [string]$ArtifactsDir = "",
    [string]$ExistingBuildDir = "",
    [switch]$IncludeScreen,
    [int]$ScreenX = 10,
    [int]$ScreenY = 10,
    [string]$ChineseTessDataDir = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$projectPath = Join-Path $repoRoot "src\SnapTranslate\SnapTranslate.csproj"

if ([string]::IsNullOrWhiteSpace($ArtifactsDir)) {
    $stamp = Get-Date -Format "yyyyMMdd-HHmmss"
    $ArtifactsDir = Join-Path $env:TEMP "snaptranslate-capture-regression-$stamp"
}

$ArtifactsDir = [System.IO.Path]::GetFullPath($ArtifactsDir)
$buildDir = Join-Path $ArtifactsDir "app"
$fixturesDir = Join-Path $ArtifactsDir "fixtures"
$resultsDir = Join-Path $ArtifactsDir "results"

New-Item -ItemType Directory -Path $buildDir, $fixturesDir, $resultsDir -Force | Out-Null

Add-Type -AssemblyName System.Drawing.Common

function New-TestImage {
    param(
        [string]$Path,
        [string]$Text,
        [string]$FontName = "Arial",
        [int]$FontSize = 42,
        [int]$Width = 720,
        [int]$Height = 180,
        [int]$X = 36,
        [int]$Y = 56,
        [string]$Background = "White",
        [string]$Foreground = "Black"
    )

    $bitmap = [System.Drawing.Bitmap]::new($Width, $Height)
    try {
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        try {
            $graphics.Clear([System.Drawing.Color]::FromName($Background))
            $graphics.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::ClearTypeGridFit
            $font = [System.Drawing.Font]::new($FontName, $FontSize, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
            try {
                $brush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromName($Foreground))
                try {
                    $graphics.DrawString($Text, $font, $brush, $X, $Y)
                }
                finally {
                    $brush.Dispose()
                }
            }
            finally {
                $font.Dispose()
            }
        }
        finally {
            $graphics.Dispose()
        }

        $bitmap.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $bitmap.Dispose()
    }
}

function Invoke-CaptureTest {
    param(
        [string]$Name,
        [string]$Mode,
        [string]$ExePath,
        [string]$OutputPath,
        [int]$X,
        [int]$Y,
        [string]$ImagePath = "",
        [string]$Expect = "",
        [string]$TessDataDir = (Join-Path $buildDir "tessdata"),
        [string]$Language = "eng",
        [int]$TimeoutMs = 45000
    )

    $arguments = @("--capture-test", $Mode, "--out", $OutputPath, "--timeout-ms", "$TimeoutMs")
    if ($Mode -eq "region") {
        $arguments += @("--origin-x", "-1200", "--origin-y", "-320")
    } else {
        $arguments += @("--x", "$X", "--y", "$Y")
    }

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new($ExePath)
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.WindowStyle = [System.Diagnostics.ProcessWindowStyle]::Hidden
    if (-not [string]::IsNullOrWhiteSpace($ImagePath)) {
        # Fixed image fixtures must work without downloading Paddle models or reading the desktop.
        foreach ($key in @($startInfo.Environment.Keys)) {
            if ($key -like 'SNAPTRANSLATE_*') { [void]$startInfo.Environment.Remove($key) }
        }
        $arguments += @("--image", $ImagePath, "--builtin-ocr")
        $startInfo.Environment["SNAPTRANSLATE_OCR_LANG"] = $Language
        $startInfo.Environment["SNAPTRANSLATE_TESSDATA_DIR"] = $TessDataDir
    }

    if (-not [string]::IsNullOrWhiteSpace($Expect)) {
        $arguments += @("--expect", $Expect)
    }

    foreach ($argument in $arguments) {
        $startInfo.ArgumentList.Add($argument)
    }
    $process = [System.Diagnostics.Process]::Start($startInfo)
    try {
        if (-not $process.WaitForExit($TimeoutMs + 15000)) {
            $process.Kill($true)
            throw "Capture test '$Name' timed out."
        }
        $exitCode = $process.ExitCode
    }
    finally {
        $process.Dispose()
    }

    if (-not (Test-Path -LiteralPath $OutputPath)) {
        throw "Capture test '$Name' did not write result file: $OutputPath"
    }

    $report = Get-Content -LiteralPath $OutputPath -Raw | ConvertFrom-Json
    $passed = $exitCode -eq 0 -and $report.Ok -eq $true
    if (-not [string]::IsNullOrWhiteSpace($Expect)) {
        $passed = $passed -and $report.ExpectationPassed -eq $true
    }
    if ($Mode -eq "region") {
        $passed = $passed -and $report.Mode -eq "region" -and $null -eq $report.Point -and
            $null -eq $report.SelectedBounds -and $report.CaptureOrigin.X -eq -1200 -and
            $report.CaptureOrigin.Y -eq -320 -and [string]$report.Text -ceq $Expect -and
            $report.HasText -eq ($Expect.Length -gt 0) -and [string]::IsNullOrEmpty($report.StatusMessage)
    }

    [pscustomobject]@{
        Name = $Name
        Mode = $Mode
        Passed = [bool]$passed
        ExitCode = $exitCode
        HasText = [bool]$report.HasText
        Text = $report.Text
        Expect = $Expect
        DurationMs = [int64]$report.DurationMs
        OutputPath = $OutputPath
        StatusMessage = $report.StatusMessage
        Error = $report.Error
    }
}

if ($ExistingBuildDir) {
    $buildDir = (Resolve-Path -LiteralPath $ExistingBuildDir).Path
} else {
    Write-Host "Building SnapTranslate capture-test target..."
    dotnet build $projectPath -c $Configuration --artifacts-path (Join-Path $ArtifactsDir "build") -o $buildDir | Write-Host
    if ($LASTEXITCODE -ne 0) {
        throw "Capture-test build failed."
    }
}

$exePath = Join-Path $buildDir "SnapTranslate.exe"
if (-not (Test-Path $exePath)) {
    throw "Build did not produce $exePath"
}

$cases = @(
    @{
        Name = "latin-first-word"
        Text = "integration testing"
        X = 120
        Y = 90
        Expect = "integration"
    },
    @{
        Name = "latin-middle-word"
        Text = "alpha beta gamma"
        X = 215
        Y = 90
        Expect = "beta"
    },
    @{
        Name = "product-token"
        Text = "SnapTranslate 2026"
        X = 150
        Y = 90
        Expect = "SnapTranslate"
    }
)

$results = New-Object System.Collections.Generic.List[object]

foreach ($case in $cases) {
    $imagePath = Join-Path $fixturesDir "$($case.Name).png"
    $outputPath = Join-Path $resultsDir "$($case.Name).json"
    New-TestImage -Path $imagePath -Text $case.Text
    $results.Add((Invoke-CaptureTest `
        -Name $case.Name `
        -Mode "image" `
        -ExePath $exePath `
        -OutputPath $outputPath `
        -X $case.X `
        -Y $case.Y `
        -ImagePath $imagePath `
        -Expect $case.Expect))
}

$regionCases = @(
    @{ Name = "region-multiline"; Text = "First line of text`r`nSecond line of text" },
    @{ Name = "region-short-line"; Text = "Alpha`r`nA`r`nHello" },
    @{ Name = "region-noise"; Text = "Hello`r`n!!!`r`nWorld"; Expect = "Hello`r`nWorld" },
    @{ Name = "region-blank"; Text = "" }
)
if ($ChineseTessDataDir) {
    $ChineseTessDataDir = (Resolve-Path -LiteralPath $ChineseTessDataDir).Path
    foreach ($model in "chi_sim", "eng") {
        if (-not (Test-Path -LiteralPath (Join-Path $ChineseTessDataDir "$model.traineddata"))) {
            throw "Missing $model.traineddata in $ChineseTessDataDir"
        }
    }
    $regionCases += @{ Name = "region-mixed"; Text = "中文翻译 Screen text`r`nSecond line"; Chinese = $true }
    $regionCases += @{ Name = "region-chinese-short-line"; Text = "中文`r`n中`r`n英文"; Chinese = $true }
}

foreach ($case in $regionCases) {
    $imagePath = Join-Path $fixturesDir "$($case.Name).png"
    $outputPath = Join-Path $resultsDir "$($case.Name).json"
    $font = if ($case['Chinese']) { "Microsoft YaHei" } else { "Arial" }
    New-TestImage -Path $imagePath -Text $case.Text -FontName $font -Y 10 -Height 260
    $ocrOptions = if ($case['Chinese']) { @{ TessDataDir = $ChineseTessDataDir; Language = "chi_sim+eng" } } else { @{} }
    $expected = if ($case.ContainsKey('Expect')) { $case.Expect } else { $case.Text }
    $results.Add((Invoke-CaptureTest -Name $case.Name -Mode "region" -ExePath $exePath `
        -OutputPath $outputPath -ImagePath $imagePath -Expect $expected @ocrOptions))
}

if ($IncludeScreen) {
    $outputPath = Join-Path $resultsDir "screen-smoke.json"
    $results.Add((Invoke-CaptureTest `
        -Name "screen-smoke" `
        -Mode "screen" `
        -ExePath $exePath `
        -OutputPath $outputPath `
        -X $ScreenX `
        -Y $ScreenY))
}

$summary = [pscustomobject]@{
    Passed = @($results | Where-Object { -not $_.Passed }).Count -eq 0
    Total = $results.Count
    Failed = @($results | Where-Object { -not $_.Passed }).Count
    ArtifactsDir = $ArtifactsDir
    Results = $results
}

$summaryPath = Join-Path $ArtifactsDir "summary.json"
$summary | ConvertTo-Json -Depth 6 | Set-Content -Path $summaryPath -Encoding UTF8
$summary | ConvertTo-Json -Depth 6

if (-not $summary.Passed) {
    exit 1
}
