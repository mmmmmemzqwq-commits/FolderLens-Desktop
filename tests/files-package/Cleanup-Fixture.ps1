#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Id)
$ErrorActionPreference='Stop'
if($Id -cnotmatch '^[a-f0-9]{32}$'){throw 'invalid fixture ID'}
$repo=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).ProviderPath
$stageRoot=Join-Path $repo "artifacts/pilot6/file-fixtures/$Id"
$marker=Join-Path $stageRoot 'qa.marker'
if(!(Test-Path -LiteralPath $marker) -or [IO.File]::ReadAllText($marker) -cne $Id){throw 'Missing exact fixture ownership marker'}
$scope="FolderLens-Pilot4-QA-$Id"
function CheckedExisting([string]$Path){
    if(!(Test-Path -LiteralPath $Path)){return $null}
    $actual=(Resolve-Path -LiteralPath $Path).ProviderPath
    if($actual -ne [IO.Path]::GetFullPath($Path) -or
        ((Get-Item -Force -LiteralPath $actual).Attributes -band [IO.FileAttributes]::ReparsePoint)){
        throw "Refusing cleanup for changed location: $Path"
    }
    return $actual
}
foreach($entry in @(
    @{Folder=(Join-Path ([IO.Path]::GetTempPath()) $scope); Children=@('source','same-destination')},
    @{Folder=(Join-Path 'H:\' $scope); Children=@('cross-destination')}
)){
    $folder=CheckedExisting $entry.Folder
    if(!$folder){continue}
    foreach($child in $entry.Children){
        $d=CheckedExisting (Join-Path $folder $child)
        if(!$d){continue}
        foreach($case in ('same','cross','recycle')){
            $file=CheckedExisting (Join-Path $d "P4-QA-$Id-$case.txt")
            if($file){[IO.File]::Delete($file)}
        }
        [IO.Directory]::Delete($d)
    }
    [IO.Directory]::Delete($folder)
}
# The host root and WebView profile belong to this exact GUID and are never
# reused; no data or folders related to the actual Windows Recycle Bin are read.
$profile=Join-Path $env:LOCALAPPDATA "FolderLens-Desktop-Pilot6-P2-02/test-profiles/$Id"
foreach($target in ($profile,$stageRoot)){
    $actual=CheckedExisting $target
    if(!$actual){continue}
    if((Split-Path -Leaf $actual) -cne $Id){throw 'Unexpected owned cleanup leaf'}
    for($retry=0; $retry -lt 24; $retry++){
        try{Remove-Item -LiteralPath $actual -Recurse -Force -ErrorAction Stop;break}
        catch{if($retry -eq 23){throw};Start-Sleep -Milliseconds 650}
    }
}
Write-Output "Live directories and isolated profile cleaned for $Id. Windows Recycle Bin not enumerated or emptied."
