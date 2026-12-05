#requires -Version 7.0
# Only self-owned fixture files and in-memory/native-boundary substitutes. No installer is launched.
[CmdletBinding()]
param([string]$EvidenceDirectory,[string]$CrossVolumeTestParent,[string]$SignedSample)

$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
$base=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$feed=Join-Path $base 'vendor/feed'
$pwsh=(Get-Command pwsh -CommandType Application | Select-Object -First 1 -ExpandProperty Source)
if(!$EvidenceDirectory){$EvidenceDirectory=Join-Path $base ('artifacts/pilot4/core-'+[guid]::NewGuid().ToString('N'))}
$evidence=[IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($EvidenceDirectory)).FullName
$utf=[Text.UTF8Encoding]::new($false)

function Check([string]$label,[string]$exe,[string[]]$arguments){
    $file=Join-Path $evidence ($label+'.txt')
    $log=@(& $exe @arguments 2>&1 | ForEach-Object {$_.ToString()})
    $code=$LASTEXITCODE
    [IO.File]::WriteAllLines($file,([string[]](@("$exe $($arguments -join ' ')")+$log+@("EXIT: $code"))),$utf)
    if($code -ne 0){throw ("$label failed: "+($log -join [Environment]::NewLine))}
    Write-Output "PASS $label"
}

function Run-NewProject([string]$suite,[string[]]$testArguments){
    $folder=Join-Path $PSScriptRoot $suite
    $projects=@(Get-ChildItem -LiteralPath $folder -File -Filter '*.csproj')
    if($projects.Count -ne 1){throw "Expected exactly one project for $suite"}
    $project=$projects[0].FullName
    Check ($suite+'-build') dotnet @('build',$project,'--nologo','-c','Release','--source',$feed,'-p:NuGetAudit=false')
    $run=@('run','--project',$project,'-c','Release','--no-build','--no-restore')
    if($testArguments.Count){$run+=@('--')+$testArguments}
    Check $suite dotnet $run
}

if($CrossVolumeTestParent){
    $cross=Get-Item -LiteralPath $CrossVolumeTestParent
    if(!$cross.PSIsContainer -or ($cross.Attributes -band [IO.FileAttributes]::ReparsePoint)){
        throw 'Choose an existing local directory on a second NTFS volume.'
    }
    $CrossVolumeTestParent=$cross.FullName
}
if(!$SignedSample){
    $SignedSample=@(${env:ProgramFiles(x86)},$env:ProgramFiles) | Where-Object {$_} |
        ForEach-Object {Join-Path $_ 'Microsoft/Edge/Application/msedge.exe'} |
        Where-Object {Test-Path -LiteralPath $_ -PathType Leaf} | Select-Object -First 1
}
if($SignedSample){
    $SignedSample=(Resolve-Path -LiteralPath $SignedSample).ProviderPath
}

$previousDist=$env:FOLDERLENS_DIST
$previousDiskDist=$env:FOLDERLENS_DISK_UI_DIST
Push-Location -LiteralPath $base
try{
    # Test the just-built bundle, not an unrelated browser bundle inherited from the caller.
    $env:FOLDERLENS_DIST=$null
    $env:FOLDERLENS_DISK_UI_DIST=$null
    if(!(Test-Path -LiteralPath (Join-Path $base 'web/node_modules/.bin/vite.cmd'))){
        Check 'web-install' npm.cmd @('--prefix','web','ci','--prefer-offline','--no-audit','--no-fund')
    }
    Check 'pilot3-regressions' $pwsh @('-NoProfile','-File',(Join-Path $PSScriptRoot 'Invoke-Pilot3Core.ps1'),
        '-EvidenceDirectory',(Join-Path $evidence 'prior-gates'))

    $diskArguments=@()
    if($CrossVolumeTestParent){$diskArguments+=@($CrossVolumeTestParent)}
    Run-NewProject 'Pilot4FileAcceptance' $diskArguments
    if(!$CrossVolumeTestParent){Write-Output 'SKIP optional cross-volume NTFS test: no fixture parent supplied'}

    $coverageArguments=@()
    if($SignedSample){$coverageArguments+=@('--signed-sample',$SignedSample)}
    Run-NewProject 'Pilot4Coverage' $coverageArguments
    if(!$SignedSample){Write-Output 'SKIP Windows signature fixture: no installed Edge or explicit -SignedSample'}

    foreach($item in 'Pilot4DiskUI','Pilot4Coverage'){
        $scripts=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot $item) -File | Where-Object Name -Match '\.(?:e2e|test)\.mjs$' | Sort-Object Name)
        if(($item -eq 'Pilot4DiskUI' -and $scripts.Count -lt 2) -or !$scripts.Count){throw "Expected regressions missing: $item"}
        Check ($item+'-web') node (@('--test')+@($scripts.FullName))
    }
}finally{
    $env:FOLDERLENS_DIST=$previousDist
    $env:FOLDERLENS_DISK_UI_DIST=$previousDiskDist
    Pop-Location
}
Write-Output "Evidence: $evidence"
