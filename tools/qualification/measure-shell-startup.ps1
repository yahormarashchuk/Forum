<#
.SYNOPSIS
  Launches the built Forum.Desktop shell repeatedly and summarizes its startup marks.

.DESCRIPTION
  Each launch runs Forum.Desktop.exe with --startup-trace <file> --exit-when-interactive, so the app writes
  its own startup timeline (milliseconds since OS process start) once the shell is interactive and exits.
  The script reads nothing else from the app: the report holds mark names and timings only.

  These are warm launches on the current machine. The docs/PERFORMANCE.md cold-start gate needs 30 true cold
  launches on rebooted or clean-image machines; this script is the measuring step for that run too.

.EXAMPLE
  pwsh tools/qualification/measure-shell-startup.ps1 -Runs 10 -Output startup.json
#>
param(
    [int] $Runs = 10,
    [string] $Executable = (Join-Path $PSScriptRoot '..\..\src\Forum.Desktop\bin\Release\net10.0\Forum.Desktop.exe'),
    [string] $Output,
    [int] $TimeoutSeconds = 60
)

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path $Executable).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ("forum-startup-" + [guid]::NewGuid().ToString('n'))
New-Item -ItemType Directory -Path $work | Out-Null

function Get-Percentile([double[]] $values, [double] $p) {
    $sorted = $values | Sort-Object
    $rank = [math]::Ceiling($p / 100 * $sorted.Count) - 1
    return $sorted[[math]::Max(0, [math]::Min($rank, $sorted.Count - 1))]
}

$launches = @()
try {
    for ($i = 1; $i -le $Runs; $i++) {
        $trace = Join-Path $work "run-$i.json"
        $wall = [Diagnostics.Stopwatch]::StartNew()
        $process = Start-Process -FilePath $exe -ArgumentList @('--startup-trace', $trace, '--exit-when-interactive') -PassThru
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            $process.Kill()
            throw "Launch $i did not reach interactive within $TimeoutSeconds s"
        }
        $wall.Stop()
        $report = Get-Content $trace -Raw | ConvertFrom-Json
        $marks = [ordered]@{}
        foreach ($mark in $report.marks) { $marks[$mark.name] = $mark.millisecondsSinceProcessStart }
        # A launch whose first frame never came within the fallback period releases deferred work at
        # 'interactive-fallback' instead; it counts as that launch's interactive time, never as missing.
        $releasedBy = if ($marks.Contains('interactive')) { 'interactive' } elseif ($marks.Contains('interactive-fallback')) { 'interactive-fallback' } else { throw "Launch $i recorded no interactive mark" }
        $launches += [pscustomobject]@{ run = $i; exitCode = $process.ExitCode; launchToExitMs = [math]::Round($wall.Elapsed.TotalMilliseconds, 1); releasedBy = $releasedBy; interactiveMs = $marks[$releasedBy]; marks = $marks }
    }
} finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}

$summary = [ordered]@{}
foreach ($name in @('main-entered', 'app-initialized', 'shell-opened', 'first-frame', 'interactive')) {
    $values = if ($name -eq 'interactive') {
        [double[]]@($launches | ForEach-Object { $_.interactiveMs })
    } else {
        [double[]]@($launches | ForEach-Object { $_.marks[$name] } | Where-Object { $null -ne $_ })
    }
    if ($values.Count -eq 0) { continue }
    $summary[$name] = [ordered]@{
        p50 = Get-Percentile $values 50
        p95 = Get-Percentile $values 95
        min = ($values | Measure-Object -Minimum).Minimum
        max = ($values | Measure-Object -Maximum).Maximum
    }
}

$result = [ordered]@{
    version = 1
    kind = 'warm launches, process start to mark (ms)'
    executable = [IO.Path]::GetFileName($exe)
    os = [Environment]::OSVersion.VersionString
    processorCount = [Environment]::ProcessorCount
    fallbackRuns = @($launches | Where-Object { $_.releasedBy -ne 'interactive' }).Count
    runs = $launches
    summary = $summary
}
$json = $result | ConvertTo-Json -Depth 6
if ($Output) { Set-Content -Path $Output -Value $json -Encoding utf8 } else { $json }
