#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Directory,
    [string]$ProfilePath = (Join-Path $env:APPDATA 'SnapTranslate\settings.json')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
# Local comparison only. Never log the private values, their digests or excerpts.
if (-not ('SnapTranslateReleaseScan' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
public static class SnapTranslateReleaseScan {
    public static bool Matches(string path, byte[][] needles) {
        if (needles.Length == 0) return false;
        byte[] file = File.ReadAllBytes(path);
        foreach (var needle in needles)
            if (file.AsSpan().IndexOf(needle) >= 0) return true;
        return false;
    }
}
'@
}
$patterns = [Collections.Generic.List[byte[]]]::new()
function Add-ComparisonValue([string]$Value) {
    if ([string]::IsNullOrWhiteSpace($Value)) { return }
    $raw = [Text.Encoding]::UTF8.GetBytes($Value)
    $patterns.Add($raw)
    $patterns.Add([Text.Encoding]::Unicode.GetBytes($Value))
    $patterns.Add([Text.Encoding]::UTF8.GetBytes([Convert]::ToBase64String($raw)))
    $serialized = [Text.Json.JsonSerializer]::Serialize($Value,[string])
    $escaped = $serialized.Substring(1, $serialized.Length - 2)
    if ($escaped -cne $Value) {
        $patterns.Add([Text.Encoding]::UTF8.GetBytes($escaped))
        $patterns.Add([Text.Encoding]::Unicode.GetBytes($escaped))
    }
}
try {
    Add-ComparisonValue $env:SNAPTRANSLATE_MICROSOFT_TRANSLATOR_KEY
    Add-ComparisonValue $env:SNAPTRANSLATE_LIBRETRANSLATE_API_KEY
    if (Test-Path -LiteralPath $ProfilePath -PathType Leaf) {
        try {
            $profileData = [IO.File]::ReadAllText($ProfilePath) | ConvertFrom-Json -AsHashtable
            foreach ($field in 'MicrosoftTranslatorKey','LibreTranslateApiKey') {
                Add-ComparisonValue $profileData[$field]
                $cipher = $profileData[$field + 'Protected']
                if ($cipher) {
                    Add-ComparisonValue $cipher
                    $bytes = [Security.Cryptography.ProtectedData]::Unprotect([Convert]::FromBase64String($cipher),
                        [Text.Encoding]::UTF8.GetBytes($field), [Security.Cryptography.DataProtectionScope]::CurrentUser)
                    try { Add-ComparisonValue ([Text.Encoding]::UTF8.GetString($bytes)) }
                    finally { [Array]::Clear($bytes, 0, $bytes.Length) }
                }
            }
        } catch {
            throw 'Cannot verify the local profile. No private details were logged.'
        }
    }
    $needleArray = $patterns.ToArray()
    $root = (Resolve-Path -LiteralPath $Directory).Path
    foreach ($folder in Get-ChildItem -LiteralPath $root -Directory -Recurse -Force) {
        if ($folder.Name.StartsWith('.') -or ($folder.Attributes -band ([IO.FileAttributes]::Hidden -bor [IO.FileAttributes]::ReparsePoint))) {
            throw 'Unexpected configuration, hidden or linked directory detected. Release blocked.'
        }
    }
    $files = @(Get-ChildItem -LiteralPath $root -File -Recurse -Force)
    if (!$files.Count) { throw 'Empty release directory.' }
    foreach ($file in $files) {
        $relative = [IO.Path]::GetRelativePath($root, $file.FullName).Replace('\','/')
        if (($file.Attributes -band ([IO.FileAttributes]::Hidden -bor [IO.FileAttributes]::ReparsePoint)) -or
            $relative -match '(?i)(^|/)(\.|settings\.|appsettings\.|secrets?\.|logs?/|__pycache__/)|\.(bak|tmp|log|user|pdb|config|key|pem|zip|env|db|cs|pyc)$' -or
            ($file.Extension -eq '.json' -and $relative -notin 'SnapTranslate.runtimeconfig.json','SnapTranslate.deps.json','browser-extension/manifest.json')) {
            throw 'Unexpected configuration, log, hidden or development file detected. Release blocked.'
        }
        if ([SnapTranslateReleaseScan]::Matches($file.FullName, $needleArray)) {
            throw 'A private credential was found in the package. Release blocked.'
        }
    }
    [pscustomobject]@{FilesScanned=$files.Count; LocalCredentialComparison=($patterns.Count -gt 0); SecretMatches=0; ForbiddenFiles=0}
} finally {
    foreach ($pattern in $patterns) { [Array]::Clear($pattern, 0, $pattern.Length) }
}
