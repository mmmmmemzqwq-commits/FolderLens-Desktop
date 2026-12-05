#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$RuntimeDirectory,[Parameter(Mandatory)][string]$EvidenceDirectory)
$ErrorActionPreference='Stop'
$rt=(Resolve-Path -LiteralPath $RuntimeDirectory).ProviderPath
$root=(Resolve-Path -LiteralPath $EvidenceDirectory).ProviderPath
function Value([string]$name){Get-Content -LiteralPath (Join-Path $root $name) -Raw|ConvertFrom-Json}
function Hash([string]$name){(Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $rt $name)).Hash}
function Require([bool]$okay,[string]$why){if(!$okay){throw $why}}
$native=Value 'production-e2e.json';$un=Value 'uninstall-e2e.json';$modules=Value 'modules-e2e.json'
$files=Value 'files-e2e.json';$zoom=Value 'zoom-e2e.json';$fallback=Value 'fallback.json'
$dll=Hash 'FolderLens.dll';$exe=Hash 'FolderLens.exe'
foreach($log in @($native,$un,$modules,$files,$zoom,$fallback)){Require ($log.ok -eq $true) 'A packaged run did not pass'}
foreach($record in @($native.hostSHA256,$un.dllHash,$modules.dllSHA256,$files.dllSHA256,$zoom.dllSHA256,$fallback.dllHash)){Require ($record -eq $dll) 'A report belongs to a different host DLL'}
Require ($native.exeSHA256 -eq $exe -and $un.releaseExeHash -eq $exe) 'Executable mismatch'
$assets=Get-ChildItem -LiteralPath (Join-Path $rt 'wwwroot') -File -Recurse
foreach($log in @($un,$modules,$files,$zoom)){
    Require (@($log.resources.PSObject.Properties).Count -eq @($assets).Count) 'Web resource count changed'
    foreach($f in $assets){$rel=[IO.Path]::GetRelativePath((Join-Path $rt 'wwwroot'),$f.FullName).Replace('\','/')
        Require ($log.resources.PSObject.Properties[$rel].Value -eq (Get-FileHash -LiteralPath $f.FullName).Hash) "Resource mismatch: $rel"}
}
Require ($native.fixtureAndProfileRemoved -and $un.cleanup -and $modules.cleanup -and $files.cleanedLiveFixtures -and $zoom.cleanedLiveFixtures) 'A fixture cleanup did not complete'
Require ($un.realInstalledApplicationsSubmitted -eq 0 -and $null -ne $un.realInstalledApplicationsSubmitted) 'The uninstall gate must be sample-only'
Require ($null -ne ($un.steps|Where-Object { $_.crossVolume -eq $true -and $_.argv -contains '/allusers' })) 'Missing cross-drive vendor argument check'
Require ($null -ne ($un.steps|Where-Object { $_.actualUacShown -eq $false -and $_.windowsReceipt -eq 'requested' })) 'Missing isolated Windows single-item receipt check'
Require ($null -ne ($native.steps|Where-Object { $_.delta -eq '2097152' -and $_.before -eq '3145728' -and $_.after -eq '5242880' })) 'Missing restart byte comparison'
Require ($files.mode -ne 'preview-only' -and @($files.leftInWindowsRecycleBin).Count -eq 2 -and @($zoom.leftInWindowsRecycleBin).Count -eq 0) 'Wrong fixture/capture modes'
Require ($null -ne ($zoom.steps|Where-Object { $_.actual.zoomFactor -eq 1.5 -and $_.actual.width -eq 900 -and $_.actual.height -eq 600 })) 'Missing native compact zoom run'
$originals=@(Value 'original-archives.json');Require ($originals.Count -eq 10 -and @($originals|Where-Object {$_.unchanged -ne $true}).Count -eq 0) 'Missing original archive comparison'
$archive=& (Join-Path $PSScriptRoot '../tools/Test-PilotArchive.ps1') -Kind Runtime -Archive ($rt+'.zip') -ReferenceDirectory $rt
[pscustomobject][ordered]@{ok=$true;version=(Get-Item -LiteralPath (Join-Path $rt 'FolderLens.exe')).VersionInfo.ProductVersion;exeSHA256=$exe;dllSHA256=$dll;runtimeSHA256=$archive.zipSHA256;runtimeFiles=$archive.fileCount;runtimeBytes=$archive.zipBytes;webAssets=@($assets).Count;realExeSteps=$native.steps.Count;modulesFixtureSteps=$modules.steps.Count;uninstallFixtureSteps=$un.steps.Count;filesFixtureSteps=$files.steps.Count;zoomFixtureSteps=$zoom.steps.Count;actualUninstalls=$un.realInstalledApplicationsSubmitted;unchangedPreviousArchives=$originals.Count}
