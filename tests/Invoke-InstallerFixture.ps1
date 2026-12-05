#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$IsccPath,[string]$EvidencePath,[string]$PayloadDirectory)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../tools/ReleaseIntegrity.ps1')
$compiler=Resolve-FolderLensOrdinaryPath $IsccPath $false
$signature=Get-AuthenticodeSignature -LiteralPath $compiler
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.GetNameInfo('SimpleName',$false) -ne 'Pyrsys B.V.') {
    throw 'Use the verified official compiler for the isolated fixture.'
}
$script=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../tools/FolderLens.iss')).Path
$root=[IO.Directory]::CreateTempSubdirectory('FolderLens-P2-02-fixture-').FullName
$links=[System.Collections.Generic.List[string]]::new()
$report=[ordered]@{isolated=$true; registry=$false; shortcuts=$false; admin=$false}
function Ensure([bool]$ok,[string]$why) { if (!$ok) { throw $why } }
function Invoke-Fixture([string]$Exe,[string[]]$Arguments) {
    $options=[Diagnostics.ProcessStartInfo]::new($Exe)
    $options.UseShellExecute=$false
    $options.CreateNoWindow=$true
    foreach ($token in $Arguments) { $options.ArgumentList.Add($token) }
    $process=[Diagnostics.Process]::Start($options)
    try {
        if (!$process.WaitForExit(30000)) { throw 'The isolated fixture did not exit promptly.' }
        return $process.ExitCode
    } finally { $process.Dispose() }
}
function Confirm-InstalledPayload([string]$Path,$Expected) {
    $installed=Get-FolderLensPayloadHashes $Path
    foreach ($relative in $Expected.Keys) {
        Ensure ($installed.ContainsKey($relative) -and $installed[$relative] -ceq $Expected[$relative]) 'Installed payload differs from the compiler input.'
    }
}
function Confirm-NoRunEntry([string]$LogPath) {
    # The uninstaller stub can return before the real uninstaller closes its
    # log. Wait for an exclusive read so the negative is about the full log.
    $stream=$null
    for ($attempt=0; $attempt -lt 100; $attempt++) {
        try {
            $stream=[IO.File]::Open($LogPath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::None)
            break
        } catch [IO.IOException] {
            if ($attempt -eq 99) { throw }
            Start-Sleep -Milliseconds 50
        }
    }
    try {
        $reader=[IO.StreamReader]::new($stream)
        try { $log=$reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally { $stream.Dispose() }
    Ensure ($log -match '(?m)Log opened\.' -and $log -match '(?m)Log closed\.') 'Inno did not produce a complete process-dispatch log.'
    # Inno logs [Run] and [UninstallRun] before dispatch, using distinct markers.
    Ensure ($log -notmatch '(?m)-- Run entry --|Running (?:Shell)?Exec filename:') 'A silent lifecycle attempted to run an installer command.'
}
function Link-Own([string]$Link,[string]$Target) {
    if (![IO.Path]::GetFullPath($Link).StartsWith($root+'\',[StringComparison]::OrdinalIgnoreCase) -or
        ![IO.Path]::GetFullPath($Target).StartsWith($root+'\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Fixture junction escaped its private root.' }
    New-Item -ItemType Junction -Path $Link -Target $Target | Out-Null
    $links.Add($Link)
}
function Unlink-Own([string]$Link) {
    if (Test-Path -LiteralPath $Link) {
        $item=Get-Item -LiteralPath $Link -Force
        Ensure (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) 'Expected fixture junction, not an ordinary folder.'
        [IO.Directory]::Delete($item.FullName,$false)
    }
    [void]$links.Remove($Link)
}
try {
    $witness=$null
    if ($PayloadDirectory) {
        $payload=Resolve-FolderLensOrdinaryPath $PayloadDirectory $true
        $version=(Get-Item -LiteralPath (Join-Path $payload 'FolderLens.exe')).VersionInfo
        Ensure ($version.ProductVersion -eq '4.2.7-preview.6.desktop.6') 'Use the final P2-02 payload.'
    } else {
        $payload=[IO.Directory]::CreateDirectory((Join-Path $root payload)).FullName
        $web=[IO.Directory]::CreateDirectory((Join-Path $payload wwwroot)).FullName
        # Use a valid, inert executable rather than a text file for the default
        # stand-in. Any accidental application launch would leave this canary.
        $witness=Join-Path $root 'folderlens-launched.txt'
        $source=Join-Path $root 'launch-control.iss'
        $control=Join-Path $root 'launch-control.exe'
        $literal=$witness.Replace("'","''")
        @"
[Setup]
AppName=FolderLens isolated launch control
AppVersion=1.0
DefaultDirName={tmp}\FolderLens-Isolated-Launch-Control
CreateUninstallRegKey=no
Uninstallable=no
UsePreviousAppDir=no
PrivilegesRequired=lowest
[Code]
function InitializeSetup(): Boolean;
begin
  SaveStringToFile('$literal', 'launch witnessed', False);
  Result := False;
end;
"@ | Set-Content -LiteralPath $source -Encoding utf8BOM
        & $compiler '/Q' ('/O'+$root) '/Flaunch-control' $source | Out-Host
        Ensure ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $control -PathType Leaf)) 'The isolated app-launch canary did not compile.'
        $null=Invoke-Fixture $control @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART')
        Ensure ((Get-Content -LiteralPath $witness -Raw) -ceq 'launch witnessed') 'The app-launch canary did not observe its positive control.'
        [IO.File]::Delete($witness)
        [IO.File]::Copy($control, (Join-Path $payload 'FolderLens.exe'))
        [IO.File]::WriteAllText((Join-Path $payload 'FolderLens.dll'),'fixture only')
        [IO.File]::WriteAllText((Join-Path $web '桌面.html'),'fixture only')
    }
    $report.productionPayload=[bool]$PayloadDirectory
    $data=[IO.Directory]::CreateDirectory((Join-Path $root 'private-profile-fixtures')).FullName
    foreach ($dir in @('current/recovery','legacy/recovery')) {
        $fixture=[IO.Directory]::CreateDirectory((Join-Path $data $dir)).FullName
        [IO.File]::WriteAllText((Join-Path $fixture 'keep.txt'),'staged sentinel')
    }
    [IO.File]::WriteAllText((Join-Path $data 'ui-prefs.json'),'mock settings')
    $dataHashes=Get-FolderLensPayloadHashes $data
    $payloadHashes=Get-FolderLensPayloadHashes $payload

    $programs=Join-Path $root Programs
    $install=Join-Path $programs FolderLens
    $setup=Join-Path $root isolated.exe
    & $compiler '/Q' ('/DPayloadDir='+$payload) ('/DFolderLensFixtureDir='+$install) ('/O'+$root) '/Fisolated' $script | Out-Host
    Ensure ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $setup -PathType Leaf)) 'Could not compile the isolated installer.'
    $argsSetup=@('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART')
    $argsUninstall=@('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART')
    $dataDenialLog=Join-Path $root 'nonempty-data-rejected.log'
    Ensure ((Invoke-Fixture $setup ($argsSetup+('/DIR='+$data)+('/LOG='+$dataDenialLog))) -ne 0) 'Installer accepted an alternate data destination.'
    Ensure ((Get-Content -LiteralPath $dataDenialLog -Raw).Contains('所选文件夹已有其他文件')) 'The nonempty data destination rejection did not give actionable guidance.'
    Confirm-FolderLensSameHashes $dataHashes (Get-FolderLensPayloadHashes $data)
    $report.alternatePathRejected=$true
    Link-Own $programs $data
    Ensure ((Invoke-Fixture $setup $argsSetup) -ne 0) 'Installer accepted a linked Programs ancestor.'
    Confirm-FolderLensSameHashes $dataHashes (Get-FolderLensPayloadHashes $data)
    Unlink-Own $programs
    $report.linkedAncestorRejected=$true

    [IO.Directory]::CreateDirectory($programs) | Out-Null
    # This linked target looks like a valid upgrade. The rejection must not
    # accidentally pass only because the destination lacks FolderLens.exe.
    $linkedUpgrade=[IO.Directory]::CreateDirectory((Join-Path $root 'linked-upgrade')).FullName
    [IO.File]::Copy((Join-Path $payload 'FolderLens.exe'),(Join-Path $linkedUpgrade 'FolderLens.exe'))
    $linkedUpgradeHashes=Get-FolderLensPayloadHashes $linkedUpgrade
    Link-Own $install $linkedUpgrade
    Ensure ((Invoke-Fixture $setup $argsSetup) -ne 0) 'Installer accepted a linked application root.'
    Confirm-FolderLensSameHashes $linkedUpgradeHashes (Get-FolderLensPayloadHashes $linkedUpgrade)
    Confirm-FolderLensSameHashes $dataHashes (Get-FolderLensPayloadHashes $data)
    Unlink-Own $install
    [IO.Directory]::CreateDirectory($install) | Out-Null
    $existingApp=Join-Path $install 'FolderLens.exe'
    [IO.File]::Copy((Join-Path $payload 'FolderLens.exe'),$existingApp)
    $linkedWeb=Join-Path $install wwwroot
    Link-Own $linkedWeb $data
    Ensure ((Invoke-Fixture $setup $argsSetup) -ne 0) 'Existing payload link was accepted.'
    Confirm-FolderLensSameHashes $dataHashes (Get-FolderLensPayloadHashes $data)
    Unlink-Own $linkedWeb
    [IO.File]::Delete($existingApp)
    $report.linkedRootAndSubtreeRejected=$true

    Ensure ((Invoke-Fixture $setup $argsSetup) -eq 0) 'Ordinary isolated installation failed.'
    Confirm-InstalledPayload $install $payloadHashes
    $uninstaller=Join-Path $install 'unins000.exe'
    Ensure (Test-Path -LiteralPath $uninstaller -PathType Leaf) 'The isolated uninstall engine was not created.'
    $malformed=Join-Path $install 'existing-link'
    Link-Own $malformed $data
    $null=Invoke-Fixture $uninstaller $argsUninstall
    Ensure (Test-Path -LiteralPath (Join-Path $install 'FolderLens.exe')) 'Uninstaller ignored a linked subtree.'
    Confirm-FolderLensSameHashes $dataHashes (Get-FolderLensPayloadHashes $data)
    Unlink-Own $malformed
    Ensure ((Invoke-Fixture $uninstaller $argsUninstall) -eq 0) 'Ordinary isolated uninstall failed.'
    foreach ($relative in $payloadHashes.Keys) {
        Ensure (!(Test-Path -LiteralPath (Join-Path $install $relative))) 'Uninstaller left a payload file behind.'
    }
    Confirm-FolderLensSameHashes $dataHashes (Get-FolderLensPayloadHashes $data)
    $report.installUninstall=$true

    $custom=Join-Path $root 'Custom Install\FolderLens'
    $installLog=Join-Path $root 'custom-install.log'
    $upgradeLog=Join-Path $root 'custom-upgrade.log'
    $uninstallLog=Join-Path $root 'custom-uninstall.log'
    Ensure (!(Test-Path -LiteralPath $custom)) 'Custom destination is not new.'
    Ensure ((Invoke-Fixture $setup ($argsSetup+('/DIR='+$custom)+('/LOG='+$installLog))) -eq 0) 'Silent installation to a clean custom /DIR failed.'
    Confirm-InstalledPayload $custom $payloadHashes
    Confirm-NoRunEntry $installLog
    Confirm-FolderLensSameHashes $dataHashes (Get-FolderLensPayloadHashes $data)

    Ensure ((Invoke-Fixture $setup ($argsSetup+('/DIR='+$custom)+('/LOG='+$upgradeLog))) -eq 0) 'Silent upgrade of an existing FolderLens directory failed.'
    Confirm-InstalledPayload $custom $payloadHashes
    Confirm-NoRunEntry $upgradeLog
    $customUninstaller=Join-Path $custom 'unins000.exe'
    Ensure (Test-Path -LiteralPath $customUninstaller -PathType Leaf) 'The custom uninstall engine was not created.'
    Ensure ((Invoke-Fixture $customUninstaller ($argsUninstall+('/LOG='+$uninstallLog))) -eq 0) 'Silent uninstall of the custom installation failed.'
    Confirm-NoRunEntry $uninstallLog
    foreach ($relative in $payloadHashes.Keys) {
        Ensure (!(Test-Path -LiteralPath (Join-Path $custom $relative))) 'Custom uninstaller left a payload file behind.'
    }
    if ($null -ne $witness) {
        Ensure (!(Test-Path -LiteralPath $witness)) 'The silent fixture launched FolderLens.exe.'
        $report.inertLaunchCanaryStayedClear=$true
    }
    $report.customDirectoryInstallUpgradeUninstall=$true
    $report.silentLifecycleHadNoRunEntries=$true
    Confirm-FolderLensSameHashes $dataHashes (Get-FolderLensPayloadHashes $data)
    $report.currentAndLegacyDataUnchanged=$true
    $report.installedPayloadEntries=$payloadHashes.Count
    'PASS isolated Inno install/upgrade/uninstall, custom /DIR, exact installed bytes, nonempty/junction rejections, silent no-launch check, and preserved current/legacy sentinels.'
} finally {
    foreach ($link in @($links.ToArray())) { Unlink-Own $link }
    $actual=Resolve-FolderLensOrdinaryPath $root $true
    if ($actual -ceq $root -and [IO.Path]::GetFileName($actual).StartsWith('FolderLens-P2-02-fixture-')) {
        Remove-Item -LiteralPath $actual -Recurse -Force
        $report.cleanup=$true
    }
    if ($EvidencePath) { $report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $EvidencePath -Encoding utf8 }
}
