#requires -Version 7.0
[CmdletBinding()]param()
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$base=[IO.Directory]::CreateDirectory((Join-Path $root 'artifacts/pilot5')).FullName
$name='zip-test-'+[Guid]::NewGuid().ToString('N')
$fixture=[IO.Directory]::CreateDirectory((Join-Path $base $name)).FullName
$disk=[IO.Directory]::CreateDirectory((Join-Path $fixture 'runtime')).FullName
$tool=Join-Path $root 'tools/Test-PilotArchive.ps1'
function MakeZip([string]$label,[array]$items,[string]$prefix='runtime'){
    $path=Join-Path $fixture ($label+'.zip')
    $z=[IO.Compression.ZipFile]::Open($path,[IO.Compression.ZipArchiveMode]::Create)
    try{foreach($row in $items){
        $entry=$z.CreateEntry($prefix+'/'+$row[0]); $stream=$entry.Open()
        try{$stream.Write([Text.Encoding]::UTF8.GetBytes([string]$row[1]))}finally{$stream.Dispose()}
    }}finally{$z.Dispose()}
    return $path
}
function ExpectRejected([string]$label,[array]$items,[string]$reason){
    $zip=MakeZip $label $items
    try{$null=& $tool -Kind Runtime -Archive $zip -ReferenceDirectory $disk}
    catch{if($_.Exception.Message -notlike ('*'+$reason+'*')){throw};Write-Output "PASS $label : rejected";return}
    throw "Verifier accepted an invalid archive: $label"
}
try{
    [IO.File]::WriteAllText((Join-Path $disk '体积.txt'),'four')
    [IO.File]::WriteAllText((Join-Path $disk 'empty.txt'),'')
    $ok=MakeZip 'good' @(@('体积.txt','four'),@('empty.txt',''))
    $r=& $tool -Kind Runtime -Archive $ok -ReferenceDirectory $disk
    if(!$r.exact -or $r.fileCount -ne 2){throw 'Two files including a zero-length file must pass.'}
    Write-Output 'PASS exact contents, Unicode and empty file'
    ExpectRejected 'same-length-different-bytes' @(@('体积.txt','foUr'),@('empty.txt','')) 'content mismatch'
    ExpectRejected 'missing-file' (,@('体积.txt','four')) 'missing'
    ExpectRejected 'extra-file' @(@('体积.txt','four'),@('empty.txt',''),@('extra.txt','')) 'unexpected'
    ExpectRejected 'duplicate-filename' @(@('体积.txt','four'),@('empty.txt',''),@('empty.txt','')) 'duplicate'

    # Source verification compares against the declared inventory, not every
    # file in a checkout. Unlisted scratch files must never enter a source ZIP.
    $source=[IO.Directory]::CreateDirectory((Join-Path $fixture 'source')).FullName
    [void][IO.Directory]::CreateDirectory((Join-Path $source 'tools'))
    $inventory=Join-Path $source 'tools/Pilot6-source-files.txt'
    $contents="说明.txt`ntools/Pilot6-source-files.txt`n"
    [IO.File]::WriteAllText($inventory,$contents)
    [IO.File]::WriteAllText((Join-Path $source '说明.txt'),'four')
    [IO.File]::WriteAllText((Join-Path $source 'unlisted.txt'),'scratch')
    $rows=@(@('说明.txt','four'),@('tools/Pilot6-source-files.txt',$contents))
    $sourceRoot='FolderLens-Desktop-Pilot6'
    $valid=MakeZip 'source-exact' $rows $sourceRoot
    $r=& $tool -Kind Source -Archive $valid -ReferenceDirectory $source
    if(!$r.exact -or $r.fileCount -ne 2){throw 'Source ZIP must contain exactly the allowlist.'}
    Write-Output 'PASS source inventory excludes unrelated checkout files'

    foreach($case in @(
        @{ Name='source-extra'; Items=$rows+@(,@('unlisted.txt','scratch')); Reason='unexpected file' },
        @{ Name='source-missing'; Items=@(,$rows[0]); Reason='missing file' },
        @{ Name='source-tampered'; Items=@(@('说明.txt','foUr'),$rows[1]); Reason='content mismatch (SHA-256)' }
    )){
        $zip=MakeZip $case.Name $case.Items $sourceRoot
        try { $null=& $tool -Kind Source -Archive $zip -ReferenceDirectory $source }
        catch {
            if($_.Exception.Message -notlike ('*'+$case.Reason+'*')){throw}
            Write-Output "PASS $($case.Name) : rejected"
            continue
        }
        throw "Verifier accepted an invalid source archive: $($case.Name)"
    }
}finally{
    $p=(Resolve-Path -LiteralPath $fixture).ProviderPath
    if([IO.Path]::GetDirectoryName($p) -ne $base -or [IO.Path]::GetFileName($p) -ne $name -or
       ((Get-Item -LiteralPath $p).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Unexpected fixture cleanup path'}
    Remove-Item -LiteralPath $p -Recurse -Force
}
