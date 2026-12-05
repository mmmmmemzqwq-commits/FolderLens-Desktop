#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Directory,
    [switch]$FrameworkDependent,
    [switch]$IncludeSamples,
    [string]$Archive
)
$ErrorActionPreference = 'Stop'
$directory = (Resolve-Path -LiteralPath $Directory).ProviderPath
$files = @(Get-ChildItem -LiteralPath $directory -File -Force -Recurse)
$members = @{}
foreach ($file in $files) {
    $name = [IO.Path]::GetRelativePath($directory, $file.FullName).Replace('\', '/')
    $members.Add($name, $file.Length)
}
$withSamples = @($members.Keys | Where-Object { $_ -like '试用样本/*' })
if (!$IncludeSamples -and $withSamples.Count) { throw 'Default package must not contain trial samples.' }
if ($IncludeSamples) {
    foreach ($example in '演示范围/安装包样本.dat','演示范围/B/原始-7MiB.dat','演示范围/A/内层/原始-3MiB.dat','扫描后再复制/增量-2MiB.dat','如何复验.txt') {
        if (!$members.ContainsKey("试用样本/$example")) { throw "Missing sample: $example" }
    }
}
foreach ($need in 'FolderLens.exe','FolderLens.dll','FolderLens.deps.json','FolderLens.runtimeconfig.json','Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','wwwroot/desktop.html','先读我.txt','licenses/WebView2-LICENSE.txt','licenses/WebView2-NOTICE.txt','folderlens-build.txt') {
    if (!$members.ContainsKey($need)) { throw "Missing package file: $need" }
}
foreach ($binary in 'FolderLens.exe','FolderLens.dll') {
    $identity = (Get-Item -LiteralPath (Join-Path $directory $binary)).VersionInfo
    if ($identity.FileVersion -ne '4.2.7.6' -or $identity.ProductVersion -ne '4.2.7-preview.6.desktop.6') { throw "Wrong P2-02 version in $binary." }
}
if (!($members.ContainsKey('WebView2Loader.dll') -or $members.ContainsKey('runtimes/win-x64/native/WebView2Loader.dll'))) { throw 'x64 WebView2 native loader is missing.' }
if (!@($members.Keys | Where-Object { $_ -like 'wwwroot/assets/*.js' }).Count) { throw 'Production desktop JavaScript is missing.' }
$forbidden = @($members.Keys | Where-Object {
    $_ -match '\.(xml|pdb)$|(^|/)(node_modules|obj|vendor)/' -or
    [IO.Path]::GetFileName($_) -match '^(Presentation(Core|Framework|Native|UI)|Microsoft\.Web\.WebView2\.Wpf\.|WindowsBase\.|WindowsFormsIntegration\.|System\.Xaml\.|wpfgfx_cor3\.|PenImc_cor3\.|D3DCompiler_47_cor3\.|DirectWriteForwarder\.)'
})
if ($forbidden.Count) { throw ('Unexpected package files: ' + ($forbidden -join ', ')) }
$options = (Get-Content -LiteralPath (Join-Path $directory 'FolderLens.runtimeconfig.json') -Raw | ConvertFrom-Json).runtimeOptions
# .NET 10 AppHost HostWriter embeds <search flags>\0<relative path>\0; AppRelative=2.
# Detect reuse of an app-local intermediate when publishing the installed-runtime mode.
$exeBytes = [IO.File]::ReadAllBytes((Join-Path $directory 'FolderLens.exe'))
$relativeHostMarker = [string][char]2 + [char]0 + 'runtime' + [char]0
$hasRelativeHost = [Text.Encoding]::Latin1.GetString($exeBytes).Contains($relativeHostMarker, [StringComparison]::Ordinal)
if (($FrameworkDependent -or $options.includedFrameworks) -and $hasRelativeHost) { throw 'Apphost incorrectly searches in the private runtime folder for this deployment mode.' }
if (!$FrameworkDependent -and !$options.includedFrameworks -and !$hasRelativeHost) { throw 'App-local apphost must resolve its packaged runtime relative to the EXE.' }
$runtimeNames = @('coreclr.dll','hostfxr.dll','hostpolicy.dll','System.Private.CoreLib.dll','System.Windows.Forms.dll','System.Windows.Forms.Primitives.dll','System.Drawing.Common.dll','System.Security.Cryptography.ProtectedData.dll')
$bytes = ($files | Measure-Object Length -Sum).Sum
$layout = 'framework-dependent'
if ($FrameworkDependent) {
    if (!(@($options.frameworks.name) -contains 'Microsoft.WindowsDesktop.App') -or $options.includedFrameworks) { throw 'Framework-dependent package must declare the installed Windows Desktop framework.' }
    foreach ($name in $runtimeNames) {
        if (@($members.Keys | Where-Object { [IO.Path]::GetFileName($_) -eq $name }).Count) { throw "Framework-dependent package unexpectedly carries $name" }
    }
} else {
    if (@($options.includedFrameworks.name) -contains 'Microsoft.WindowsDesktop.App') {
        $layout = 'sdk-self-contained'
        foreach ($name in $runtimeNames) {
            if (!$members.ContainsKey($name)) { throw "SDK self-contained package is missing $name" }
        }
    } elseif (@($options.frameworks.name) -contains 'Microsoft.WindowsDesktop.App') {
        $layout = 'app-local'
        $fxr = @($members.Keys | Where-Object { $_ -match '^runtime/host/fxr/(10\.0\.\d+)/hostfxr\.dll$' })
        if ($fxr.Count -ne 1) { throw 'Expected exactly one bundled .NET 10 hostfxr.' }
        if ($fxr[0] -notmatch '^runtime/host/fxr/(10\.0\.\d+)/hostfxr\.dll$') { throw 'Cannot detect the app-local runtime version' }
        $version = $Matches[1]
        $core = "runtime/shared/Microsoft.NETCore.App/$version"
        $desktop = "runtime/shared/Microsoft.WindowsDesktop.App/$version"
        foreach ($name in $runtimeNames | Where-Object { $_ -ne 'hostfxr.dll' }) {
            if (!$members.ContainsKey("$core/$name") -and !$members.ContainsKey("$desktop/$name")) { throw "App-local package is missing $name" }
        }
        foreach ($component in 'Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App') {
            $componentPath = "runtime/shared/$component/$version"
            $depName = "$componentPath/$component.deps.json"
            if (!$members.ContainsKey($depName)) { throw "Missing app-local .NET manifest: $depName" }
            $dependencies = Get-Content -LiteralPath (Join-Path $directory $depName) -Raw | ConvertFrom-Json -AsHashtable
            foreach ($target in $dependencies.targets.Values) {
                foreach ($library in $target.Values) {
                    foreach ($section in 'runtime', 'native', 'resources') {
                        if (!$library[$section]) { continue }
                        foreach ($asset in $library[$section].Keys) {
                            if (!$members.ContainsKey("$componentPath/$asset")) { throw "Bundled manifest references a missing file: $componentPath/$asset" }
                        }
                    }
                }
            }
        }
    } else { throw 'Default package must include the .NET Desktop Runtime (SDK self-contained or app-local).' }
    foreach ($notice in 'licenses/dotnet-LICENSE.txt','licenses/dotnet-ThirdPartyNotices.txt') {
        if (!$members.ContainsKey($notice)) { throw "Missing .NET redistributable notice: $notice" }
    }
    if (!$IncludeSamples -and $bytes -gt 120000000) { throw "Default unpacked size exceeds 120,000,000 bytes: $bytes" }
}
$archiveBytes = $null
if ($Archive) {
    $archive = (Resolve-Path -LiteralPath $Archive).ProviderPath
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    $rootName = Split-Path -Leaf $directory
    try {
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $zip.Entries) {
            if (!$entry.FullName.StartsWith("$rootName/", [StringComparison]::Ordinal)) { throw "Unexpected ZIP root: $($entry.FullName)" }
            if ($entry.FullName.EndsWith('/')) { continue }
            $rel = $entry.FullName.Substring($rootName.Length + 1)
            if (!$seen.Add($rel) -or !$members.ContainsKey($rel) -or $entry.Length -ne $members[$rel]) { throw "Archive inventory mismatch: $rel" }
            $fromZIP = $entry.Open()
            $onDisk = [IO.File]::OpenRead((Join-Path $directory $rel))
            try {
                if (![Linq.Enumerable]::SequenceEqual[byte]([Security.Cryptography.SHA256]::HashData($fromZIP), [Security.Cryptography.SHA256]::HashData($onDisk))) {
                    throw "Archive payload mismatch: $rel"
                }
            } finally { $fromZIP.Dispose(); $onDisk.Dispose() }
        }
        if ($seen.Count -ne $members.Count) { throw 'Archive inventory has missing files.' }
    } finally { $zip.Dispose() }
    $archiveBytes = (Get-Item -LiteralPath $archive).Length
}
[pscustomobject]@{
    ok = $true
    directory = $directory
    deployment = if ($FrameworkDependent) { 'framework-dependent' } else { 'self-contained' }
    runtimeLayout = $layout
    includesSamples = [bool]$IncludeSamples
    fileCount = $files.Count
    unpackedBytes = [long]$bytes
    archiveBytes = $archiveBytes
}
