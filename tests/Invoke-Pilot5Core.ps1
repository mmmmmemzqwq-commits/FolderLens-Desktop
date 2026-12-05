#requires -Version 7
[CmdletBinding()]param([string]$EvidenceDirectory,[string]$CrossVolumeTestParent)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
if(!$EvidenceDirectory){$EvidenceDirectory=Join-Path $root ('artifacts/pilot5/core-'+[guid]::NewGuid().ToString('N'))}
$e=[IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($EvidenceDirectory)).FullName
function Gate([string]$name,[string]$exe,[string[]]$argv){
    $log=Join-Path $e ($name+'.txt')
    & $exe @argv *> $log
    if($LASTEXITCODE){throw "$name failed: $(Get-Content -LiteralPath $log -Tail 12 | Out-String)"}
    Write-Output "PASS $name"
}
Push-Location -LiteralPath $root
try{
    $legacy=@('-NoProfile','-File',(Join-Path $PSScriptRoot 'Invoke-Pilot4Core.ps1'),'-EvidenceDirectory',(Join-Path $e 'desktop-regressions'))
    if($CrossVolumeTestParent){$legacy+=@('-CrossVolumeTestParent',$CrossVolumeTestParent)}
    Gate 'prior-desktop' (Get-Command pwsh).Source $legacy
    foreach($suite in 'Pilot5Provider','Pilot5Optimizer'){
        $project=Join-Path $PSScriptRoot "$suite/$suite.csproj"
        Gate ($suite+'-build') dotnet @('build',$project,'--nologo','-c','Release','--source',(Join-Path $root 'vendor/feed'),'-p:NuGetAudit=false')
        Gate $suite dotnet @('run','--no-build','--no-restore','--project',$project,'-c','Release')
    }
    Gate 'ai-web' node @('--test','tests/Pilot5UI/protocol.test.mjs','tests/Pilot5UI/browser.e2e.mjs')
}finally{Pop-Location}
Write-Output "Evidence: $e"
