#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$Files,
    [ValidateSet('Auto','None','Pfx','Store','Azure')][string]$Mode='Auto',
    [string]$SignToolPath=$env:FOLDERLENS_SIGNTOOL,
    [string]$PfxPath=$env:FOLDERLENS_SIGN_PFX,
    [securestring]$PfxPassword,
    [string]$CertThumbprint=$env:FOLDERLENS_SIGN_THUMBPRINT,
    [switch]$MachineStore,
    [string]$TrustedSigningDlib=$env:FOLDERLENS_SIGN_AZURE_DLIB,
    [string]$TrustedSigningMetadata=$env:FOLDERLENS_SIGN_AZURE_METADATA,
    [string]$TimestampUrl=$env:FOLDERLENS_SIGN_TIMESTAMP
)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'ReleaseIntegrity.ps1')
if (!$Files.Count -or $Files.Count -gt 3) { throw 'Select one to three release binaries.' }
$paths=[System.Collections.Generic.List[string]]::new()
$seen=[System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($file in $Files) {
    $p=Resolve-FolderLensOrdinaryPath $file $false
    if ([IO.Path]::GetFileName($p) -notmatch '^(FolderLens\.(exe|dll)|FolderLens-Desktop-Pilot6-P2-02[-A-Za-z0-9.]*-Setup\.exe)$' -or !$seen.Add($p)) {
        throw 'Only distinct FolderLens.exe, FolderLens.dll and P2-02 setup artifacts can be signed.'
    }
    $paths.Add($p)
}
if ($Mode -eq 'Auto') {
    $selected=@()
    if ($PfxPath) { $selected+='Pfx' }
    if ($CertThumbprint) { $selected+='Store' }
    if ($TrustedSigningDlib -or $TrustedSigningMetadata) { $selected+='Azure' }
    if ($selected.Count -gt 1) { throw 'Select exactly one signing backend.' }
    $Mode=if ($selected.Count) {$selected[0]} else {'None'}
}
function Get-SignEvidence([string]$Path) {
    $s=Get-AuthenticodeSignature -LiteralPath $Path
    [pscustomobject]@{ File=[IO.Path]::GetFileName($Path); Status=$s.Status.ToString()
        Verified=($s.Status -eq 'Valid' -and $null -ne $s.SignerCertificate -and $null -ne $s.TimeStamperCertificate) }
}
if ($Mode -eq 'None') {
    Write-Warning 'Signing skipped: no signing backend is enabled. Unsigned release binaries do not have publisher trust.'
    $evidence=@($paths | ForEach-Object { Get-SignEvidence $_ })
    return [pscustomobject]@{ Attempted=$false; Signed=@($evidence | Where-Object Verified).Count -eq $paths.Count; Files=$evidence }
}

if (!$TimestampUrl) {
    $TimestampUrl=if ($Mode -eq 'Azure') {'https://timestamp.acs.microsoft.com'} else {'https://timestamp.digicert.com'}
}
$uri=$null
if (![Uri]::TryCreate($TimestampUrl,[UriKind]::Absolute,[ref]$uri) -or $uri.Scheme -ne 'https' -or
    $uri.UserInfo -or $uri.Query -or $uri.Fragment) { throw 'Set an HTTPS RFC 3161 timestamp service without credentials or query text.' }
if (!$SignToolPath) {
    $cmd=Get-Command signtool.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd) { $SignToolPath=$cmd.Source }
    else {
        $kits=[Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFilesX86)
        if ($kits) {
            $sdk=Join-Path $kits 'Windows Kits/10/bin'
            if (Test-Path -LiteralPath $sdk) {
                $SignToolPath=Get-ChildItem -LiteralPath $sdk -Directory | Where-Object { $_.Name -match '^10\.\d+\.\d+\.\d+$' } |
                    Sort-Object { [version]$_.Name } -Descending | ForEach-Object { Join-Path $_.FullName 'x64/signtool.exe' } |
                    Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
            }
        }
    }
}
if (!$SignToolPath) { throw 'SignTool.exe was not found; use the Windows SDK x64 SignTool or specify -SignToolPath.' }
$tool=Resolve-FolderLensOrdinaryPath $SignToolPath $false
$toolSig=Get-AuthenticodeSignature -LiteralPath $tool
if ([IO.Path]::GetFileName($tool) -ine 'signtool.exe' -or $toolSig.Status -ne 'Valid' -or
    $toolSig.SignerCertificate.GetNameInfo('SimpleName',$false) -notmatch '^Microsoft( Corporation| Windows)?$') {
    throw 'A valid Microsoft-signed SignTool.exe is required.'
}

[string[]]$backend=@()
switch ($Mode) {
    Pfx {
        if (!$PfxPath) { throw 'Pfx mode requires a certificate file.' }
        $pfx=Resolve-FolderLensOrdinaryPath $PfxPath $false
        if ([IO.Path]::GetExtension($pfx) -notin @('.pfx','.p12')) { throw 'Use a PFX/PKCS#12 certificate file.' }
        $backend=@('/f',$pfx)
    }
    Store {
        if ($CertThumbprint -notmatch '^[A-Fa-f0-9]{40}$') { throw 'Specify a 40-hex code-signing certificate thumbprint.' }
        $backend=@('/s','My','/sha1',$CertThumbprint)
        if ($MachineStore) { $backend+='/sm' }
    }
    Azure {
        if (!$TrustedSigningDlib -or !$TrustedSigningMetadata) { throw 'Configure both the Microsoft Trusted Signing dlib and its metadata JSON.' }
        $dlib=Resolve-FolderLensOrdinaryPath $TrustedSigningDlib $false
        $metadata=Resolve-FolderLensOrdinaryPath $TrustedSigningMetadata $false
        $dlibSig=Get-AuthenticodeSignature -LiteralPath $dlib
        if ([IO.Path]::GetExtension($dlib) -ine '.dll' -or $dlibSig.Status -ne 'Valid' -or
            $dlibSig.SignerCertificate.GetNameInfo('SimpleName',$false) -notmatch '^Microsoft( Corporation| Windows)?$' -or
            [IO.Path]::GetExtension($metadata) -ine '.json') { throw 'A Microsoft-signed Trusted Signing dlib and local JSON metadata are required.' }
        $backend=@('/dlib',$dlib,'/dmdf',$metadata)
    }
}
function Invoke-PrivateSignTool([string[]]$Arguments, [string]$Failure) {
    $psi=[Diagnostics.ProcessStartInfo]::new($tool)
    $psi.UseShellExecute=$false
    $psi.CreateNoWindow=$true
    $psi.RedirectStandardOutput=$true
    $psi.RedirectStandardError=$true
    foreach ($arg in $Arguments) { $psi.ArgumentList.Add($arg) }
    # Never echo native arguments, output, secrets or provider metadata into CI logs.
    $proc=[Diagnostics.Process]::Start($psi)
    try {
        $out=$proc.StandardOutput.ReadToEndAsync(); $err=$proc.StandardError.ReadToEndAsync()
        if (!$proc.WaitForExit(180000)) { throw 'SignTool timed out. Check the signing provider before retrying on a fresh staging copy.' }
        [Threading.Tasks.Task]::WaitAll(@($out,$err))
        if ($proc.ExitCode -ne 0) { throw ($Failure + ' SignTool exit: ' + $proc.ExitCode + '.') }
    } finally { $proc.Dispose() }
}
$clearPassword=$null
$bstr=[IntPtr]::Zero
try {
    if ($Mode -eq 'Pfx') {
        if ($null -ne $PfxPassword) {
            $bstr=[Runtime.InteropServices.Marshal]::SecureStringToBSTR($PfxPassword)
            $clearPassword=[Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
        } else { $clearPassword=$env:FOLDERLENS_SIGN_PFX_PASSWORD }
        if ($null -ne $clearPassword) { $backend+=@('/p',$clearPassword) }
    }
    foreach ($path in $paths) {
        Invoke-PrivateSignTool (@('sign','/fd','SHA256','/tr',$TimestampUrl,'/td','SHA256')+$backend+@($path)) 'Signing/timestamping failed.'
        Invoke-PrivateSignTool @('verify','/pa','/tw',$path) 'Authenticode trust verification failed.'
        if (!(Get-SignEvidence $path).Verified) { throw 'Authenticode signature or trusted timestamp was not verified.' }
    }
    return [pscustomobject]@{ Attempted=$true; Signed=$true; Files=@($paths | ForEach-Object { Get-SignEvidence $_ }) }
} finally {
    if ($bstr -ne [IntPtr]::Zero) { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
    $clearPassword=$null; $backend=@()
}
