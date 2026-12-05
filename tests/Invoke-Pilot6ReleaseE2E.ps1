#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$RuntimeDirectory,[string]$EvidenceDirectory)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
$repo=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$built=(Resolve-Path -LiteralPath $RuntimeDirectory).ProviderPath
$zip=$built+'.zip'
if(!$EvidenceDirectory){$EvidenceDirectory=Join-Path $repo ('artifacts/pilot6/package-'+[Guid]::NewGuid().ToString('N'))}
$e=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($EvidenceDirectory)
if(Test-Path -LiteralPath $e){throw 'Choose a new evidence directory to keep releases and prior test results intact.'}
[void][IO.Directory]::CreateDirectory($e)
$verified=& (Join-Path $repo 'tools/Test-PilotArchive.ps1') -Kind Runtime -Archive $zip -ReferenceDirectory $built -Report (Join-Path $e 'runtime-archive.json')
if(!$verified.exact){throw 'The release ZIP does not match the published directory.'}
# Evidence directories may be arbitrarily deep. The app-local Windows Desktop
# modules still need a short path on Windows hosts without long path support.
$sandbox=Join-Path $repo ('artifacts/fl6-'+[Guid]::NewGuid().ToString('N').Substring(0,10))
if(Test-Path -LiteralPath $sandbox){throw 'Extraction directory already exists.'}
[void][IO.Directory]::CreateDirectory($sandbox)
[IO.Compression.ZipFile]::ExtractToDirectory($zip,$sandbox)
$release=Join-Path $sandbox $verified.archiveRoot
$exe=Join-Path $release 'FolderLens.exe'
[pscustomobject]@{archiveSha256=$verified.zipSHA256;isolatedPath=$release} |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $e 'isolation.json') -Encoding utf8
$previous=$env:PILOT_PWSH
$env:PILOT_PWSH=(Get-Command pwsh -CommandType Application | Select-Object -First 1 -ExpandProperty Source)
$failed=[Collections.Generic.List[string]]::new()
function NodeGate([string]$label,[string[]]$argv){
    $log=Join-Path $e ($label+'.txt')
    $elapsed=[Diagnostics.Stopwatch]::StartNew()
    & node @argv *> $log
    $code=$LASTEXITCODE
    "EXIT: $code; elapsed seconds: $([Math]::Round($elapsed.Elapsed.TotalSeconds,2))" | Add-Content -LiteralPath $log -Encoding utf8
    if($code){$failed.Add($label);Write-Warning "$label failed: $log"}
    else{Write-Output "PASS $label"}
}
Push-Location -LiteralPath $repo
try{
    NodeGate 'production-e2e' @('tests/desktop-package/run.mjs',$exe,(Join-Path $e 'production-e2e'))
    NodeGate 'modules-e2e' @('tests/modules-package/run.mjs',$release,(Join-Path $e 'modules-e2e'))
    NodeGate 'uninstall-e2e' @('tests/uninstall-package/run.mjs',$release,(Join-Path $e 'uninstall-e2e'))
    NodeGate 'ai-package' @('tests/ai-package/run.mjs',$release,(Join-Path $e 'ai-package'))
    NodeGate 'files-package-preview' @('tests/files-package/run.mjs',$release,(Join-Path $e 'files-package-preview'),'--preview-only')
    try{
        & (Join-Path $PSScriptRoot 'Invoke-DesktopFallback.ps1') -Exe $exe -OutputFile (Join-Path $e 'desktop-fallback.json') *> (Join-Path $e 'desktop-fallback.txt')
        Write-Output 'PASS desktop-fallback'
    }catch{$failed.Add('desktop-fallback');Write-Warning $_}
    try{
        & (Join-Path $repo 'tools/Test-Pilot5Skill.ps1') -AssemblyFile (Join-Path $release 'FolderLens.dll') | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $e 'skill-resources.json') -Encoding utf8
        Write-Output 'PASS skill-resources'
    }catch{$failed.Add('skill-resources');Write-Warning $_}
}finally{
    Pop-Location
    $env:PILOT_PWSH=$previous
}
Write-Output "Evidence: $e"
if($failed.Count){throw ('Failed release gates: '+($failed -join ', '))}
