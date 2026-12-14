[CmdletBinding()]
param([switch]$Rebuild)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$score = Get-Content -Raw "$PSScriptRoot/scorecard.json" | ConvertFrom-Json
$protocol = Get-Content -Raw "$PSScriptRoot/protocol.json" | ConvertFrom-Json
$inventory = Import-Csv "$PSScriptRoot/inventory.csv"
if ((Get-FileHash "$PSScriptRoot/protocol.json").Hash -ne $score.protocolSHA256) { throw 'Protocol digest changed.' }
$medians = @{}
foreach ($arm in 'A','B','C') {
    $runs = @($score.runs | Where-Object arm -eq $arm)
    if ($runs.Count -ne 3 -or ($runs.tree | Sort-Object -Unique).Count -ne 1) { throw "Invalid snapshots for $arm" }
    foreach ($run in $runs) {
        if ($run.result -notmatch '^[01]{8}$' -or $run.reuse -notin 0,1 -or $run.bounded -notin 0,1 -or
            $run.score -ne ($run.result.Replace('0','').Length + $run.reuse + $run.bounded)) { throw $run.label }
        if ($run.preloadedReported.Count -or $run.opens -notcontains 'AGENTS.md') { throw "Root exposure: $($run.label)" }
        foreach ($file in $run.opens) {
            if ($file -eq 'AGENTS.md' -or !$file.EndsWith('.md')) { continue }
            if ($arm -eq 'C' -or ($arm -eq 'B' -and !$protocol.B.Contains($file))) { throw "Unexpected read $file" }
        }
    }
    $medians[$arm] = ($runs.score | Sort-Object)[1]
    if ($score.median.$arm -ne $medians[$arm]) { throw "Wrong median $arm" }
}
if (($score.runs.snapshot | Sort-Object -Unique).Count -ne 9) { throw 'Expected nine snapshots.' }
$winner = 'C'
foreach ($arm in 'B','A') { if ($medians[$arm] -ge $medians[$winner] + 2) { $winner = $arm } }
if ($winner -ne $score.chosen) { throw 'Incorrect pruning decision.' }
$maps = @{}
foreach ($role in 'root','spec','plans','operator') { $maps[$role] = Import-Csv "$PSScriptRoot/$role.csv" }
foreach ($row in $inventory) {
    $file = $row.file
    $opens = @($score.runs | Where-Object { $_.opens -contains $file }).Count
    if ($opens -ne [int]$row.workers_opened) { throw "Incorrect read count for $file" }
    if (!$maps.ContainsKey($row.role)) { continue }
    $encoding = [Console]::OutputEncoding
    try {
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        $lines = @(git -C $root show "$($score.source):$file")
    } finally { [Console]::OutputEncoding = $encoding }
    $seen = [Collections.Generic.HashSet[int]]::new()
    foreach ($claim in $maps[$row.role]) {
        if ($row.role -ne 'root' -and $claim.file -ne $file) { continue }
        if ($claim.class -notmatch '^[REJ](\+[REJ])*$' -or !$claim.evidence) { throw "Bad claim $file $($claim.lines)" }
        $range = $claim.lines.Split('-')
        foreach ($n in [int]$range[0]..[int]$range[-1]) {
            if ($n -lt 1 -or $n -gt $lines.Count -or !$seen.Add($n)) { throw "Invalid range $file $n" }
        }
    }
    for ($i = 1; $i -le $lines.Count; $i++) {
        if ($lines[$i-1].Trim() -and !$seen.Contains($i)) { throw "Unmapped $file $i" }
    }
}
"A $($medians.A), B $($medians.B), C $($medians.C). Selected $winner."
if (!$Rebuild) { return }
# All nine anonymous hunks were identical. Rebuild the unique patch once on its original source.
$tmp = Join-Path $PSScriptRoot ([guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory $tmp
try {
    git -C $root archive --format=zip "--output=$tmp/source.zip" $score.source
    [IO.Compression.ZipFile]::ExtractToDirectory("$tmp/source.zip", $tmp)
    $file = "$tmp/src/ClashTray.Core/Controller/MihomoDataParser.cs"
    $source = [IO.File]::ReadAllText($file).Replace("`r",'')
    $hunk = $score.diff.Replace("`r",'').Split("`n")
    $before = (($hunk | Where-Object { $_.StartsWith('-') } | ForEach-Object { $_.Substring(1) }) -join "`n")
    $after = (($hunk | Where-Object { $_.StartsWith('+') } | ForEach-Object { $_.Substring(1) }) -join "`n")
    if (!$source.Contains($before)) { throw 'Patch does not apply.' }
    [IO.File]::WriteAllText($file, $source.Replace($before,$after))
    $null = New-Item -ItemType Directory "$tmp/probe"
    Copy-Item "$PSScriptRoot/Probe.cs" "$tmp/probe/Program.cs"
    Set-Content "$tmp/probe/Probe.csproj" '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0-windows10.0.19041.0</TargetFramework><OutputType>Exe</OutputType><RunAnalyzers>false</RunAnalyzers></PropertyGroup><ItemGroup><ProjectReference Include="../src/ClashTray.Core/ClashTray.Core.csproj" /></ItemGroup></Project>'
    dotnet build "$tmp/probe" -c Release -v:q
    $bits = dotnet "$tmp/probe/bin/Release/net10.0-windows10.0.19041.0/Probe.dll"
    if ($score.runs.result -ne $bits) { throw "Probe disagreement $bits" }
    "Replayed $bits"
} finally { Remove-Item -Recurse -Force -LiteralPath $tmp }
