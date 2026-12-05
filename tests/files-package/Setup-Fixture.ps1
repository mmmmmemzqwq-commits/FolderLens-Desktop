#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Id,[Parameter(Mandatory)][string]$Distribution,[switch]$NativeOnly)
$ErrorActionPreference='Stop'
if($Id -cnotmatch '^[a-f0-9]{32}$'){throw 'invalid fixture ID'}
$repo=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).ProviderPath
$distro=(Resolve-Path -LiteralPath $Distribution).ProviderPath
$needed=@('FolderLens.dll','Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','WebView2Loader.dll')
if(!$NativeOnly){$needed+='wwwroot'}
foreach($file in $needed) {
    if(!(Test-Path -LiteralPath (Join-Path $distro $file))){throw "Distribution missing $file"}
}
if((Get-Item -LiteralPath (Join-Path $distro 'FolderLens.dll')).VersionInfo.ProductVersion -ne '4.2.7-preview.6.desktop.6'){
    throw 'The fixture requires the FolderLens Desktop Pilot6 product DLL.'
}
$stageRoot=Join-Path $repo "artifacts/pilot6/file-fixtures/$Id"
$scope="FolderLens-Pilot4-QA-$Id"
$temp=[IO.Path]::GetFullPath([IO.Path]::GetTempPath())
if([IO.Path]::GetPathRoot($temp) -ne 'C:\'){throw 'The C: test needs its temp folder on C:'}
foreach($drive in ('C:\','H:\')) {
    $d=[IO.DriveInfo]::new($drive)
    if(!$d.IsReady -or $d.DriveType -ne [IO.DriveType]::Fixed -or $d.DriveFormat -ne 'NTFS'){throw "Expected real NTFS $drive"}
}
$c=Join-Path $temp $scope
$h=Join-Path 'H:\' $scope
$stage=Join-Path $stageRoot 'host'
foreach($owned in ($stageRoot,$c,$h)){if(Test-Path -LiteralPath $owned){throw 'Fixture ID already used'}}
New-Item -ItemType Directory -Path $stage -ErrorAction Stop | Out-Null
$src=Join-Path $c 'source'
$same=Join-Path $c 'same-destination'
$cross=Join-Path $h 'cross-destination'
New-Item -ItemType Directory -Path $src,$same,$cross -ErrorAction Stop | Out-Null
[IO.File]::WriteAllText((Join-Path $stageRoot 'qa.marker'),$Id)
$files=[ordered]@{}
foreach($case in ('same','cross','recycle')) {
    $file=Join-Path $src "P4-QA-$Id-$case.txt"
    $buffer=[Text.Encoding]::UTF8.GetBytes("FolderLens Pilot4 QA — $Id — $case")
    $exclusive=[IO.File]::Open($file,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try{ $exclusive.Write($buffer) } finally {$exclusive.Dispose()}
    $files[$case]=$file
}
$meta=[ordered]@{id=$Id;stageRoot=$stageRoot;stage=$stage;c=$c;h=$h;source=$src;same=$same;cross=$cross;files=$files}
if(Test-Path -LiteralPath (Join-Path $distro 'runtimes')){Copy-Item -LiteralPath (Join-Path $distro 'runtimes') -Destination $stage -Recurse}
$meta | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $stageRoot 'fixture.json') -Encoding utf8
$project=Join-Path $repo 'tests/Pilot4FixtureHost/Pilot4FixtureHost.csproj'
dotnet build $project -r win-x64 -c Release --source (Join-Path $repo 'vendor/feed') -p:NuGetAudit=false -p:DebugSymbols=false -p:DebugType=none --nologo
if($LASTEXITCODE){throw 'QA fixture host build failed'}
$bin=Join-Path $repo 'tests/Pilot4FixtureHost/bin/Release/net10.0-windows/win-x64'
foreach($suffix in ('exe','dll','deps.json','runtimeconfig.json')){
    Copy-Item -LiteralPath (Join-Path $bin "FolderLens.Pilot4Fixture.$suffix") -Destination $stage
}
foreach($file in $needed){Copy-Item -LiteralPath (Join-Path $distro $file) -Destination $stage -Recurse}
Write-Output $stage
