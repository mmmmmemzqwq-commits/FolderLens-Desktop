#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Runtime','Source')][string]$Kind,
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][string]$ReferenceDirectory,
    [string]$ArchiveRoot,
    [string]$Report
)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'PilotArchive.Common.ps1')
$base=(Get-Item -LiteralPath $ReferenceDirectory -Force -ErrorAction Stop)
if(!$base.PSIsContainer -or ($base.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'reference must be an ordinary directory'}
if(!$ArchiveRoot){$ArchiveRoot=if($Kind -eq 'Source'){'FolderLens-Desktop-Pilot6'}else{$base.Name}}
Assert-PilotRelative $ArchiveRoot
if($ArchiveRoot.Contains('/')){throw 'one archive root directory expected'}
$zipFile=Get-Item -LiteralPath $Archive -ErrorAction Stop
$prefix=$ArchiveRoot+'/'
$expected=[Collections.Generic.Dictionary[string,IO.FileInfo]]::new([StringComparer]::Ordinal)
$names=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
if($Kind -eq 'Source'){
    foreach($rel in Get-PilotSourceNames $base.FullName){$expected.Add($rel,(Get-PilotFile $base.FullName $rel))}
}else{
    $dirs=[Collections.Generic.Stack[IO.DirectoryInfo]]::new();$dirs.Push($base)
    while($dirs.Count){
        foreach($item in $dirs.Pop().EnumerateFileSystemInfos()){
            if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "linked reference item: $($item.Name)"}
            if($item -is [IO.DirectoryInfo]){$dirs.Push($item);continue}
            $rel=[IO.Path]::GetRelativePath($base.FullName,$item.FullName).Replace('\','/')
            $expected.Add($rel,$item)
        }
    }
}
if(!$expected.Count){throw 'reference has no files'}
$allowedDirs=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach($rel in $expected.Keys){
    if(!$names.Add($rel)){throw "ambiguous reference filename: $rel"}
    $dir=$rel
    while(($i=$dir.LastIndexOf('/')) -ge 0){$dir=$dir.Substring(0,$i);[void]$allowedDirs.Add($dir)}
}
$seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$checked=[Collections.Generic.List[object]]::new();[long]$sum=0
$z=[IO.Compression.ZipFile]::OpenRead($zipFile.FullName)
try {
    foreach($entry in $z.Entries){
        $key=$entry.FullName
        if(!$seen.Add($key)){throw "duplicate ZIP entry: $key"}
        if(!$key.StartsWith($prefix,[StringComparison]::Ordinal)){throw "unexpected root: $key"}
        $rel=$key.Substring($prefix.Length)
        if(!$rel){continue}
        if($rel.EndsWith('/')){
            $dir=$rel.Substring(0,$rel.Length-1);Assert-PilotRelative $dir
            if(!$allowedDirs.Contains($dir)){throw "unexpected directory: $dir"}
            continue
        }
        Assert-PilotRelative $rel
        if(!$expected.ContainsKey($rel)){throw "unexpected file: $rel"}
        $ref=$expected[$rel]
        if($entry.Length -ne $ref.Length){throw "content mismatch (size): $rel"}
        $a=$entry.Open();try{$archiveSha=Get-PilotStreamHash $a}finally{$a.Dispose()}
        $b=$ref.OpenRead();try{$referenceSha=Get-PilotStreamHash $b}finally{$b.Dispose()}
        if($archiveSha -cne $referenceSha){throw "content mismatch (SHA-256): $rel"}
        $sum+=$entry.Length
        $checked.Add([ordered]@{path=$rel;bytes=$entry.Length;sha256=$archiveSha})
    }
    foreach($rel in $expected.Keys){if(!$seen.Contains($prefix+$rel)){throw "missing file: $rel"}}
}finally{$z.Dispose()}
$result=[ordered]@{exact=$true;kind=$Kind;archive=$zipFile.Name;archiveRoot=$ArchiveRoot;zipBytes=$zipFile.Length;zipSHA256=(Get-FileHash -LiteralPath $zipFile.FullName).Hash;fileCount=$checked.Count;payloadBytes=$sum}
if($Report){
    $out=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Report)
    $inside=$out.StartsWith($base.FullName+'\',[StringComparison]::OrdinalIgnoreCase)
    $refRel=if($inside){[IO.Path]::GetRelativePath($base.FullName,$out).Replace('\','/')}else{''}
    if([IO.Path]::GetExtension($out) -ne '.json' -or $out -eq $zipFile.FullName -or ($inside -and ($Kind -eq 'Runtime' -or $names.Contains($refRel)))){throw 'use a separate JSON report path, not an archive input'}
    $full=[ordered]@{};foreach($k in $result.Keys){$full[$k]=$result[$k]}
    $full.verifiedAt=[datetimeoffset]::Now.ToString('o')
    $full.method='File set in both directions + uncompressed byte count + independently read SHA-256 for every file'
    $full.entries=$checked
    [IO.File]::WriteAllText($out,(ConvertTo-Json $full -Depth 6)+[Environment]::NewLine,[Text.UTF8Encoding]::new($false))
}
[pscustomobject]$result
