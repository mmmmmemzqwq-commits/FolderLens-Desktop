#requires -Version 7.0
[CmdletBinding()]param([Parameter(Mandatory)][string]$Id,[Parameter(Mandatory)][string]$Distribution)
$ErrorActionPreference='Stop'
if($Id -cnotmatch '^[a-f0-9]{32}$'){throw 'invalid fixture ID'}
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../..')).ProviderPath
$app=(Resolve-Path -LiteralPath $Distribution).ProviderPath
if((Get-Item -LiteralPath (Join-Path $app 'FolderLens.exe')).VersionInfo.ProductVersion -ne '4.2.7-preview.6.desktop.6'){throw 'Wrong release'}
$root=Join-Path $repo ('artifacts/pilot6/module-fixtures/'+$Id)
if(Test-Path -LiteralPath $root){throw 'ID already used'}
[void][IO.Directory]::CreateDirectory($root)
[IO.File]::WriteAllText((Join-Path $root 'qa.marker'),$Id)
$src=[IO.Directory]::CreateDirectory((Join-Path $root 'Fixture Local')).FullName
foreach($entry in @(
    @('Temp/child/nested/可还原.tmp',923,9),
    @('Temp/可删除.tmp',1209,8),
    @('Temp/刚写入.tmp',50,1),
    @('Temp/四天日志.log',60,4),
    @('Temp/说明.txt',70,12),
    @('Temp/ignored/忽略.txt',90,10),
    @('CrashDumps/样本崩溃.dmp',241,8),
    @('Google/Chrome/User Data/Default/Cache/Cache_Data/f_000002',311,9),
    @('Google/Chrome/User Data/Default/History',333,10)
)){
    $p=Join-Path $src $entry[0]
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $p))
    [IO.File]::WriteAllBytes($p, [byte[]]::new([int]$entry[1]))
    [IO.File]::SetLastWriteTimeUtc($p,[DateTime]::UtcNow.AddDays(-[int]$entry[2]))
}
$windows=[IO.Directory]::CreateDirectory((Join-Path $root 'Fixture Windows')).FullName
foreach($entry in @(
    @('SoftwareDistribution/Download/fixture.update',503),
    @('ServiceProfiles/NetworkService/AppData/Local/Microsoft/Windows/DeliveryOptimization/Cache/fixture.delivery',291)
)){
    $p=Join-Path $windows $entry[0]
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $p))
    [IO.File]::WriteAllBytes($p, [byte[]]::new([int]$entry[1]))
}
$project=Join-Path $repo 'tests/Pilot3FixtureHost/Pilot3FixtureHost.csproj'
dotnet build $project -r win-x64 -c Release --source (Join-Path $repo 'vendor/feed') -p:NuGetAudit=false -p:DebugSymbols=false -p:DebugType=none --nologo
if($LASTEXITCODE){throw 'QA host build failed'}
$bin=Join-Path $repo 'tests/Pilot3FixtureHost/bin/Release/net10.0-windows/win-x64'
$stage=[IO.Directory]::CreateDirectory((Join-Path $root 'host')).FullName
foreach($n in 'FolderLens.Pilot3Fixture.exe','FolderLens.Pilot3Fixture.dll','FolderLens.Pilot3Fixture.deps.json','FolderLens.Pilot3Fixture.runtimeconfig.json'){Copy-Item -LiteralPath (Join-Path $bin $n) -Destination $stage}
foreach($n in 'FolderLens.dll','Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','WebView2Loader.dll','wwwroot'){Copy-Item -LiteralPath (Join-Path $app $n) -Destination $stage -Recurse}
if(Test-Path -LiteralPath (Join-Path $app 'runtimes')){Copy-Item -LiteralPath (Join-Path $app 'runtimes') -Destination $stage -Recurse}
Write-Output $stage
