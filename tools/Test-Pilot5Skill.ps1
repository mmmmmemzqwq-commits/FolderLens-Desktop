#requires -Version 7
[CmdletBinding()]
param([Parameter(Mandatory)][string]$AssemblyFile)
$ErrorActionPreference='Stop'
$expected=[ordered]@{
    'SKILL.md'='1A60347EE16E0BCCF83471B68750D839230218A560E00CD21C301C32BF233B5C';
    'performance.md'='66263B07AAAD44F7543CD5754F437574515292AE2BA370B8584A5E0246107EBC';
    'browser-software.md'='DCA855BDB99BE4FDCAB469DE64EC7A043F8541AC80E47ED73E3FC4D23ED3AE35';
    'recovery.md'='691B3B723E218FBD63D0B0CD73D3F030F6E7C218E17B6E78CDF1C8CAD6C4E983'
}
$path=(Get-Item -LiteralPath $AssemblyFile).FullName
$assembly=[Reflection.Assembly]::LoadFile($path)
$prefix='FolderLens.Optimization.'
$actual=@($assembly.GetManifestResourceNames()| Where-Object { $_.StartsWith($prefix,[StringComparison]::Ordinal) })
if($actual.Count -ne 4){throw 'Expected only the four published optimization skill documents.'}
$result=@(foreach($n in $expected.Keys){
    $s=$assembly.GetManifestResourceStream($prefix+$n)
    if(!$s){throw "Missing embedded resource $n"}
    try{$h=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($s));$length=$s.Length}finally{$s.Dispose()}
    if($h -cne $expected[$n]){throw "Skill resource hash mismatch: $n"}
    [ordered]@{file=$n;bytes=$length;sha256=$h}
})
[pscustomobject]@{ok=$true;dllSHA256=(Get-FileHash -LiteralPath $path).Hash;knowledge=$result}
