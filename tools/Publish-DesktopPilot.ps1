#requires -Version 7.0
[CmdletBinding()]
param(
    [switch]$NoArchive,
    [switch]$SkipWebBuild,
    [switch]$IncludeSamples,
    [switch]$FrameworkDependent,
    [string]$RuntimePackSource,
    [string]$UpdateManifestUrl,
    [string]$ReleasePageUrl
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if ($FrameworkDependent -and $RuntimePackSource) { throw '-RuntimePackSource is only for SDK self-contained publishing.' }
if ([bool]$UpdateManifestUrl -ne [bool]$ReleasePageUrl) { throw 'Specify both official update URLs or neither.' }
if ($UpdateManifestUrl) {
    foreach ($url in $UpdateManifestUrl, $ReleasePageUrl) {
        $uri = $null
        # Build properties accept a plain URL only, not shell/MSBuild separators or expressions.
        if ($url.Length -gt 2048 -or $url -cnotmatch '^https://[A-Za-z0-9.\-]+(/[A-Za-z0-9._~/-]*)?$' -or
            ![Uri]::TryCreate($url, [UriKind]::Absolute, [ref]$uri) -or $uri.HostNameType -ne [UriHostNameType]::Dns -or
            $uri.IsLoopback -or !$uri.IdnHost.Contains('.') -or $uri.IdnHost -match '(\.$|\.(localhost|local|example|invalid|test)$)') {
            throw 'The official update URLs must be plain HTTPS URLs for a non-local DNS host.'
        }
    }
}

$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$web = Join-Path $repo 'web'
$feed = Join-Path $repo 'vendor/feed'
$wv = '1.0.3537.50'
$package = Join-Path $feed "microsoft.web.webview2.$wv.nupkg"
if ((Get-FileHash -LiteralPath $package).Hash -ne '5EA526BBD728ADDA0DA4D31219267E96460494A427E4894C4E09D9F320F4B9AA') { throw 'Pinned WebView2 SDK hash mismatch.' }
if (!$SkipWebBuild) {
    if (!(Test-Path -LiteralPath (Join-Path $web 'node_modules/.bin/vite.cmd'))) {
        & npm.cmd --prefix $web ci --no-audit --no-fund
        if ($LASTEXITCODE) { throw 'npm ci failed' }
    }
    & npm.cmd --prefix $web run build:desktop
    if ($LASTEXITCODE) { throw 'Desktop UI build failed' }
}
$dist = Join-Path $web 'dist-desktop'
if (!(Test-Path -LiteralPath (Join-Path $dist 'desktop.html'))) { throw 'Build the production desktop entry first.' }

$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$installed = Split-Path -Parent $dotnet
$sdk = (& $dotnet --version).Trim()
if ($LASTEXITCODE -or $sdk -notmatch '^10\.0\.\d+$') { throw 'A Windows x64 .NET 10 SDK is required to publish.' }
$knownVersions = Join-Path $installed "sdk/$sdk/Microsoft.NETCoreSdk.BundledVersions.props"
[xml]$versions = Get-Content -LiteralPath $knownVersions -Raw
$desktopVersion = @($versions.Project.ItemGroup.KnownFrameworkReference | Where-Object { $_.Include -eq 'Microsoft.WindowsDesktop.App' -and $_.TargetFramework -eq 'net10.0' })[0]
$version = $desktopVersion.LatestRuntimeFrameworkVersion
$refVersion = $desktopVersion.TargetingPackVersion
if ($version -notmatch '^10\.0\.\d+$' -or $version -ne $refVersion) { throw 'The SDK must select matching .NET 10 Desktop runtime and targeting packs.' }

# SDK self-contained when packs can be resolved from an explicitly chosen source or an existing cache.
# Otherwise bundle the matching, already-installed runtime and restrict resolution to this app's copy.
$layout = 'app-local'
$modeName = 'self-contained'
if ($FrameworkDependent) {
    $layout = $modeName = 'framework-dependent'
} elseif ($RuntimePackSource) {
    $layout = 'sdk-self-contained'
} else {
    $cacheLine = & $dotnet nuget locals global-packages --list | Select-Object -Last 1
    if (!$LASTEXITCODE -and $cacheLine -match '^[^:]+:\s*(.+)$') {
        $runtimeCache = $Matches[1].Trim()
        $corePack = Join-Path $runtimeCache "microsoft.netcore.app.runtime.win-x64/$version/data/RuntimeList.xml"
        $desktopPack = Join-Path $runtimeCache "microsoft.windowsdesktop.app.runtime.win-x64/$version/data/RuntimeList.xml"
        if ((Test-Path -LiteralPath $corePack -PathType Leaf) -and (Test-Path -LiteralPath $desktopPack -PathType Leaf)) {
            $layout = 'sdk-self-contained'
        }
    }
}

# Keep packages distinct by mode and include a fresh identity, even for repeated same-second builds.
$release = [IO.Directory]::CreateDirectory((Join-Path $repo 'release')).FullName
$tag = "FolderLens-Desktop-Pilot6-P2-02-win-x64-Phase6C-$modeName"
if ($IncludeSamples) { $tag += '-with-samples' }
$out = Join-Path $release ($tag + '-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
[void](New-Item -ItemType Directory -Path $out -ErrorAction Stop)
# Apphost search options are baked into intermediate binaries; never share those between modes.
$build = Join-Path $repo "artifacts/publish-build/$layout"
$pub = @(
    'publish', (Join-Path $repo 'src/FolderLens/FolderLens.csproj'), '-c', 'Release', '-r', 'win-x64',
    '--nologo', '--artifacts-path', $build, '--source', $feed, '-p:NuGetAudit=false', '-p:UseAppHost=true',
    '-p:UseWPF=false', '-p:PublishTrimmed=false', '-p:SatelliteResourceLanguages=zh-Hans',
    '-p:DebugSymbols=false', '-p:DebugType=none', '-o', $out
)
# Explicit empty globals prevent a developer's ambient MSBuild properties from shipping a feed.
$pub += @("-p:FolderLensUpdateManifestUrl=$UpdateManifestUrl", "-p:FolderLensReleasePageUrl=$ReleasePageUrl")
switch ($layout) {
    'framework-dependent' { $pub += @('--no-self-contained', '-p:AppHostDotNetSearch=Global') }
    'app-local' { $pub += @('--no-self-contained', '-p:AppHostDotNetSearch=AppRelative', '-p:AppHostRelativeDotNet=runtime') }
    'sdk-self-contained' {
        $pub += @('--self-contained', 'true', "-p:RuntimeFrameworkVersion=$version")
        if ($RuntimePackSource) { $pub += @('--source', $RuntimePackSource) }
    }
}
& $dotnet @pub
if ($LASTEXITCODE) { throw "dotnet publish failed ($layout). For SDK self-contained restore, supply an available official runtime pack source." }

function Remove-UnusedWindowsBaseFacade([string]$directory, [string]$manifestName) {
    # .NET Core also ships a legacy WindowsBase type-forwarder, distinct from WPF's
    # implementation. No FolderLens, WinForms, Core or WebView2 assembly references it.
    $facade = Join-Path $directory 'WindowsBase.dll'
    if (!(Test-Path -LiteralPath $facade -PathType Leaf)) { return }
    $path = Join-Path $directory $manifestName
    $manifest = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
    foreach ($target in $manifest.targets.Values) {
        foreach ($library in $target.Values) {
            $entries = $library['runtime']
            if ($entries) {
                foreach ($entry in @($entries.Keys)) {
                    if ([IO.Path]::GetFileName($entry) -eq 'WindowsBase.dll') { $entries.Remove($entry) }
                }
            }
        }
    }
    $manifest | ConvertTo-Json -Depth 60 | Set-Content -LiteralPath $path -Encoding utf8
    [IO.File]::Delete($facade)
}

function Copy-AppLocalWinFormsRuntime {
    $ref = Join-Path $installed "packs/Microsoft.WindowsDesktop.App.Ref/$refVersion/data/FrameworkList.xml"
    $coreSource = Join-Path $installed "shared/Microsoft.NETCore.App/$version"
    $desktopSource = Join-Path $installed "shared/Microsoft.WindowsDesktop.App/$version"
    $fxrSource = Join-Path $installed "host/fxr/$version/hostfxr.dll"
    foreach ($file in $ref, $fxrSource, (Join-Path $coreSource 'coreclr.dll'), (Join-Path $desktopSource 'System.Windows.Forms.dll')) {
        if (!(Test-Path -LiteralPath $file -PathType Leaf)) {
            throw "The offline package needs the SDK-matched x64 Windows Desktop runtime ($version). Missing: $file. Use -RuntimePackSource for an SDK self-contained restore instead."
        }
    }

    $privateRoot = Join-Path $out 'runtime'
    $fxrDest = [IO.Directory]::CreateDirectory((Join-Path $privateRoot "host/fxr/$version")).FullName
    [IO.File]::Copy($fxrSource, (Join-Path $fxrDest 'hostfxr.dll'))
    $shared = [IO.Directory]::CreateDirectory((Join-Path $privateRoot 'shared')).FullName
    $coreDest = [IO.Directory]::CreateDirectory((Join-Path $shared "Microsoft.NETCore.App/$version")).FullName
    foreach ($file in Get-ChildItem -LiteralPath $coreSource -File -Force) {
        [IO.File]::Copy($file.FullName, (Join-Path $coreDest $file.Name))
    }
    Remove-UnusedWindowsBaseFacade $coreDest Microsoft.NETCore.App.deps.json
    $desktopDest = [IO.Directory]::CreateDirectory((Join-Path $shared "Microsoft.WindowsDesktop.App/$version")).FullName

    # Use the matching Microsoft profile, not a guess based on filenames.
    [xml]$profiles = Get-Content -LiteralPath $ref -Raw
    $managed = @{}
    foreach ($entry in $profiles.FileList.File | Where-Object { $_.Type -eq 'Managed' }) {
        $managed[$entry.AssemblyName] = @($entry.Profile -split ';')
    }
    $depsName = 'Microsoft.WindowsDesktop.App.deps.json'
    $deps = Get-Content -LiteralPath (Join-Path $desktopSource $depsName) -Raw | ConvertFrom-Json -AsHashtable
    # Runtime-only files absent from the reference list. The EventLog message resource
    # is shared; the named native shims, WPF themes and WPF/WinForms interop are not.
    $wpfImplementationOnly = @(
        'D3DCompiler_47_cor3','DirectWriteForwarder','PenImc_cor3','PresentationNative_cor3',
        'vcruntime140_cor3','wpfgfx_cor3','WindowsFormsIntegration','PresentationFramework.Fluent',
        'PresentationFramework-SystemCore','PresentationFramework-SystemData','PresentationFramework-SystemDrawing',
        'PresentationFramework-SystemXml','PresentationFramework-SystemXmlLinq'
    )
    $copied = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($target in $deps.targets.Values) {
        foreach ($library in $target.Values) {
            foreach ($section in 'runtime','native','resources') {
                $assets = $library[$section]
                if (!$assets) { continue }
                foreach ($asset in @($assets.Keys)) {
                    $baseName = [IO.Path]::GetFileName($asset) -replace '(\.resources)?\.dll$', ''
                    $include = if ($baseName -eq 'System.Diagnostics.EventLog.Messages') { $true }
                    elseif ($wpfImplementationOnly -contains $baseName) { $false }
                    elseif ($managed.ContainsKey($baseName)) { $managed[$baseName] -contains 'WindowsForms' }
                    else { throw "Unclassified SDK Desktop runtime asset: $asset" }
                    if (!$include -or ($section -eq 'resources' -and $assets[$asset].locale -ne 'zh-Hans')) {
                        $assets.Remove($asset)
                        continue
                    }
                    if ($copied.Add($asset)) {
                        $dst = Join-Path $desktopDest $asset
                        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dst))
                        [IO.File]::Copy((Join-Path $desktopSource $asset), $dst)
                    }
                }
                if (!$assets.Count) { $library.Remove($section) }
            }
        }
    }
    $deps | ConvertTo-Json -Depth 60 | Set-Content -LiteralPath (Join-Path $desktopDest $depsName) -Encoding utf8
    foreach ($name in 'Microsoft.WindowsDesktop.App.runtimeconfig.json', '.version') {
        [IO.File]::Copy((Join-Path $desktopSource $name), (Join-Path $desktopDest $name))
    }
}

if ($layout -eq 'app-local') { Copy-AppLocalWinFormsRuntime }
if ($layout -eq 'sdk-self-contained') { Remove-UnusedWindowsBaseFacade $out FolderLens.deps.json }
Get-ChildItem -LiteralPath $out -File -Recurse -Force | Where-Object { $_.Extension -in '.xml', '.pdb' } | ForEach-Object { [IO.File]::Delete($_.FullName) }

$assets = [IO.Directory]::CreateDirectory((Join-Path $out 'wwwroot/assets')).FullName
Copy-Item -LiteralPath (Join-Path $dist 'desktop.html') -Destination (Join-Path $out 'wwwroot/desktop.html')
Get-ChildItem -LiteralPath (Join-Path $dist 'assets') -File | Where-Object { $_.Extension -in '.js','.css','.woff2','.svg' } | Copy-Item -Destination $assets

$notices = [IO.Directory]::CreateDirectory((Join-Path $out 'licenses')).FullName
if (!$FrameworkDependent) {
    foreach ($name in 'LICENSE.txt','ThirdPartyNotices.txt') {
        [IO.File]::Copy((Join-Path $installed $name), (Join-Path $notices "dotnet-$name"))
    }
}
$pkg = [IO.Compression.ZipFile]::OpenRead($package)
try {
    foreach ($name in 'LICENSE.txt','NOTICE.txt') {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($pkg.GetEntry($name), (Join-Path $notices "WebView2-$name"))
    }
} finally { $pkg.Dispose() }
$production = & npm.cmd --prefix $web ls --package-lock-only --omit=dev --all --parseable
if ($LASTEXITCODE) { throw 'Could not identify installed UI dependencies' }
foreach ($p in $production | Select-Object -Skip 1) {
    $notice = Get-ChildItem -LiteralPath $p -File | Where-Object { $_.Name -match '^(LICENSE|LICENCE|COPYING|NOTICE)(\.|$)' }
    foreach ($n in $notice) { Copy-Item -LiteralPath $n.FullName -Destination (Join-Path $notices ((Split-Path -Leaf $p) + '-' + $n.Name)) }
}
Copy-Item -LiteralPath (Join-Path $repo 'docs/Pilot6-Phase6C-试用说明.txt') -Destination (Join-Path $out '先读我.txt')
if ($IncludeSamples) {
    $examples = [IO.Directory]::CreateDirectory((Join-Path $out '试用样本')).FullName
    foreach ($name in '演示范围/安装包样本.dat','演示范围/B/原始-7MiB.dat','演示范围/A/内层/原始-3MiB.dat','扫描后再复制/增量-2MiB.dat') {
        $target = Join-Path $examples $name
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        [IO.File]::Copy((Join-Path $repo ('examples/两次扫描对比/' + $name)), $target)
    }
    Copy-Item -LiteralPath (Join-Path $repo 'docs/Pilot1-样本.txt') -Destination (Join-Path $examples '如何复验.txt')
}
$runtimeText = if ($FrameworkDependent) { '.NET Desktop Runtime 10 x64 required' } else { ".NET $version" }
$publishedVersion = (Get-Item -LiteralPath (Join-Path $out 'FolderLens.exe')).VersionInfo
Set-Content -LiteralPath (Join-Path $out 'folderlens-build.txt') -Encoding utf8 -Value "FolderLens $($publishedVersion.FileVersion) / $($publishedVersion.ProductVersion) / win-x64 / $layout / $runtimeText / WebView2 SDK $wv"

$result = & (Join-Path $repo 'tests/Invoke-Pilot6PackageTests.ps1') -Directory $out -FrameworkDependent:$FrameworkDependent -IncludeSamples:$IncludeSamples
Write-Host "Unpacked: $($result.unpackedBytes) bytes ($layout)"
if (!$NoArchive) {
    [IO.Compression.ZipFile]::CreateFromDirectory($out, ($out + '.zip'), [IO.Compression.CompressionLevel]::Optimal, $true)
    Write-Host "ZIP: $out.zip"
}
Write-Output $out
