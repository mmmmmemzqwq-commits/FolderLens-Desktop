#requires -Version 7.0
# Only synthetic fixtures. No live installation record or registered uninstaller is used.
[CmdletBinding()]param([string]$EvidenceDirectory)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
$base=(Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
if(!$EvidenceDirectory){$EvidenceDirectory=Join-Path $base ('artifacts/pilot3/core-'+[guid]::NewGuid().ToString('N'))}
$evidence=[IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($EvidenceDirectory)).FullName
$feed=Join-Path $base 'vendor/feed'
$utf=[Text.UTF8Encoding]::new($false)
function Check([string]$label,[string]$exe,[string[]]$argv){
    $file=Join-Path $evidence ($label+'.txt')
    $log=@(& $exe @argv 2>&1 | ForEach-Object {$_.ToString()})
    $code=$LASTEXITCODE
    [IO.File]::WriteAllLines($file,([string[]](@("$exe $($argv -join ' ')")+$log+@("EXIT: $code"))),$utf)
    if($code -ne 0){throw ("$label failed: "+($log -join [Environment]::NewLine))}
    Write-Output "PASS $label"
}
Push-Location -LiteralPath $base
try{
    $projects=@('PilotUninstallBackendAcceptance','DesktopUninstallSessionAcceptance','PilotClassicUninstallAcceptance','DesktopDiskSessionAcceptance','SpaceEngineAcceptance','Pilot3TempAcceptance','Pilot3StartupAcceptance','Pilot3NetworkAcceptance')
    foreach($project in $projects){
        $path="tests/$project/$project.csproj"
        Check ($project+'-build') dotnet @('build',$path,'--nologo','-c','Release','--source',$feed,'-p:NuGetAudit=false')
        $arguments=@('run','--project',$path,'-c','Release','--no-build','--no-restore')
        if($project -eq 'DesktopDiskSessionAcceptance'){$arguments+=@('--',$evidence)}
        Check $project dotnet $arguments
    }
    foreach($script in 'build:desktop','test','test:desktop:browser'){
        Check ('web-'+$script.Replace(':','-')) npm.cmd @('--prefix','web','run',$script)
    }
    Check 'temp-protocol' node @('--test','tests/Pilot3TempAcceptance/protocol.test.mjs')
    Check 'temp-browser' node @('--test','tests/Pilot3TempAcceptance/browser.e2e.mjs')
    Check 'startup-browser' node @('--test','web/tests/startup-browser.e2e.mjs')
    Check 'archive-negative-controls' (Get-Command pwsh -CommandType Application | Select-Object -First 1 -ExpandProperty Source) @('-NoProfile','-File',(Join-Path $PSScriptRoot 'Invoke-PilotArchiveTests.ps1'))
}finally{Pop-Location}
Write-Output "Evidence: $evidence"
