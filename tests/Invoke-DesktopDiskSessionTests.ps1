[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'DesktopDiskSessionAcceptance/DesktopDiskSessionAcceptance.csproj'
$workspace = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$fixtures = Join-Path $workspace 'artifacts'
& dotnet run --project $project --configuration Release -- $fixtures
if ($LASTEXITCODE) { throw "Desktop disk session acceptance failed ($LASTEXITCODE)." }
