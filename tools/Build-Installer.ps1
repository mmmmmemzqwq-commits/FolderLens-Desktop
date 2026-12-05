#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$PayloadDirectory,
    [string]$OutputDirectory,
    [string]$IsccPath=$env:FOLDERLENS_ISCC,
    [string]$PortableArchive,
    [ValidateSet('Auto','None','Pfx','Store','Azure')][string]$SignMode='Auto',
    [switch]$ValidateOnly
)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
. (Join-Path $PSScriptRoot 'ReleaseIntegrity.ps1')

function Get-FolderLensInstallerSections([string]$Source, [bool]$Fixture) {
    # Inspect the two supported preprocessor views. Arbitrary ISPP substitutions
    # or imports could hide launch records from a raw-text section check.
    $sections=[ordered]@{}
    $branches=[System.Collections.Generic.Stack[object]]::new()
    $active=$true
    $section=$null
    foreach ($line in ($Source -split '\r\n|\n|\r')) {
        $line=$line.Trim()
        if (!$line -or $line.StartsWith(';')) { continue }
        if ($line.StartsWith('#')) {
            if ($line -cmatch '^#(ifdef|ifndef)\s+(PayloadDir|FolderLensFixtureDir)$') {
                $defined=$Matches[2] -ceq 'PayloadDir' -or $Fixture
                $include=($Matches[1] -ceq 'ifdef') -eq $defined
                $branches.Push(@{ Parent=$active; Include=$include; HasElse=$false })
                $active=$active -and $include
            } elseif ($line -ceq '#else' -and $branches.Count -and !$branches.Peek().HasElse) {
                $branch=$branches.Peek()
                $branch.HasElse=$true
                $active=$branch.Parent -and !$branch.Include
            } elseif ($line -ceq '#endif' -and $branches.Count) {
                $active=$branches.Pop().Parent
            } elseif ($line -ceq '#error PayloadDir is required' -and !$active) {
                continue
            } elseif ($line -cmatch '^#define (VersionSemver "4\.2\.7-preview\.6"|VersionNumeric "4\.2\.7\.6"|ProfileFolder "FolderLens-Desktop-Pilot6-P2-02")$') {
                continue
            } else { throw "Unexpected installer preprocessor directive: $line" }
            continue
        }
        if ($line -match '\{#' -and ($line -creplace '\{#(?:PayloadDir|VersionSemver|VersionNumeric|ProfileFolder|FolderLensFixtureDir)\}', '') -match '\{#') {
            throw 'Unexpected installer preprocessor substitution.'
        }
        if (!$active) { continue }
        if ($line -match '^\[([A-Za-z][A-Za-z0-9]*)\]$') {
            $section=$Matches[1]
            if ($sections.Contains($section)) { throw "Duplicate installer section: [$section]" }
            $sections[$section]=[System.Collections.Generic.List[string]]::new()
            continue
        }
        if ($null -eq $section) { throw 'Installer entry is outside a section.' }
        $sections[$section].Add($line)
    }
    if ($branches.Count) { throw 'Installer preprocessor conditional is not closed.' }
    return $sections
}

function Assert-FolderLensInstallerSource([string]$Source) {
    if ($Source -match '(?im)^\s*\[\s*(UninstallRun|InstallDelete|UninstallDelete|Registry)\s*\]|\b(DelTree|DeleteFile)\s*\(') {
        throw 'Unexpected installer execution or data-deletion section.'
    }
    $normal=Get-FolderLensInstallerSections $Source $false
    $fixture=Get-FolderLensInstallerSections $Source $true
    foreach ($view in @(
        @{ Sections=$normal; Expected=@('Setup','Messages','Files','Tasks','Icons','Run','Code'); Options=[ordered]@{
            DefaultDirName='{autopf}\FolderLens'; PrivilegesRequiredOverridesAllowed='commandline dialog';
            DisableDirPage='no'; AppendDefaultDirName='yes'; UsePreviousAppDir='yes';
            UninstallDisplayIcon='{app}\FolderLens.exe,0' } },
        @{ Sections=$fixture; Expected=@('Setup','Messages','Files','Code'); Options=[ordered]@{
            DefaultDirName='{#FolderLensFixtureDir}'; DisableDirPage='yes'; UsePreviousAppDir='no'; CreateUninstallRegKey='no' } }
    )) {
        $sections=$view.Sections
        if (($sections.Keys -join '|') -ine ($view.Expected -join '|')) { throw 'Unexpected installer section layout.' }
        $view.Options['PrivilegesRequired']='lowest'
        $view.Options['UsePreviousPrivileges']='no'
        $view.Options['AllowUNCPath']='no'
        $view.Options['AllowNetworkDrive']='no'
        $view.Options['RedirectionGuard']='yes'
        foreach ($name in $view.Options.Keys) {
            $matches=@($sections['Setup'] | Where-Object { $_ -match ('^'+[regex]::Escape($name)+'\s*=') })
            if ($matches.Count -ne 1 -or $matches[0] -ine ($name+'='+$view.Options[$name])) {
                throw "Installer setup option is missing or unsafe: $name"
            }
        }
        # The Pascal Win32 interop uses 32-bit pointers even in x64 install mode.
        $hostArchitecture=@($sections['Setup'] | Where-Object { $_ -match '^SetupArchitecture\s*=' })
        if ($hostArchitecture.Count -gt 1 -or ($hostArchitecture.Count -eq 1 -and $hostArchitecture[0] -ine 'SetupArchitecture=x86')) {
            throw 'The installer bootstrap must use the Win32 ABI.'
        }
        # isreadme would synthesize an additional Run entry during compilation.
        if ($sections['Files'].Count -ne 1 -or
            $sections['Files'][0] -cne 'Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs') {
            throw 'Unexpected installer file mapping.'
        }
    }
    $run=$normal['Run']
    if ($run.Count -ne 1 -or
        $run[0] -cne 'Filename: "{app}\FolderLens.exe"; Description: "安装完成后立即启动 FolderLens"; Flags: nowait postinstall skipifsilent runasoriginaluser; Check: CanRunFolderLens') {
        throw 'Unsafe installer Run entry; only the reviewed interactive, original-user FolderLens launch is allowed.'
    }
    if (@($normal['Code'] | Where-Object { $_ -match '^function\s+CanRunFolderLens(?:\(\))?\s*:\s*Boolean\s*;$' }).Count -ne 1) {
        throw 'Installer is missing the post-install original-user launch guard.'
    }
    if (!$Source.Contains('#define VersionNumeric "4.2.7.6"')) { throw 'Installer static provision is missing.' }
}

$script=Resolve-FolderLensOrdinaryPath (Join-Path $PSScriptRoot 'FolderLens.iss') $false
Assert-FolderLensInstallerSource (Get-Content -LiteralPath $script -Raw)
if (!$PayloadDirectory) {
    if (!$ValidateOnly -or $PortableArchive -or $OutputDirectory) { throw 'Supply -PayloadDirectory for payload or archive validation and builds.' }
    return [pscustomobject]@{ StaticOnly=$true; PayloadEntries=0; PortableIdentityChecked=$false }
}
$payload=Resolve-FolderLensOrdinaryPath $PayloadDirectory $true
$base=[IO.Path]::GetFileName($payload)
if ($base -notmatch '^FolderLens-Desktop-Pilot6-P2-02-win-x64[-A-Za-z0-9.]*$') { throw 'Use the current P2-02 published Windows x64 directory.' }
if (!$OutputDirectory) { $OutputDirectory=Join-Path (Split-Path -Parent $payload) ($base + '-distribution') }
$output=[IO.Path]::GetFullPath($OutputDirectory)
$parent=Resolve-FolderLensOrdinaryPath ([IO.Path]::GetDirectoryName($output)) $true
if ($output.Equals($payload,[StringComparison]::OrdinalIgnoreCase) -or
    $output.StartsWith($payload+'\',[StringComparison]::OrdinalIgnoreCase) -or
    $payload.StartsWith($output+'\',[StringComparison]::OrdinalIgnoreCase) -or
    (!$ValidateOnly -and (Test-Path -LiteralPath $output))) {
    throw 'Use a separate, fresh output directory; this script never replaces a release.'
}
$sourceHashes=Get-FolderLensPayloadHashes $payload
foreach ($required in @('FolderLens.exe','FolderLens.dll','wwwroot/desktop.html','folderlens-build.txt')) {
    if (!$sourceHashes.ContainsKey($required)) { throw "Published payload is missing $required." }
}
foreach ($b in @('FolderLens.exe','FolderLens.dll')) {
    $version=(Get-Item -LiteralPath (Join-Path $payload $b)).VersionInfo
    if ($version.FileVersion -ne '4.2.7.6' -or $version.ProductVersion -ne '4.2.7-preview.6.desktop.6') {
        throw 'Publish the matching P2-02 version before building an installer.'
    }
}
if ($PortableArchive) {
    if ($SignMode -eq 'Auto' -and !$env:FOLDERLENS_SIGN_PFX -and !$env:FOLDERLENS_SIGN_THUMBPRINT -and
        !$env:FOLDERLENS_SIGN_AZURE_DLIB -and !$env:FOLDERLENS_SIGN_AZURE_METADATA) { $SignMode='None' }
    if ($SignMode -ne 'None') { throw 'An existing portable ZIP is immutable; sign from a fresh staged payload without -PortableArchive.' }
    $PortableArchive=Resolve-FolderLensOrdinaryPath $PortableArchive $false
    Assert-FolderLensZipPayload $PortableArchive $sourceHashes $base
}
if ($ValidateOnly) {
    return [pscustomobject]@{ StaticOnly=$true; PayloadEntries=$sourceHashes.Count; PortableIdentityChecked=[bool]$PortableArchive }
}

if (!$IsccPath) {
    $cmd=Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd) { $IsccPath=$cmd.Source }
    else {
        $folders=@([Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFilesX86),
            [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)) | Where-Object { $_ }
        $IsccPath=@(foreach ($folder in $folders) {
            foreach ($candidate in @('Inno Setup 7/ISCC.exe','Inno Setup 6/ISCC.exe')) {
                $path=Join-Path $folder $candidate
                if (Test-Path -LiteralPath $path -PathType Leaf) { $path }
            }
        }) | Select-Object -First 1
    }
}
if (!$IsccPath) { throw 'Inno Setup ISCC.exe was not found. Supply -IsccPath, or use -ValidateOnly for a static check without an installer.' }
$compiler=Resolve-FolderLensOrdinaryPath $IsccPath $false
$compilerSig=Get-AuthenticodeSignature -LiteralPath $compiler
if ([IO.Path]::GetFileName($compiler) -ine 'ISCC.exe' -or $compilerSig.Status -ne 'Valid' -or
    $compilerSig.SignerCertificate.GetNameInfo('SimpleName',$false) -ne 'Pyrsys B.V.') {
    throw 'Use a trusted Pyrsys B.V.-signed Inno Setup compiler.'
}

$stage=Join-Path $parent ('.folderlens-release-'+[Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($stage) | Out-Null
try {
    # Inno Setup 6 uses legacy Win32 paths. Do not repeat the full release stem
    # inside the scratch source tree; its ZIP wrapper is written independently.
    $work=[IO.Directory]::CreateDirectory((Join-Path $stage 'p')).FullName
    foreach ($name in $sourceHashes.Keys) {
        $src=Resolve-FolderLensOrdinaryPath (Join-Path $payload $name) $false
        $dest=Join-Path $work $name
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest)) | Out-Null
        [IO.File]::Copy($src,$dest,$false)
    }
    Confirm-FolderLensSameHashes $sourceHashes (Get-FolderLensPayloadHashes $work)
    $appSigning=& (Join-Path $PSScriptRoot 'Sign-Release.ps1') -Files @((Join-Path $work 'FolderLens.exe'),(Join-Path $work 'FolderLens.dll')) -Mode $SignMode
    $finalHashes=Get-FolderLensPayloadHashes $work
    $zipName=$base+'.zip'
    $setupName=$base+'-Setup.exe'
    $zip=Join-Path $stage $zipName
    $setup=Join-Path $stage $setupName
    if ($PortableArchive) { [IO.File]::Copy($PortableArchive,$zip,$false) }
    else { Write-FolderLensPortableArchive $work $zip $finalHashes $base }
    Assert-FolderLensZipPayload $zip $finalHashes $base

    if (@($finalHashes.Keys | Where-Object { (Join-Path $work $_).Length -ge 248 }).Count -gt 0) {
        throw 'The expanded staging paths are too long for Inno Setup 6. Specify an output directory with a shorter absolute parent path.'
    }
    & $compiler '/Q' ('/DPayloadDir='+$work) ('/O'+$stage) ('/F'+[IO.Path]::GetFileNameWithoutExtension($setupName)) $script | Out-Host
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $setup -PathType Leaf)) { throw 'Inno Setup compilation failed.' }
    Confirm-FolderLensSameHashes $finalHashes (Get-FolderLensPayloadHashes $work)
    $installerSigning=& (Join-Path $PSScriptRoot 'Sign-Release.ps1') -Files @($setup) -Mode $SignMode
    if ([bool]$appSigning.Attempted -ne [bool]$installerSigning.Attempted) { throw 'Release signing backend changed during the build.' }
    if ($appSigning.Attempted -and (!$appSigning.Signed -or !$installerSigning.Signed)) { throw 'Requested publisher signing is incomplete.' }

    $artifacts=[System.Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    foreach ($name in @($zipName,$setupName)) {
        $artifacts.Add($name,(Get-FileHash -LiteralPath (Join-Path $stage $name) -Algorithm SHA256).Hash.ToLowerInvariant())
    }
    Write-FolderLensHashManifest $artifacts (Join-Path $stage 'checksums.sha256')
    Write-FolderLensHashManifest $finalHashes (Join-Path $stage 'payload.sha256')
    $signed=$appSigning.Signed -and $installerSigning.Signed
    $evidence=[ordered]@{ schema=1; version='4.2.7-preview.6'; fileVersion='4.2.7.6'; signed=[bool]$signed
        payloadEntries=$finalHashes.Count; suppliedPortableZip=[bool]$PortableArchive
        authenticode=@($appSigning.Files)+@($installerSigning.Files) }
    $evidence | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath (Join-Path $stage 'distribution.json') -Encoding utf8

    # Remove only our newly-created, validated work copy, then publish the fresh pair atomically.
    if ((Resolve-FolderLensOrdinaryPath $work $true) -cne $work -or [IO.Path]::GetDirectoryName($work) -cne $stage) {
        throw 'Staging path changed.'
    }
    Remove-Item -LiteralPath $work -Recurse -Force
    if ((Resolve-FolderLensOrdinaryPath $stage $true) -cne $stage -or [IO.Path]::GetDirectoryName($stage) -cne $parent) {
        throw 'Staging path changed.'
    }
    [IO.Directory]::Move($stage,$output)
    return [pscustomobject]@{ PortableZip=(Join-Path $output $zipName); Installer=(Join-Path $output $setupName)
        Checksums=(Join-Path $output 'checksums.sha256'); PayloadManifest=(Join-Path $output 'payload.sha256')
        Evidence=(Join-Path $output 'distribution.json'); Signed=[bool]$signed }
} finally {
    if (Test-Path -LiteralPath $stage) {
        $current=Resolve-FolderLensOrdinaryPath $stage $true
        if ($current -ceq $stage -and [IO.Path]::GetDirectoryName($current) -ceq $parent -and
            [IO.Path]::GetFileName($current) -match '^\.folderlens-release-[0-9a-f]{32}$') {
            Remove-Item -LiteralPath $current -Recurse -Force
        }
    }
}
