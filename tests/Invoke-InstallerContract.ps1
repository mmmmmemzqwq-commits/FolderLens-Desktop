#requires -Version 7.0
[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../tools/ReleaseIntegrity.ps1')
$installSource=Get-Content -LiteralPath (Join-Path $PSScriptRoot '../tools/FolderLens.iss') -Raw
$installerBuilder=Join-Path $PSScriptRoot '../tools/Build-Installer.ps1'
$verified=& $installerBuilder -ValidateOnly
if (!$verified.StaticOnly) { throw 'Installer source validation did not run.' }
foreach ($marker in @('PrivilegesRequired=lowest','PrivilegesRequiredOverridesAllowed=commandline dialog',
    'PrivilegesRequiredOverrideText2=', '为所有用户安装（推荐：如需软件实时网速）', '仅为当前用户安装（默认）',
    'Program Files','无需管理员权限','只能查看各软件的 TCP 连接数','手动启用并确认','取决于 Windows 和安装环境',
    'DisableDirPage=no','AppendDefaultDirName=yes','[Run]','postinstall','skipifsilent','runasoriginaluser','Check: CanRunFolderLens')) {
    if (!$installSource.Contains($marker)) { throw 'Missing install-mode education, directory selection or safe launch.' }
}

$directoryBody=[regex]::Match($installSource,'(?ms)^function ValidateInstallDirectory\b.*?(?=^#ifndef FolderLensFixtureDir\r?\nfunction OpenPeerProcess\b)').Value
$nextBody=[regex]::Match($installSource,'(?ms)^function NextButtonClick\b.*?(?=^#endif\b)').Value
$prepareBody=[regex]::Match($installSource,'(?ms)^function PrepareToInstall\b.*?(?=^function InitializeUninstall\b)').Value
if ($directoryBody -notmatch '(?s)SafeDirectoryChain\(TargetDir\).*SafeProgramDirectory\(TargetDir\).*IsEmptyOrProgramDirectory\(TargetDir\).*IsAdmin and not SafeMachineInstallDirectory\(TargetDir\)') {
    throw 'Machine install destinations must still pass every directory and ACL check.'
}
if ($nextBody -notmatch '(?s)wpSelectDir\) and not WizardSilent.*ValidateInstallDirectory\(WizardDirValue, Target\).*if Error <> .{2} then.*NeedsCustomMachineDirectoryConfirmation\(Target\).*MB_YESNO or MB_DEFBUTTON2.*Response <> IDYES.*ConfirmedMachineDirectory := Target;') {
    throw 'Alternate protected machine folders must use a path-bound confirmation, with No as default.'
}
if ($prepareBody -notmatch "(?s)ValidateInstallDirectory\(ExpandConstant\('\{app\}'\), Target\).*NeedsCustomMachineDirectoryConfirmation\(Target\).*WizardSilent or.*CompareText\(ConfirmedMachineDirectory, Target\)") {
    throw 'Install must revalidate and require the interactive confirmation for that exact custom directory.'
}
'PASS custom machine-directory confirmation is path-bound, default No, and unavailable to silent setup.'
$root=[IO.Directory]::CreateTempSubdirectory('FolderLens-P2-02-integrity-').FullName
try {
    $payload=[IO.Directory]::CreateDirectory((Join-Path $root payload)).FullName
    [IO.Directory]::CreateDirectory((Join-Path $payload wwwroot)) | Out-Null
    [IO.File]::WriteAllText((Join-Path $payload 'FolderLens.exe'),'fake-versioned-input')
    [IO.File]::WriteAllText((Join-Path $payload 'wwwroot/中文.txt'),'精确比较')
    $hashes=Get-FolderLensPayloadHashes $payload
    if ($hashes.Count -ne 2 -or !$hashes.ContainsKey('wwwroot/中文.txt')) { throw 'Payload manifest mismatch.' }
    $zip=Join-Path $root good.zip
    [IO.Compression.ZipFile]::CreateFromDirectory($payload,$zip)
    Assert-FolderLensZipPayload $zip $hashes
    $wrapped=Join-Path $root wrapped.zip
    [IO.Compression.ZipFile]::CreateFromDirectory($payload,$wrapped,[IO.Compression.CompressionLevel]::Optimal,$true)
    Assert-FolderLensZipPayload $wrapped $hashes 'payload'
    $logical=Join-Path $root short-stage-root.zip
    Write-FolderLensPortableArchive $payload $logical $hashes 'FolderLens-Desktop-Pilot6-P2-02-full-name'
    Assert-FolderLensZipPayload $logical $hashes 'FolderLens-Desktop-Pilot6-P2-02-full-name'
    function Reject([scriptblock]$action) {
        $failed=$false
        try { & $action } catch { $failed=$true }
        if (!$failed) { throw 'Unsafe/stale input was accepted.' }
    }
    # Exercise the same guard on copies, never on the real script being built.
    $testTools=[IO.Directory]::CreateDirectory((Join-Path $root 'guard-tools')).FullName
    Copy-Item -LiteralPath $installerBuilder,(Join-Path $PSScriptRoot '../tools/ReleaseIntegrity.ps1') -Destination $testTools
    $testBuilder=Join-Path $testTools 'Build-Installer.ps1'
    $testInstaller=Join-Path $testTools 'FolderLens.iss'
    Set-Content -LiteralPath $testInstaller -Encoding utf8 -Value $installSource
    if (!(& $testBuilder -ValidateOnly).StaticOnly) { throw 'Unmodified installer copy failed source validation.' }
    $runRecord=[regex]::Match($installSource,'(?im)^Filename: "\{app\}\\FolderLens\.exe";.*\bpostinstall\b[^\r\n]*').Value
    if (!$runRecord) { throw 'Could not identify the installer finish-page entry.' }
    $extraRun='Filename: "{app}\Other.exe"; Flags: nowait postinstall skipifsilent runasoriginaluser'
    $fixtureRun=@('#ifdef FolderLensFixtureDir','[Run]',$runRecord,'#endif') -join "`n"
    foreach ($variant in @(
        $installSource.Replace($runRecord, ($runRecord -replace '\s+skipifsilent\b','')),
        $installSource.Replace($runRecord,($runRecord+' runascurrentuser')),
        $installSource.Replace($runRecord,($runRecord+'; Parameters: "/other"')),
        $installSource.Replace($runRecord,($runRecord -replace '; Check: CanRunFolderLens$','')),
        $installSource.Replace($runRecord,($runRecord+"`n"+$extraRun)),
        $installSource.Replace('[Run]',"[Run]`n[Run]"),
        ($installSource+"`n"+$fixtureRun),
        $installSource.Replace('DisableDirPage=no','DisableDirPage=yes'),
        $installSource.Replace('RedirectionGuard=yes',"RedirectionGuard=yes`nSetupArchitecture=x64"),
        ($installSource -replace '(?m)^\s*UsePreviousAppDir=no\s*$','UsePreviousAppDir=yes'),
        $installSource.Replace('recursesubdirs createallsubdirs','recursesubdirs createallsubdirs isreadme'),
        ($installSource+"`n#include ""unreviewed.iss"""),
        ($installSource+"`n[UninstallRun]"),
        ($installSource+"`n[InstallDelete]"),
        ($installSource+"`n[UninstallDelete]"),
        ($installSource+"`n[Registry]"),
        ($installSource+"`nDeleteFile('unreviewed');"),
        ($installSource+"`nDelTree('unreviewed');")
    )) {
        Set-Content -LiteralPath $testInstaller -Encoding utf8 -Value $variant
        Reject { & $testBuilder -ValidateOnly }
    }
    'PASS installer static gate; unsafe launch, fixture settings, preprocessors and deletion directives rejected.'
    [IO.File]::WriteAllText((Join-Path $payload 'FolderLens.exe'),'stale-content-must-not-pass')
    Reject { Assert-FolderLensZipPayload $zip (Get-FolderLensPayloadHashes $payload) }
    $bad=Join-Path $root bad.zip
    Copy-Item -LiteralPath $zip -Destination $bad
    $z=[IO.Compression.ZipFile]::Open($bad,[IO.Compression.ZipArchiveMode]::Update)
    try { $null=$z.CreateEntry('../outside.txt') } finally { $z.Dispose() }
    Reject { Assert-FolderLensZipPayload $bad $hashes }
    $bad=Join-Path $root dup.zip
    Copy-Item -LiteralPath $zip -Destination $bad
    $z=[IO.Compression.ZipFile]::Open($bad,[IO.Compression.ZipArchiveMode]::Update)
    try { $null=$z.CreateEntry('folderlens.EXE') } finally { $z.Dispose() }
    Reject { Assert-FolderLensZipPayload $bad $hashes }
    'PASS install-mode education and default privilege; exact payload/ZIP identity, Unicode filenames, changed bytes, traversal and case aliases rejected.'
} finally {
    $actual=(Resolve-Path -LiteralPath $root).Path
    if ($actual -eq $root -and [IO.Path]::GetFileName($actual).StartsWith('FolderLens-P2-02-integrity-')) {
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}
