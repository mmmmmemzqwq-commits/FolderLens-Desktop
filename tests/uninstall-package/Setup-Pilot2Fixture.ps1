#requires -Version 7.0
[CmdletBinding()]param([Parameter(Mandatory)][string]$Id,[Parameter(Mandatory)][string]$Distribution)
$ErrorActionPreference='Stop'
if($Id -cnotmatch '^[0-9a-f]{32}$'){throw 'Test ID must be an N-format GUID'}
$repo=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).ProviderPath
$distribution=(Resolve-Path -LiteralPath $Distribution).ProviderPath
if((Get-Item -LiteralPath (Join-Path $distribution 'FolderLens.exe')).VersionInfo.ProductVersion -ne '4.2.7-preview.6.desktop.6'){throw 'Select a Pilot 6 distribution'}
$root=Join-Path $repo "artifacts/pilot6/ui-fixtures/$Id"
if(Test-Path -LiteralPath $root){throw 'Use a fresh fixture identifier'}
[void][IO.Directory]::CreateDirectory($root)
[IO.File]::WriteAllText((Join-Path $root 'folderlens-qa.marker'),$Id)
$csc=Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$src=Join-Path $PSScriptRoot 'FixtureRecorder.cs'
$dirs=@(@('TencentDocs','Uninstall TencentDocs.exe','DOCS','standard'),@('CloudMusic','UnInstall.exe','MUSIC','standard'),@('LeiGod_Acc','Uninstall.exe','ADMIN','admin'),@('LeiGod_Acc','LeiGod.exe','MAIN','standard'),@('CheckedAdmin','Uninstall.exe','ADMIN','admin'))
foreach($s in $dirs){
    $part=[IO.Directory]::CreateDirectory((Join-Path $root "自选 安装位置/$($s[0])")).FullName
    $target=Join-Path $part $s[1];$manifest=Join-Path $PSScriptRoot "fixture-$($s[3]).manifest"
    # Framework csc's x64 managed PE has no native entry point. x86 supplies the normal
    # CLR bootstrap and remains a faithful Win32 executable sample on the x64 test host.
    & $csc /nologo /target:winexe /platform:x86 /optimize+ /codepage:65001 "/define:$($s[2])" "/win32manifest:$manifest" "/out:$target" $src
    if($LASTEXITCODE){throw 'Could not build inert sample PE'}
}
[void][IO.Directory]::CreateDirectory((Join-Path $root '自选 安装位置/Cloud Gaming'))
$out=Join-Path $repo 'tests/Pilot2FixtureHost/bin/Release/net10.0-windows/win-x64'
& dotnet build (Join-Path $repo 'tests/Pilot2FixtureHost/Pilot2FixtureHost.csproj') -c Release -r win-x64 --source (Join-Path $repo 'vendor/feed') -p:NuGetAudit=false -p:DebugSymbols=false -p:DebugType=none --nologo
if($LASTEXITCODE){throw 'Fixture host build failed'}
$stage=[IO.Directory]::CreateDirectory((Join-Path $root 'host')).FullName
foreach($f in 'FolderLens.Pilot2Fixture.exe','FolderLens.Pilot2Fixture.dll','FolderLens.Pilot2Fixture.deps.json','FolderLens.Pilot2Fixture.runtimeconfig.json'){Copy-Item -LiteralPath (Join-Path $out $f) -Destination $stage}
foreach($f in 'FolderLens.dll','Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','WebView2Loader.dll','wwwroot'){
    Copy-Item -LiteralPath (Join-Path $distribution $f) -Destination $stage -Recurse
}
if(Test-Path -LiteralPath (Join-Path $distribution 'runtimes')){Copy-Item -LiteralPath (Join-Path $distribution 'runtimes') -Destination $stage -Recurse}
if((Get-FileHash (Join-Path $stage 'FolderLens.dll')).Hash -ne (Get-FileHash (Join-Path $distribution 'FolderLens.dll')).Hash){throw 'Fixture host must load the actual shipped assembly'}
Write-Output $stage
