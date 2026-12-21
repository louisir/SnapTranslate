#requires -Version 7.0
param(
    [string]$BuildDir = (Join-Path $PSScriptRoot '..\src\SnapTranslate\bin\Release\net10.0-windows'),
    [string]$IconPath = (Join-Path $PSScriptRoot '..\src\SnapTranslate\Assets\SnapTranslate.ico')
)

# PEReader inspects the files as data. Neither apphost nor the managed assembly is executed.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Read-ResourceDirectory([byte[]]$Table, [int]$Offset, [bool]$ChildrenAreDirectories) {
    $entries = @{}
    $named = [BitConverter]::ToUInt16($Table, $Offset + 12)
    $count = [BitConverter]::ToUInt16($Table, $Offset + 14)
    for ($index = 0; $index -lt $count; $index++) {
        $entry = $Offset + 16 + 8 * ($named + $index)
        $id = [BitConverter]::ToInt32($Table, $entry)
        $pointer = [BitConverter]::ToInt32($Table, $entry + 4)
        # High bit set means a child directory. Other pointers address a data entry.
        if (($pointer -lt 0) -ne $ChildrenAreDirectories) { throw "Invalid PE directory at offset $entry" }
        $entries.Add($id, ($pointer -band 0x7fffffff))
    }
    return $entries
}

function Read-IconResources([byte[]]$Table, [int]$Offset, [int]$BaseRva) {
    $images = @{}
    $names = Read-ResourceDirectory $Table $Offset $true
    foreach ($id in $names.Keys) {
        $languages = Read-ResourceDirectory $Table $names[$id] $false
        if ($languages.Count -ne 1) { throw "Expected one language for resource $id" }
        $dataEntry = @($languages.Values)[0]
        $start = [BitConverter]::ToInt32($Table, $dataEntry) - $BaseRva
        $length = [BitConverter]::ToInt32($Table, $dataEntry + 4)
        if ($start -lt 0 -or $length -le 0 -or $start + $length -gt $Table.Length) {
            throw "Out-of-bounds PE icon resource $id"
        }
        $images[$id] = [byte[]]::new($length)
        [Array]::Copy($Table, $start, $images[$id], 0, $length)
    }
    return $images
}

function Read-TrayResource($Reader) {
    $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($Reader)
    $directory = $Reader.PEHeaders.CorHeader.ResourcesDirectory
    foreach ($handle in $metadata.ManifestResources) {
        $entry = $metadata.GetManifestResource($handle)
        if ($metadata.GetString($entry.Name) -cne 'SnapTranslate.ico') { continue }
        if (!$entry.Implementation.IsNil) { throw 'Tray icon is not embedded' }
        $section = $Reader.GetSectionData($directory.RelativeVirtualAddress)
        $size = [BitConverter]::ToInt32([byte[]]$section.GetContent($entry.Offset, 4), 0)
        if ($size -le 0 -or $entry.Offset + 4 + $size -gt $directory.Size) { throw 'Invalid tray icon length' }
        return ,([byte[]]$section.GetContent($entry.Offset + 4, $size))
    }
    throw 'Missing SnapTranslate.ico in DLL manifest resources'
}

$source = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $IconPath).Path)
$sizes = @(16, 20, 24, 32, 40, 48, 64, 96, 128, 256)
if ([BitConverter]::ToUInt32($source, 0) -ne 65536 -or [BitConverter]::ToUInt16($source, 4) -ne $sizes.Count) {
    throw 'Expected a ten-frame ICO file'
}

$folder = (Resolve-Path -LiteralPath $BuildDir).Path
$exe = [System.Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead((Join-Path $folder 'SnapTranslate.exe')))
try {
    $directory = $exe.PEHeaders.PEHeader.ResourceTableDirectory
    $rva = $directory.RelativeVirtualAddress
    $table = [byte[]]$exe.GetSectionData($rva).GetContent(0, $directory.Size)
    $types = Read-ResourceDirectory $table 0 $true
    if (!$types.ContainsKey(3) -or !$types.ContainsKey(14)) { throw 'Missing RT_ICON or RT_GROUP_ICON in EXE' }
    $icons = Read-IconResources $table $types[3] $rva
    $groups = Read-IconResources $table $types[14] $rva
} finally {
    $exe.Dispose()
}

if ($groups.Count -ne 1 -or $icons.Count -ne $sizes.Count) { throw 'Unexpected EXE icon or group count' }
$group = @($groups.Values)[0]
if ($group.Length -ne 6 + 14 * $sizes.Count -or [BitConverter]::ToString($group, 0, 6) -ne [BitConverter]::ToString($source, 0, 6)) {
    throw 'EXE icon group header does not match the source ICO'
}

$matched = @{}
$compare = [Collections.StructuralComparisons]::StructuralEqualityComparer
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $frame = 6 + $i * 16
    $width = if ($source[$frame]) { [int]$source[$frame] } else { 256 }
    if ($width -notin $sizes -or $source[$frame] -ne $source[$frame + 1]) { throw "Unexpected ICO size at frame $i" }
    # ICO and GRPICONDIR share the first 12 bytes. Match each frame by its metadata and then its bytes.
    $description = [BitConverter]::ToString($source, $frame, 12)
    $imageId = $null
    for ($g = 6; $g -lt $group.Length; $g += 14) {
        if ([BitConverter]::ToString($group, $g, 12) -eq $description) {
            $imageId = [int][BitConverter]::ToUInt16($group, $g + 12)
            break
        }
    }
    if ($null -eq $imageId -or !$icons.ContainsKey($imageId) -or $imageId -in $matched.Values) {
        throw "Missing or duplicate RT_ICON reference for $width px"
    }
    $offset = [BitConverter]::ToInt32($source, $frame + 12)
    $size = [BitConverter]::ToInt32($source, $frame + 8)
    if ($size -ne $icons[$imageId].Length) { throw "RT_ICON $imageId size mismatch" }
    $expected = [byte[]]::new($size)
    [Array]::Copy($source, $offset, $expected, 0, $size)
    if (!$compare.Equals($expected, $icons[$imageId])) { throw "RT_ICON $imageId byte mismatch at $width px" }
    $matched.Add($width, $imageId)
}

$dll = [System.Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead((Join-Path $folder 'SnapTranslate.dll')))
try {
    $tray = Read-TrayResource $dll
} finally {
    $dll.Dispose()
}
if (!$compare.Equals($source, $tray)) { throw 'DLL tray resource differs from the source ICO' }

[pscustomobject]@{
    Passed = $true
    BuildDir = $folder
    ExeIconFramesMatched = $matched.Count
    ExeSizesPx = $sizes
    DllResource = 'SnapTranslate.ico'
    DllBytesMatched = $tray.Length
    SourceSHA256 = (Get-FileHash -LiteralPath $IconPath -Algorithm SHA256).Hash
} | ConvertTo-Json
