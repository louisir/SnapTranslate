#requires -Version 7.0
# Run with pwsh -NoProfile -File tests/test-package-privacy.ps1 on Windows.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $IsWindows) { throw 'The package privacy tests require Windows DPAPI.' }

$scanner = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\scripts\Test-PackagePrivacy.ps1')).Path

# Start-Job runs in its own process. Discard inherited key variables before
# calling the scanner, without reading or changing the caller's values.
$job = Start-Job -ArgumentList $scanner -ScriptBlock {
    param([string]$Scanner)
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version Latest
    $env:SNAPTRANSLATE_MICROSOFT_TRANSLATOR_KEY = $null
    $env:SNAPTRANSLATE_LIBRETRANSLATE_API_KEY = $null

    $root = Join-Path ([IO.Path]::GetTempPath()) ('SnapTranslate-privacy-' + [guid]::NewGuid().ToString('N'))
    $package = Join-Path $root 'release'
    $profilePath = Join-Path $root 'fixture.json'
    $binary = Join-Path $package 'SnapTranslate.dll'
    $accidentalSettings = Join-Path $package 'settings.json'
    $utf8 = [Text.Encoding]::UTF8
    $cases = [Collections.Generic.List[string]]::new()

    function Test-PrivacyFixture {
        param(
            [string]$Name,
            [ValidateSet('Clean', 'NoKeys', 'Forbidden', 'Leak', 'BadProfile')][string]$Expected,
            [byte[]]$Embedded = @(),
            [switch]$Hidden
        )
        # Put the sample inside unrelated bytes to test binary substring matches.
        [IO.File]::WriteAllBytes($binary, [byte[]](@(77, 90, 0, 255, 3) + $Embedded + @(0, 254)))
        if ($Hidden) { [IO.File]::SetAttributes($binary, [IO.FileAttributes]::Hidden) }
        $outcome = 'Clean'
        $response = @()
        try {
            $response = @(& $Scanner -Directory $package -ProfilePath $profilePath *>&1)
        } catch {
            $outcome = switch -Wildcard ($_.Exception.Message) {
                'Unexpected configuration*Release blocked.' { 'Forbidden' }
                'A private credential was found*Release blocked.' { 'Leak' }
                'Cannot verify the local profile*' { 'BadProfile' }
                default { 'UnexpectedFailure' }
            }
        } finally {
            if ($Hidden) { [IO.File]::SetAttributes($binary, [IO.FileAttributes]::Normal) }
        }
        if ($outcome -eq 'Clean') {
            if ($response.Count -ne 1 -or $response[0].FilesScanned -ne 1 -or
                $response[0].SecretMatches -ne 0 -or $response[0].ForbiddenFiles -ne 0) {
                throw "Invalid scan report for $Name"
            }
            if (-not $response[0].LocalCredentialComparison) { $outcome = 'NoKeys' }
        }
        if ($outcome -ne $Expected) {
            throw "Privacy test failed for $Name (expected $Expected, received $outcome)"
        }
        $cases.Add($Name)
    }

    [void][IO.Directory]::CreateDirectory($package)
    try {
        [IO.File]::WriteAllText($profilePath, '{}')
        Test-PrivacyFixture 'clean package without credentials' NoKeys
        [IO.File]::WriteAllText($accidentalSettings, '{}')
        Test-PrivacyFixture 'accidental settings file' Forbidden
        [IO.File]::Delete($accidentalSettings)
        Test-PrivacyFixture 'Windows hidden attribute without dot prefix' Forbidden -Hidden

        foreach ($field in 'MicrosoftTranslatorKey', 'LibreTranslateApiKey') {
            $sample = [guid]::NewGuid().ToString('N')
            $bytes = $utf8.GetBytes($sample)
            [IO.File]::WriteAllText($profilePath, (ConvertTo-Json -InputObject @{ $field = $sample }))
            Test-PrivacyFixture "$field clean package" Clean
            Test-PrivacyFixture "$field UTF-8" Leak $bytes
            Test-PrivacyFixture "$field UTF-16LE" Leak ([Text.Encoding]::Unicode.GetBytes($sample))
            Test-PrivacyFixture "$field Base64" Leak ($utf8.GetBytes([Convert]::ToBase64String($bytes)))

            # Replace the profile completely so plaintext comparison can only
            # succeed if the DPAPI branch uses the correct field-specific entropy.
            # Ensure the actual AppSettings JSON encoder escapes a Base64 plus.
            for ($attempt = 0; $attempt -lt 32; $attempt++) {
                $cipher = [Security.Cryptography.ProtectedData]::Protect($bytes, $utf8.GetBytes($field),
                    [Security.Cryptography.DataProtectionScope]::CurrentUser)
                $encoded = [Convert]::ToBase64String($cipher)
                if ($encoded.Contains('+')) { break }
            }
            $protectedField = $field + 'Protected'
            $json = '{"' + $protectedField + '":' + [Text.Json.JsonSerializer]::Serialize($encoded, [string]) + '}'
            if (-not $json.Contains('\u002B')) { throw 'Failed to prepare the escaped DPAPI fixture.' }
            [IO.File]::WriteAllText($profilePath, $json)
            Test-PrivacyFixture "$field clean package with DPAPI" Clean
            Test-PrivacyFixture "$field DPAPI plaintext" Leak $bytes
            Test-PrivacyFixture "$field DPAPI ciphertext" Leak ($utf8.GetBytes($encoded))
            Test-PrivacyFixture "$field escaped DPAPI profile embedded in binary" Leak ($utf8.GetBytes($json))
        }

        [IO.File]::WriteAllText($profilePath, '{"MicrosoftTranslatorKeyProtected":"!"}')
        Test-PrivacyFixture 'unreadable protected profile' BadProfile
        [IO.File]::WriteAllText($profilePath, '{}')
        foreach ($variable in 'SNAPTRANSLATE_MICROSOFT_TRANSLATOR_KEY', 'SNAPTRANSLATE_LIBRETRANSLATE_API_KEY') {
            $sample = [guid]::NewGuid().ToString('N')
            [Environment]::SetEnvironmentVariable($variable, $sample, 'Process')
            try {
                Test-PrivacyFixture "$variable clean package" Clean
                Test-PrivacyFixture "$variable embedded value" Leak ($utf8.GetBytes($sample))
            } finally {
                [Environment]::SetEnvironmentVariable($variable, $null, 'Process')
            }
        }
    } finally {
        # Only remove the named fixtures. Do not recursively delete any directory.
        foreach ($file in $binary, $accidentalSettings, $profilePath) { [IO.File]::Delete($file) }
        [IO.Directory]::Delete($package)
        [IO.Directory]::Delete($root)
    }
    "Passed $($cases.Count) offline package privacy checks."
}
try {
    $result = Receive-Job -Job $job -Wait
    if ($job.State -ne 'Completed') { throw 'Package privacy checks did not finish.' }
    $result
} finally {
    Remove-Job -Job $job -Force
}
