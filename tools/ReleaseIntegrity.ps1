#requires -Version 7.0
# Shared installer/portable integrity checks. No extraction of untrusted archive entries.
function Resolve-FolderLensOrdinaryPath([string]$Path, [bool]$Directory) {
    $full=[IO.Path]::GetFullPath($Path)
    if ($full -notmatch '^[A-Za-z]:[\\/]') { throw 'Only ordinary local drive paths are supported.' }
    $item=Get-Item -LiteralPath $full -Force -ErrorAction Stop
    if ($item.PSIsContainer -ne $Directory -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Release input is not an ordinary local file or directory.'
    }
    $parent=if ($Directory) {[IO.DirectoryInfo]$item} else {$item.Directory}
    while ($null -ne $parent) {
        if (!$parent.Exists -or ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Release input has an unavailable or linked parent.'
        }
        $parent=$parent.Parent
    }
    return $item.FullName
}

function Assert-FolderLensRelativeName([string]$Name) {
    if ($Name.Length -lt 1 -or $Name.Length -gt 1024 -or $Name -match '[:*?"<>|\x00-\x1f\\]' -or
        @($Name.Split('/') | Where-Object { $_ -eq '' -or $_ -eq '.' -or $_ -eq '..' -or $_ -match '[. ]$' }).Count -gt 0) {
        throw 'Invalid relative release path.'
    }
}

function Get-FolderLensPayloadHashes([string]$PayloadDirectory) {
    $base=Resolve-FolderLensOrdinaryPath $PayloadDirectory $true
    $found=[System.Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $allNames=[System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $walk=[System.Collections.Generic.Queue[string]]::new()
    $walk.Enqueue($base)
    while ($walk.Count -gt 0) {
        foreach ($item in Get-ChildItem -LiteralPath $walk.Dequeue() -Force -ErrorAction Stop) {
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $allNames.Count -ge 4096) {
                throw 'Release input has links or exceeds the file budget.'
            }
            $rel=[IO.Path]::GetRelativePath($base,$item.FullName).Replace('\','/')
            Assert-FolderLensRelativeName $rel
            if (!$allNames.Add($rel)) { throw 'Release path has an ambiguous case alias.' }
            if ($item.PSIsContainer) { $walk.Enqueue($item.FullName); continue }
            $found.Add($rel,(Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant())
        }
    }
    if ($found.Count -eq 0) { throw 'Empty release payload.' }
    return ,$found
}

function Assert-FolderLensZipPayload([string]$Archive, $Expected, [string]$ArchiveRoot = '') {
    if ($ArchiveRoot) {
        Assert-FolderLensRelativeName $ArchiveRoot
        if ($ArchiveRoot.Contains('/')) { throw 'Expected a single ZIP wrapper.' }
    }
    $zip=Resolve-FolderLensOrdinaryPath $Archive $false
    $file=[IO.Compression.ZipFile]::OpenRead($zip)
    try {
        if ($file.Entries.Count -gt 4096) { throw 'Release ZIP contains too many entries.' }
        $seen=[System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $actual=0
        foreach ($entry in $file.Entries) {
            $name=$entry.FullName.Replace('\','/')
            $folder=$name.EndsWith('/')
            if ($folder) { $name=$name.Substring(0,$name.Length-1) }
            Assert-FolderLensRelativeName $name
            if (!$seen.Add($name) -or (($entry.ExternalAttributes -shr 16) -band 0xF000) -eq 0xA000 -or
                ($entry.ExternalAttributes -band [int][IO.FileAttributes]::ReparsePoint)) {
                throw 'Release ZIP has a link or an ambiguous entry.'
            }
            if ($ArchiveRoot) {
                if ($folder -and $name -ceq $ArchiveRoot) {
                    if ($entry.Length -ne 0) { throw 'Invalid ZIP wrapper directory.' }
                    continue
                }
                if (!$name.StartsWith($ArchiveRoot+'/',[StringComparison]::Ordinal)) { throw 'ZIP entry is outside the required wrapper.' }
                $name=$name.Substring($ArchiveRoot.Length+1)
            }
            if ($folder) {
                if ($entry.Length -ne 0) { throw 'ZIP directory has unexpected content.' }
                continue
            }
            if (!$Expected.ContainsKey($name)) { throw 'Release ZIP does not have the same relative files as the installer payload.' }
            $stream=$entry.Open()
            try { $actualHash=[Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($stream)) }
            finally { $stream.Dispose() }
            if ($actualHash -cne $Expected[$name]) { throw 'Release ZIP and installer payload differ.' }
            ++$actual
        }
        if ($actual -ne $Expected.Count) { throw 'Release ZIP is missing files from the installer payload.' }
    } finally { $file.Dispose() }
}

function Confirm-FolderLensSameHashes($Expected, $Actual) {
    if ($Expected.Count -ne $Actual.Count) { throw 'The staged release differs from its source.' }
    foreach ($name in $Expected.Keys) {
        if (!$Actual.ContainsKey($name) -or $Actual[$name] -cne $Expected[$name]) {
            throw 'The staged release differs from its source.'
        }
    }
}

function Write-FolderLensHashManifest($Hashes, [string]$Destination) {
    [string[]]$names=@($Hashes.Keys)
    [Array]::Sort($names,[StringComparer]::Ordinal)
    [IO.File]::WriteAllText($Destination, (($names | ForEach-Object { $Hashes[$_] + ' *' + $_ }) -join "`n") + "`n",
        [Text.UTF8Encoding]::new($false))
}

# ZIP layout is intentionally independent of the compiler's filesystem staging
# path. The branded wrapper need not be repeated in each Win32 source pathname.
function Write-FolderLensPortableArchive([string]$PayloadDirectory, [string]$Archive, $Hashes, [string]$ArchiveRoot) {
    Assert-FolderLensRelativeName $ArchiveRoot
    if ($ArchiveRoot.Contains('/')) { throw 'Expected a single ZIP wrapper.' }
    $base=Resolve-FolderLensOrdinaryPath $PayloadDirectory $true
    [string[]]$names=@($Hashes.Keys)
    [Array]::Sort($names,[StringComparer]::Ordinal)
    $output=[IO.File]::Open($Archive,[IO.FileMode]::CreateNew,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    try {
        $zip=[IO.Compression.ZipArchive]::new($output,[IO.Compression.ZipArchiveMode]::Create,$true,[Text.UTF8Encoding]::new($false))
        try {
            foreach ($name in $names) {
                Assert-FolderLensRelativeName $name
                $source=Resolve-FolderLensOrdinaryPath (Join-Path $base $name) $false
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                    $zip,$source,($ArchiveRoot+'/'+$name),[IO.Compression.CompressionLevel]::Optimal)
            }
        } finally { $zip.Dispose() }
    } finally { $output.Dispose() }
}
