#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$SourceZip,[Parameter(Mandatory)][string]$RuntimeDirectory,[Parameter(Mandatory)][string]$Scratch)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
$base=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$zip=(Resolve-Path -LiteralPath $SourceZip).ProviderPath
$runtime=(Resolve-Path -LiteralPath $RuntimeDirectory).ProviderPath
$tmp=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Scratch)
if(Test-Path -LiteralPath $tmp){throw 'Scratch must be a new directory.'}
$verified=& (Join-Path $PSScriptRoot 'Test-PilotArchive.ps1') -Kind Source -Archive $zip -ReferenceDirectory $base
if(!$verified.exact){throw 'Unverified source ZIP'}
[void][IO.Directory]::CreateDirectory($tmp)
[IO.Compression.ZipFile]::ExtractToDirectory($zip,$tmp)
$repo=Join-Path $tmp $verified.archiveRoot
$web=Join-Path $repo 'web'
function Gate([string]$name,[string]$program,[string[]]$argv){
    & $program @argv *> (Join-Path $tmp ($name+'.txt'))
    if($LASTEXITCODE){throw "$name failed; see the log in $tmp"}
}
Gate 'npm-ci' npm.cmd @('--prefix',$web,'ci','--prefer-offline','--no-audit','--no-fund')
Gate 'typecheck' npm.cmd @('--prefix',$web,'run','typecheck')
Gate 'desktop-assets' npm.cmd @('--prefix',$web,'run','build:desktop')
$hostOut=Join-Path $tmp 'rebuilt'
Gate 'host' dotnet @('publish',(Join-Path $repo 'src/FolderLens/FolderLens.csproj'),'-c','Release','-r','win-x64','--no-self-contained','--nologo','--source',(Join-Path $repo 'vendor/feed'),'-p:NuGetAudit=false','-p:UseAppHost=true','-p:AppHostDotNetSearch=AppRelative','-p:AppHostRelativeDotNet=runtime','-p:DebugSymbols=false','-p:DebugType=none','-o',$hostOut)
$compared=[Collections.Generic.List[object]]::new()
function Check([string]$releaseRel,[string]$rebuilt){
    $from=(Get-FileHash -LiteralPath (Join-Path $runtime $releaseRel)).Hash
    $now=(Get-FileHash -LiteralPath $rebuilt).Hash
    if($from -cne $now){throw "Clean build did not match $releaseRel"}
    $compared.Add([ordered]@{file=$releaseRel;sha256=$now})
}
foreach($name in @('FolderLens.exe','FolderLens.dll','FolderLens.deps.json','FolderLens.runtimeconfig.json')){
    Check $name (Join-Path $hostOut $name)
}
$dist=Join-Path $web 'dist-desktop'
function WebFiles([string]$root){
    Get-ChildItem -LiteralPath $root -File -Recurse | ForEach-Object {[IO.Path]::GetRelativePath($root,$_.FullName).Replace('\','/')} | Sort-Object
}
$shipped=Join-Path $runtime 'wwwroot'
$names=@(WebFiles $shipped);$other=@(WebFiles $dist)
if(Compare-Object $names $other -CaseSensitive){throw 'Web output file set differs from shipping bundle'}
foreach($name in $names){Check ('wwwroot/'+$name) (Join-Path $dist $name)}
$result=[ordered]@{ok=$true;sourceSHA256=$verified.zipSHA256;filesVerified=$compared.Count;files=$compared;scratch=$tmp;dotnet=(& dotnet --version);node=(& node --version)}
$result|ConvertTo-Json -Depth 4|Set-Content -LiteralPath (Join-Path $tmp 'result.json') -Encoding utf8
[pscustomobject]$result
