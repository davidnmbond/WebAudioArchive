<#
.SYNOPSIS
    Tabulates the periods with no recording, from the segment sidecars.
.DESCRIPTION
    Reads every recorder's sidecars (data/a, data/b) and the consolidator's merged hours (data/merged), then lists the
    holes that NO source covers, followed by each source's own holes of 5 minutes or more. Run it after a rollout or a
    deletion sweep: the NEITHER table must not grow, or coverage was lost. The segment being written (.mp3.part) is not
    counted, so the last few minutes always show as a hole. Times print in UTC: ConvertFrom-Json turns sidecar times
    into local DateTimes, so formatting a value without .UtcDateTime would print summer-time holes an hour late.
.EXAMPLE
    ./scripts/Get-RecordingGaps.ps1
.EXAMPLE
    ./scripts/Get-RecordingGaps.ps1 -Root D:/archive/data -Station burst -MinSeconds 60
#>
param(
    [string]$Root = (Join-Path $PSScriptRoot '../data'),
    [string]$Station = 'burst',
    [double]$MinSeconds = 10
)

function Merge-Intervals($iv) {
    $out = [System.Collections.Generic.List[object]]::new()
    foreach ($i in ($iv | Sort-Object S)) {
        if ($out.Count -gt 0 -and $i.S -le $out[$out.Count - 1].E.AddSeconds(1)) {
            if ($i.E -gt $out[$out.Count - 1].E) { $out[$out.Count - 1].E = $i.E }
        }
        else { $out.Add([pscustomobject]@{ S = $i.S; E = $i.E }) }
    }
    return , $out
}

function Get-Coverage([string]$source) {
    $iv = [System.Collections.Generic.List[object]]::new()
    $dir = Join-Path $Root "$source/$Station/master"
    if (-not (Test-Path $dir)) { return , $iv }
    foreach ($mp3 in Get-ChildItem $dir -Recurse -Filter *.mp3) {
        $json = [IO.Path]::ChangeExtension($mp3.FullName, '.json')
        if (Test-Path $json) {
            $m = Get-Content $json -Raw | ConvertFrom-Json
            $s = [DateTimeOffset]$m.startUtc; $e = [DateTimeOffset]$m.endUtc
            foreach ($g in @($m.gaps | Sort-Object { [DateTimeOffset]$_.startUtc })) {
                $gs = [DateTimeOffset]$g.startUtc; $ge = [DateTimeOffset]$g.endUtc
                if ($gs -gt $s) { $iv.Add([pscustomobject]@{ S = $s; E = $gs }) }
                if ($ge -gt $s) { $s = $ge }
            }
            if ($e -gt $s) { $iv.Add([pscustomobject]@{ S = $s; E = $e }) }
        }
        else {
            # A closed segment with no sidecar yet: assume it covers from its name to its last write.
            $day = $mp3.Directory.Name; $year = $mp3.Directory.Parent.Name
            $stem = $mp3.BaseName.Split('-')[0]
            $s = [DateTimeOffset]::ParseExact("$year-$day $stem +00:00", 'yyyy-MM-dd HHmmss zzz', $null)
            $e = [DateTimeOffset]$mp3.LastWriteTimeUtc
            if ($e -gt $s) { $iv.Add([pscustomobject]@{ S = $s; E = $e }) }
        }
    }
    return Merge-Intervals $iv
}

function Get-Holes($cov, $from, $to) {
    $holes = @(); $cur = $from
    foreach ($i in $cov) {
        if ($i.S -gt $cur) { $holes += [pscustomobject]@{ S = $cur; E = $i.S } }
        if ($i.E -gt $cur) { $cur = $i.E }
    }
    if ($to -gt $cur) { $holes += [pscustomobject]@{ S = $cur; E = $to } }
    return $holes | Where-Object { ($_.E - $_.S).TotalSeconds -ge $MinSeconds }
}

$sources = [ordered]@{}
foreach ($name in 'a', 'b', 'merged') { $sources[$name] = Get-Coverage $name }
$all = @($sources.Values | ForEach-Object { $_ } | ForEach-Object { [pscustomobject]@{ S = $_.S; E = $_.E } })
if ($all.Count -eq 0) { throw "No segments found under $Root for station $Station." }
$union = Merge-Intervals $all
# Start from the earliest audio held anywhere, merged hours included, so deleted originals do not shorten the check.
$from = $union[0].S
$to = [DateTimeOffset]::UtcNow
$fmt = 'yyyy-MM-dd HH:mm:ss'

function Write-Holes([string]$name, $cov, [double]$minMinutes) {
    $h = @(Get-Holes $cov $from $to)
    $total = ($h | ForEach-Object { ($_.E - $_.S).TotalSeconds } | Measure-Object -Sum).Sum
    "=== ${name}: $($h.Count) holes >= $MinSeconds s, total $([TimeSpan]::FromSeconds([double]$total).ToString('d\.hh\:mm\:ss')) since $($from.UtcDateTime.ToString($fmt)) UTC"
    $h | Where-Object { ($_.E - $_.S).TotalMinutes -ge $minMinutes } |
        ForEach-Object { '{0} | {1} | {2}' -f $_.S.UtcDateTime.ToString($fmt), $_.E.UtcDateTime.ToString($fmt), ($_.E - $_.S).ToString('d\.hh\:mm\:ss') }
}

Write-Holes 'NEITHER' $union 0
foreach ($name in $sources.Keys) {
    if ($sources[$name].Count -gt 0) { Write-Holes $name.ToUpperInvariant() $sources[$name] 5 }
}
