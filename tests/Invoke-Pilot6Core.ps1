#requires -Version 7.0
[CmdletBinding()]param([string]$EvidenceDirectory,[string]$CrossVolumeTestParent)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
$repo=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
if(!$EvidenceDirectory){$EvidenceDirectory=Join-Path $repo ('artifacts/pilot6/core-'+[guid]::NewGuid().ToString('N'))}
$e=[IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($EvidenceDirectory)).FullName
function Gate([string]$name,[string]$program,[string[]]$argv){
    $log=Join-Path $e ($name+'.txt')
    $line=@(& $program @argv 2>&1 | ForEach-Object {$_.ToString()})
    $code=$LASTEXITCODE
    [IO.File]::WriteAllLines($log,([string[]](@("$program $($argv -join ' ')")+$line+@("EXIT: $code"))),[Text.UTF8Encoding]::new($false))
    if($code -ne 0){throw "$name failed; see $log"}
    Write-Output "PASS $name"
}
Push-Location -LiteralPath $repo
try{
    $pwsh=(Get-Command pwsh -CommandType Application | Select-Object -First 1 -ExpandProperty Source)
    $previous=@('-NoProfile','-File',(Join-Path $PSScriptRoot 'Invoke-Pilot5Core.ps1'),'-EvidenceDirectory',(Join-Path $e 'pilot5-regressions'))
    if($CrossVolumeTestParent){$previous+=@('-CrossVolumeTestParent',$CrossVolumeTestParent)}
    Gate 'pilot5-regressions' $pwsh $previous
    $project=Join-Path $PSScriptRoot 'DesktopPreferencesAcceptance/DesktopPreferencesAcceptance.csproj'
    Gate 'desktop-preferences-build' dotnet @('build',$project,'-c','Release','--nologo','--source',(Join-Path $repo 'vendor/feed'),'-p:NuGetAudit=false')
    Gate 'desktop-preferences' dotnet @('run','--no-build','--no-restore','--project',$project,'-c','Release')
    foreach($suite in 'DiskScanAnalyticsAcceptance','SnapshotHistoryAcceptance','TempTierScanAcceptance','TempTierRecoveryAcceptance',
        'ModernStartupAcceptance','ModernAppsAcceptance','NetworkMeterAcceptance','NetworkSessionP104Acceptance','DesktopEtwHelperAcceptance',
        'DiagnosticContextAcceptance','DiagnosticSnapshotCaptureAcceptance','WebViewStartupAcceptance','UpdateCheckAcceptance',
        'HomeOverviewAcceptance','AiToolProviderAcceptance','OptimizerLocalToolsAcceptance','DesktopCleanupAcceptance','CleanupLargeAppAdvisorAcceptance',
        'SystemMaintenanceObservationsAcceptance','SystemMaintenanceAcceptance','CleanupAiAssessorAcceptance'){
        $project=Join-Path $PSScriptRoot "$suite/$suite.csproj"
        Gate ($suite+'-build') dotnet @('build',$project,'-c','Release','--nologo','--source',(Join-Path $repo 'vendor/feed'),'-p:NuGetAudit=false')
        Gate $suite dotnet @('run','--no-build','--no-restore','--project',$project,'-c','Release')
    }
    Gate 'installer-contract' $pwsh @('-NoProfile','-File',(Join-Path $PSScriptRoot 'Invoke-InstallerContract.ps1'))
    Gate 'network-browser' node @('--test','web/tests/network-browser.e2e.mjs')
}finally{Pop-Location}
Write-Output "Evidence: $e"
