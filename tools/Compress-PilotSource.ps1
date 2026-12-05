#requires -Version 7.0
[CmdletBinding()]param([string]$OutputFile)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'PilotArchive.Common.ps1')
$base=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
if(!$OutputFile){$OutputFile=Join-Path $base 'release/FolderLens-Desktop-Pilot6-Phase4-P2-source.zip'}
$dest=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputFile)
if([IO.Path]::GetExtension($dest) -ne '.zip'){throw 'OutputFile must be a ZIP'}
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest))
# Create in the requested output directory; never truncate/replace an existing release.
$tmp=$dest+'.'+[Guid]::NewGuid().ToString('N')+'.partial'
[string[]]$names=@(Get-PilotSourceNames $base)
[Array]::Sort($names,[StringComparer]::Ordinal)
$fixed=[DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
try{
    $stream=[IO.File]::Open($tmp,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try{
        $zip=[IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Create,$true,[Text.Encoding]::UTF8)
        try {foreach($rel in $names){
            $file=Get-PilotFile $base $rel
            $entry=$zip.CreateEntry('FolderLens-Desktop-Pilot6/'+$rel,[IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime=$fixed
            $source=$file.OpenRead();try{$to=$entry.Open();try{$source.CopyTo($to)}finally{$to.Dispose()}}finally{$source.Dispose()}
        }}finally{$zip.Dispose()}
    }finally{$stream.Dispose()}
    $checked=& (Join-Path $PSScriptRoot 'Test-PilotArchive.ps1') -Kind Source -Archive $tmp -ReferenceDirectory $base
    if(!$checked.exact -or $checked.fileCount -ne $names.Length){throw 'source payload verification failed'}
    if([IO.File]::Exists($dest)){
        if((Get-FileHash -LiteralPath $dest).Hash -cne $checked.zipSHA256){throw "A different archive already exists. Choose another -OutputFile: $dest"}
    }else{[IO.File]::Move($tmp,$dest,$false)}
    $dest
}finally{if([IO.File]::Exists($tmp)){[IO.File]::Delete($tmp)}}
