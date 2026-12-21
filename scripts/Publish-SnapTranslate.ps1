#requires -Version 7.2
[CmdletBinding()]
param(
    [string]$ChineseModel = "$PSScriptRoot\..\src\SnapTranslate\bin\Release\net10.0-windows\tessdata\chi_sim.traineddata",
    [string]$VcRuntimeDirectory,
    [string]$OutputDirectory = "$PSScriptRoot\..\src\SnapTranslate\bin\delivery"
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = (Resolve-Path -LiteralPath "$PSScriptRoot\..").Path
$project = Join-Path $repo 'src\SnapTranslate\SnapTranslate.csproj'
$version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
$name = "SnapTranslate-$version-win-x64"
if ($name -notmatch '^SnapTranslate-[0-9][0-9.a-z-]+-win-x64$') { throw 'Invalid release version.' }
$work = [IO.Directory]::CreateTempSubdirectory('SnapTranslate-release-').FullName
$publish = Join-Path $work 'publish'
$staging = Join-Path $work 'package'
$extracted = Join-Path $work '拾译 验证'
$zip = Join-Path $work "$name.zip"
$packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget\packages' }
Write-Host "Isolated build and reports in $work"
function Assert-ExpectedFile([string]$Path, [string]$Hash) {
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Hash) {
        throw "Unexpected dependency hash for $([IO.Path]::GetFileName($Path))."
    }
}
function Copy-ReleaseFile([string]$From, [string]$To) {
    $target = Join-Path $staging $To
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
    [IO.File]::Copy((Resolve-Path -LiteralPath $From).Path, $target, $false)
}

Assert-ExpectedFile $ChineseModel 'A5FCB6F0DB1E1D6D8522F39DB4E848F05984669172E584E8D76B6B3141E1F730'
if (!$VcRuntimeDirectory) {
    $locator = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'
    $vs = & $locator -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (!$vs) { throw 'Specify -VcRuntimeDirectory with the Visual C++ x64 redistributable CRT directory.' }
    $VcRuntimeDirectory = Get-ChildItem "$vs\VC\Redist\MSVC\*\x64\Microsoft.VC*.CRT" -Directory |
        Where-Object { $_.Parent.Parent.Name -match '^\d+\.\d+\.\d+$' } |
        Sort-Object { [version]$_.Parent.Parent.Name } -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (!$VcRuntimeDirectory) { throw 'Missing Visual C++ x64 CRT.' }

# Start MSBuild in a clean process. User-level service credentials never become build properties.
$build = [Diagnostics.ProcessStartInfo]::new('dotnet')
$build.UseShellExecute = $false
$build.CreateNoWindow = $true
$build.RedirectStandardOutput = $true
$build.RedirectStandardError = $true
$build.WorkingDirectory = $repo
foreach ($key in @($build.Environment.Keys)) {
    if ($key -like 'SNAPTRANSLATE_*') { [void]$build.Environment.Remove($key) }
}
foreach ($arg in @('publish', $project, '-c','Release','-r','win-x64','--self-contained','true',
    '--artifacts-path', "$work\build", '-o', $publish, '-p:DebugSymbols=false', '-p:DebugType=None',
    '-p:SatelliteResourceLanguages=zh-Hans', '-v:minimal')) { $build.ArgumentList.Add($arg) }
$process = [Diagnostics.Process]::Start($build)
try {
    $err = $process.StandardError.ReadToEndAsync()
    $log = $process.StandardOutput.ReadToEnd()
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) { throw "Release build failed. $log $($err.GetAwaiter().GetResult())" }
} finally { $process.Dispose() }

# Include only assemblies declared in the dependency manifest and known payloads.
$deps = Get-Content -LiteralPath "$publish\SnapTranslate.deps.json" -Raw | ConvertFrom-Json -AsHashtable
$target = $deps.targets[$deps.runtimeTarget.name]
$frameworks = (Get-Content -LiteralPath "$publish\SnapTranslate.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions.includedFrameworks
$desktopVersion = ($frameworks | Where-Object name -eq 'Microsoft.WindowsDesktop.App').version
$assemblies = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($component in $target.Values) {
    foreach ($type in 'runtime','native','resources') {
        if ($component[$type]) {
            foreach ($file in $component[$type].Keys) {
                if ($file.EndsWith('.dll')) { [void]$assemblies.Add([IO.Path]::GetFileName($file)) }
            }
        }
    }
}
foreach ($file in Get-ChildItem -LiteralPath $publish -File -Recurse -Filter '*.dll') {
    $relative = [IO.Path]::GetRelativePath($publish, $file.FullName)
    if ($relative.StartsWith('x86\')) { continue }
    if ($relative -match '^zh-Hans\\[^\\]+\.resources\.dll$') {
        # The runtime pack's satellite assemblies do not appear in the app deps file.
        $source = Join-Path $packages "microsoft.windowsdesktop.app.runtime.win-x64\$desktopVersion\runtimes\win-x64\lib\net10.0\$relative"
        Assert-ExpectedFile $file.FullName (Get-FileHash -LiteralPath $source).Hash
        Copy-ReleaseFile $file.FullName $relative
        continue
    }
    if ($relative -notin 'x64\leptonica-1.82.0.dll','x64\tesseract50.dll' -and
        (!$assemblies.Contains($file.Name) -or $relative -notmatch '^([a-z]{2}(-[A-Za-z]+)?\\)?[^\\]+\.dll$')) {
        throw "Unlisted library in clean build: $relative"
    }
    Copy-ReleaseFile $file.FullName $relative
}
foreach ($item in 'SnapTranslate.exe','SnapTranslate.runtimeconfig.json','SnapTranslate.deps.json',
    'ocr\paddle\runner.py','ocr\paddle\requirements.txt','tessdata\eng.traineddata') {
    Copy-ReleaseFile "$publish\$item" $item
}
Assert-ExpectedFile "$staging\tessdata\eng.traineddata" 'DAA0C97D651C19FBA3B25E81317CD697E9908C8208090C94C3905381C23FC047'
Copy-ReleaseFile $ChineseModel 'tessdata\chi_sim.traineddata'
foreach ($item in 'vcruntime140.dll','vcruntime140_1.dll','msvcp140.dll') {
    Copy-ReleaseFile "$VcRuntimeDirectory\$item" $item
}
foreach ($file in 'LICENSE.md','PRIVACY.md','THIRD-PARTY-NOTICES.md','DONATE.md',
    'browser-extension\README.md','browser-extension\manifest.json','browser-extension\background.js',
    'browser-extension\content.js') {
    Copy-ReleaseFile "$repo\$file" $file
}
# The checkout-only links at the end of the manual require source and test files.
$guide = Get-Content -LiteralPath "$repo\README.md" -Raw
$guide = $guide -replace '(?m)^获授权开发者可查阅.*$', ''
Set-Content -LiteralPath "$staging\README.md" -Value $guide.TrimEnd() -Encoding utf8
foreach ($framework in $frameworks) {
    $pack = Join-Path $packages "$($framework.name.ToLowerInvariant()).runtime.win-x64\$($framework.version)"
    foreach ($notice in Get-ChildItem -LiteralPath $pack -File | Where-Object Name -Match '^(LICENSE(\.txt)?|THIRD-PARTY-NOTICES\.txt)$') {
        Copy-ReleaseFile $notice.FullName "notices\$($framework.name)-$($notice.Name)"
    }
}
Copy-ReleaseFile "$packages\tesseract.data.english\4.0.0\license.txt" 'notices\Apache-2.0.txt'
Copy-ReleaseFile "$repo\docs\leptonica-license.txt" 'notices\Leptonica.txt'
foreach ($required in 'SnapTranslate.dll','System.Private.CoreLib.dll','coreclr.dll','hostfxr.dll','hostpolicy.dll',
    'PresentationFramework.dll','Tesseract.dll','x64\tesseract50.dll','x64\leptonica-1.82.0.dll') {
    if (!(Test-Path -LiteralPath "$staging\$required" -PathType Leaf)) { throw "Missing $required" }
}

# Scan before compression, then inspect exactly what will ship.
$preflight = & "$PSScriptRoot\Test-PackagePrivacy.ps1" -Directory $staging
[IO.Compression.ZipFile]::CreateFromDirectory($staging, $zip, [IO.Compression.CompressionLevel]::Fastest, $false)
[IO.Compression.ZipFile]::ExtractToDirectory($zip, $extracted)
$privacy = & "$PSScriptRoot\Test-PackagePrivacy.ps1" -Directory $extracted
if ($privacy.FilesScanned -ne $preflight.FilesScanned) { throw 'Archive member count changed.' }
foreach ($file in Get-ChildItem -LiteralPath $extracted -File -Recurse) {
    $relative = [IO.Path]::GetRelativePath($extracted, $file.FullName)
    Assert-ExpectedFile "$staging\$relative" (Get-FileHash -LiteralPath $file.FullName).Hash
}
$icon = & "$repo\tests\verify-app-icon.ps1" -BuildDir $extracted | ConvertFrom-Json
if (!$icon.Passed) { throw 'Icon validation failed.' }
& "$repo\tests\run-capture-regression.ps1" -Configuration Release -ExistingBuildDir $extracted -ArtifactsDir "$work\fixtures" -ChineseTessDataDir "$extracted\tessdata" | Out-Null
$ocr = Get-Content -LiteralPath "$work\fixtures\summary.json" -Raw | ConvertFrom-Json
if (!$ocr.Passed -or $ocr.Total -ne 9) { throw 'Packaged offline recognition failed.' }
$destination = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory)).FullName
$dist = Join-Path $destination "$name.zip"
$hash = (Get-FileHash -LiteralPath $zip).Hash
Copy-Item -LiteralPath $zip -Destination $dist -Force
Assert-ExpectedFile $dist $hash
Set-Content -LiteralPath "$dist.sha256" -Value "$hash  $name.zip" -Encoding ascii
$report = [ordered]@{
    Package="$name.zip"; SHA256=$hash; Bytes=(Get-Item -LiteralPath $dist).Length
    Platform='win-x64'; SelfContained=$true; Runtime=$frameworks; PackagePrivacy=$privacy
    ExeIconFrames=$icon.ExeIconFramesMatched; OcrSamplesPassed=$ocr.Total; ArchiveHashesVerified=$privacy.FilesScanned
}
$report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath "$dist.checks.json" -Encoding utf8
$report | ConvertTo-Json -Depth 5
