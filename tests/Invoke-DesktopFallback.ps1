[CmdletBinding()]param([string]$Exe,[string]$OutputFile)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
if(!$Exe){$Exe=Join-Path $repo 'release/FolderLens-Desktop-Pilot6-P2-02-win-x64-portable/FolderLens.exe'}
$Exe=(Resolve-Path -LiteralPath $Exe).ProviderPath
if((Get-Item -LiteralPath $Exe).VersionInfo.ProductVersion -ne '4.2.7-preview.6.desktop.6'){
  throw 'Select the exact P2-02 executable; older versions may not use this isolated data directory.'
}
$localAppData=[Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
$profiles=[IO.Path]::GetFullPath((Join-Path $localAppData 'FolderLens-Desktop-Pilot6-P2-02/test-profiles'))
$workspace=[IO.Path]::GetFullPath((Join-Path $repo 'artifacts/pilot6/fallback-tests'))
$payload=Split-Path -Parent $Exe

function Assert-NoReparseAncestor([string]$Path) {
  $current=[IO.Path]::GetFullPath($Path)
  while($current) {
    $item=Get-Item -LiteralPath $current -Force -ErrorAction SilentlyContinue
    if($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'A fixture ancestor is a reparse point.'}
    $current=[IO.Path]::GetDirectoryName($current)
  }
}
function Remove-OwnedFixture([string]$Base,[string]$Id) {
  if($Id -cnotmatch '^[a-f0-9]{32}$'){throw 'Invalid fixture identity.'}
  $path=Join-Path $Base $Id
  if(!(Test-Path -LiteralPath $path)){return}
  $path=(Resolve-Path -LiteralPath $path).ProviderPath
  if(![string]::Equals([IO.Path]::GetDirectoryName($path),$Base,[StringComparison]::OrdinalIgnoreCase) -or
     [IO.Path]::GetFileName($path) -cne $Id){throw 'Refusing to delete an unexpected fixture directory.'}
  Assert-NoReparseAncestor $path
  if(Get-ChildItem -LiteralPath $path -Force -Recurse -Attributes ReparsePoint -ErrorAction Stop){
    throw 'Refusing recursive cleanup of a fixture containing a reparse point.'
  }
  Remove-Item -LiteralPath $path -Recurse -Force
}

Assert-NoReparseAncestor $profiles
Assert-NoReparseAncestor $workspace
Assert-NoReparseAncestor $payload
if(Get-ChildItem -LiteralPath $payload -Force -Recurse -Attributes ReparsePoint -ErrorAction Stop){
  throw 'Packaged fixture must contain only regular local files and directories.'
}
$results=@()
foreach($scenario in 'runtime-missing','assets-incomplete','profile-unwritable'){
  $id=[guid]::NewGuid().ToString('N')
  $fixture=Join-Path $workspace $id
  $testProfile=Join-Path $profiles $id
  $proc=$null
  try {
    $null=[IO.Directory]::CreateDirectory($fixture)
    $chosenExe=$Exe
    if($scenario -eq 'assets-incomplete'){
      $clone=[IO.Directory]::CreateDirectory((Join-Path $fixture 'payload')).FullName
      Get-ChildItem -LiteralPath $payload -Force | Copy-Item -Destination $clone -Recurse
      $chosenExe=Join-Path $clone ([IO.Path]::GetFileName($Exe))
      $webroot=(Resolve-Path -LiteralPath (Join-Path $clone 'wwwroot')).ProviderPath
      $html=[IO.File]::ReadAllText((Join-Path $webroot 'desktop.html'))
      if($html -notmatch 'src="\./assets/([a-zA-Z0-9_-]+\.js)"'){throw 'Fixture has no built entry module.'}
      $assets=[IO.Path]::GetFullPath((Join-Path $webroot 'assets'))
      $script=(Resolve-Path -LiteralPath (Join-Path $assets $Matches[1])).ProviderPath
      if([IO.Path]::GetDirectoryName($script) -ne $assets){throw 'Fixture asset is outside the copied package.'}
      Remove-Item -LiteralPath $script
    }
    if($scenario -eq 'profile-unwritable'){
      $null=[IO.Directory]::CreateDirectory($testProfile)
      # A regular file occupies the expected WebView cache directory in this exact GUID profile only.
      $blocker=[IO.File]::Open((Join-Path $testProfile 'webview'),[IO.FileMode]::CreateNew,[IO.FileAccess]::Write)
      $blocker.Dispose()
    }
    $si=[Diagnostics.ProcessStartInfo]::new($chosenExe)
    $si.UseShellExecute=$false
    $si.ArgumentList.Add('--acceptance-profile');$si.ArgumentList.Add($id)
    if($scenario -eq 'runtime-missing'){
      # A missing fixed runtime for this child only; the actual WebView2 remains untouched.
      $si.Environment['WEBVIEW2_BROWSER_EXECUTABLE_FOLDER']=[IO.Directory]::CreateDirectory((Join-Path $fixture 'empty-runtime')).FullName
    }
    $proc=[Diagnostics.Process]::Start($si)
    $state=& (Join-Path $PSScriptRoot 'desktop-package/window.ps1') -OwnerPid $proc.Id -Exe $chosenExe -Action fallback -Match $scenario
    if(!$?){throw "Native fallback check failed: $scenario"}
    if(!$proc.WaitForExit(5000)){throw 'Closing the native recovery UI did not end the app.'}
    $results += [pscustomobject]@{cause=$scenario;window=($state|ConvertFrom-Json)}
  }
  finally {
    if($proc){
      if(!$proc.HasExited){$null=$proc.CloseMainWindow();if(!$proc.WaitForExit(5000)){$proc.Kill();$proc.WaitForExit()}}
      $proc.Dispose()
    }
    Remove-OwnedFixture $profiles $id
    Remove-OwnedFixture $workspace $id
  }
}
$result=[pscustomobject]@{ok=$true;test='Three real startup failures opened accessible native recovery only.';exe=$Exe;dllHash=(Get-FileHash (Join-Path $payload 'FolderLens.dll')).Hash;cases=$results;at=[datetimeoffset]::Now.ToString('o')}
if($OutputFile){$result|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $OutputFile -Encoding utf8}
$result|ConvertTo-Json -Depth 6
