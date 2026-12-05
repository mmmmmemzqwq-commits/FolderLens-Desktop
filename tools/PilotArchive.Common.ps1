# Shared by the Pilot6 source compressor and archive verifier; never reads parent workspaces.
function Assert-PilotRelative([string]$rel){
    if([string]::IsNullOrWhiteSpace($rel) -or $rel -match '[\\:\x00-\x1f<>|"?*]' -or $rel.StartsWith('/')){throw "invalid relative path: $rel"}
    foreach($part in $rel.Split('/')){if($part -in '', '.', '..' -or $part.EndsWith('.') -or $part.EndsWith(' ')){throw "invalid relative path: $rel"}}
}
function Get-PilotFile([string]$base,[string]$rel){
    Assert-PilotRelative $rel
    $p=[IO.Path]::GetFullPath([IO.Path]::Combine($base,$rel))
    if(!$p.StartsWith($base+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)){throw 'input escaped the reference directory'}
    $info=Get-Item -LiteralPath $p -Force -ErrorAction Stop
    if($info.PSIsContainer){throw "expected a file: $rel"}
    for($i=$info;$i -and $i.FullName -ne $base; $i=if($i -is [IO.FileInfo]){$i.Directory}else{$i.Parent}){
        if($i.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "linked input: $rel"}
    }
    return $info
}
function Get-PilotSourceNames([string]$base){
    $manifest=Get-PilotFile $base 'tools/Pilot6-source-files.txt'
    $ids=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($line in [IO.File]::ReadAllLines($manifest.FullName)){
        if($line.StartsWith('#') -or $line.Length -eq 0){continue}
        Assert-PilotRelative $line
        if(!$ids.Add($line)){throw "duplicate in source inventory: $line"}
        $line
    }
}
function Get-PilotStreamHash([IO.Stream]$stream){
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))
}
