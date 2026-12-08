# Run from the repository root. An archived reference supplies its own file list.
param([string]$Root = '.', [string]$Reference = 'HEAD', [ValidateRange(2, 128)][int]$Width = 8)
$ErrorActionPreference = 'Stop'
$files = if ($Root -eq '.') { git ls-files -co --exclude-standard -- src } else { git ls-tree -r --name-only $Reference src }
if ($LASTEXITCODE -ne 0) { throw 'Could not enumerate source files.' }
$seen = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
$total = 0
$dup = 0
$result = foreach ($file in ($files | Sort-Object -Unique)) {
    $path = Join-Path $Root $file
    if (!$file.EndsWith('.cs') -or !(Test-Path -LiteralPath $path -PathType Leaf)) { continue }
    $lines = [Collections.Generic.List[string]]::new()
    foreach ($line in [IO.File]::ReadLines((Resolve-Path $path))) {
        $s = $line.Trim()
        if ($s -and $s -notmatch '^([{}();,]+|//.*|#.*|using [\w.]+;)$') { $lines.Add($s) }
    }
    $match = [Collections.Generic.HashSet[int]]::new()
    for ($i=0; $i -le $lines.Count - $Width; $i++) {
        $key = [string]::Join([char]31,$lines.GetRange($i,$Width))
        if ($seen.ContainsKey($key)) {
            for ($j=$i; $j -lt $i+$Width; $j++) { [void]$match.Add($j) }
        }
        else {
            $seen.Add($key,$file)
        }
    }
    $dup += $match.Count
    $total += $lines.Count
    if ($match.Count) { [pscustomobject]@{Duplicate=$match.Count; File=$file} }
}
"duplicate=$dup normalized=$total width=$Width"; $result | Sort-Object Duplicate -Descending | Select-Object -First 16 | Format-Table -AutoSize
