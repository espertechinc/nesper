<#
.SYNOPSIS
  Runs the unit command with PostgreSQL stopped and records time and counts
  (test plan C4.1, C4.2, C4.3, C5.2).
.DESCRIPTION
  Precondition: nothing listens on localhost:5432 (stop tst/db first). This script does not
  stop or start the database. It runs only the unit command, the per-project unit baseline
  and the CI step's exact command; never a regression test.
  Exit 0 = all passed, 1 = a case failed, 3 = setup error.
#>
param(
    [string] $Root = '',
    [string] $OutDir = '',
    [switch] $SkipBuild,
    [int] $TimeoutMinutes = 60
)

$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'SplitChecks.psm1') -Force

try {
    $Root = Resolve-CheckRoot -Root $Root -ScriptDir $PSScriptRoot
    $OutDir = Resolve-CheckOutDir -OutDir $OutDir -Root $Root
}
catch {
    Write-Host "SETUP $($_.Exception.Message)"
    exit 3
}

Reset-CaseResults
$Configuration = 'Release'
$unitFilter = 'TestCategory!=IntegrationTest&TestCategory!=DatabaseTest'
$ciCommandArgs = '-NoProfile -ExecutionPolicy Bypass -File .\run-unit-tests.ps1'
$dbErrorPattern = '(?i)(Npgsql|connection refused|actively refused|could not connect to server)'

function Test-PortOpen {
    param([string] $HostName, [int] $Port)
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $ar = $client.BeginConnect($HostName, $Port, $null, $null)
        if (-not $ar.AsyncWaitHandle.WaitOne(2000)) { return $false }
        $client.EndConnect($ar)
        return $true
    }
    catch { return $false }
    finally { $client.Close() }
}

# Starts a process with output to files, waits up to the timeout, returns exit, time and lines.
function Invoke-Timed {
    param([string] $FilePath, [string] $Arguments, [string] $LogName)
    $outFile = Join-Path $OutDir ($LogName + '.out.txt')
    $errFile = Join-Path $OutDir ($LogName + '.err.txt')
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process -FilePath $FilePath -ArgumentList $Arguments -WorkingDirectory $Root -NoNewWindow -PassThru -RedirectStandardOutput $outFile -RedirectStandardError $errFile
    $null = $p.Handle
    $exited = $p.WaitForExit($TimeoutMinutes * 60 * 1000)
    if (-not $exited) {
        try { $p.Kill() } catch { }
    }
    else { $p.WaitForExit() }
    $sw.Stop()
    $lines = @()
    if (Test-Path -LiteralPath $outFile) { $lines += @(Get-Content -LiteralPath $outFile) }
    if (Test-Path -LiteralPath $errFile) { $lines += @(Get-Content -LiteralPath $errFile) }
    $code = $null
    if ($exited) { $code = $p.ExitCode }
    return [pscustomobject] @{ Exited = $exited; ExitCode = $code; Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1); Lines = $lines }
}

# A run completes when it exits in time, shows no database error, prints a summary for every
# unit project and framework, and either exits 0 or reports test failures.
function Test-Completed {
    param($Run, [string[]] $UnitDirs, [string] $Id)
    $problems = New-Object System.Collections.ArrayList
    $summary = ConvertFrom-TestSummary -Lines $Run.Lines
    if (-not $Run.Exited) { [void] $problems.Add("did not exit within $TimeoutMinutes min") }
    $dbHits = @($Run.Lines | Where-Object { $_ -match $dbErrorPattern })
    if ($dbHits.Count -gt 0) { [void] $problems.Add("database/connection error lines: $($dbHits.Count)") }
    foreach ($d in $UnitDirs) {
        foreach ($F in @('net8.0', 'net9.0')) {
            $hit = @($summary | Where-Object { $_.Assembly -eq $d -and $_.Framework -eq $F })
            if ($hit.Count -eq 0) { [void] $problems.Add("no result summary for $d ($F)") }
        }
    }
    $failedTotal = 0
    foreach ($s in $summary) { $failedTotal += $s.Failed }
    if ($Run.Exited -and $Run.ExitCode -ne 0 -and $failedTotal -eq 0) {
        [void] $problems.Add("exit $($Run.ExitCode) with no reported test failures")
    }
    $failedNames = Get-FailedTestNames -Lines $Run.Lines
    $msg = "exit=$($Run.ExitCode) time=$($Run.Seconds)s failed=$failedTotal"
    if (@($failedNames).Count -gt 0) { $msg += " failing: " + (Format-NameSample $failedNames) }
    if ($problems.Count -gt 0) { $msg += " | " + ($problems -join '; ') }
    Add-CaseResult -Id $Id -Pass ($problems.Count -eq 0) -Message $msg
    return , $summary
}

function Get-FrameworkTotals {
    param($Summary)
    $t = [ordered] @{ 'net8.0' = 0; 'net9.0' = 0 }
    foreach ($s in $Summary) {
        if ($t.Contains($s.Framework)) { $t[$s.Framework] += $s.Total }
    }
    return $t
}

function Compare-WithListing {
    param($Totals, [string] $Id)
    $countsPath = Join-Path $OutDir 'counts.json'
    if (-not (Test-Path -LiteralPath $countsPath)) {
        Add-CaseResult -Id $Id -Pass $true -Skipped -Message 'no counts.json in OutDir (run Test-SplitListing.ps1 with the same -OutDir)'
        return
    }
    $counts = Get-Content -LiteralPath $countsPath -Raw | ConvertFrom-Json
    $bad = @()
    $parts = @()
    foreach ($F in @('net8.0', 'net9.0')) {
        $listed = $counts.$F.unit.total
        $parts += "$F run=$($Totals[$F]) listed=$listed"
        if ($Totals[$F] -ne $listed) { $bad += $F }
    }
    Add-CaseResult -Id $Id -Pass ($bad.Count -eq 0) -Message ($parts -join ', ')
}

# ---- precondition: PostgreSQL not listening ----
if ((Test-PortOpen -HostName 'localhost' -Port 5432) -or (Test-PortOpen -HostName '127.0.0.1' -Port 5432)) {
    Write-Host 'SETUP something listens on port 5432; stop tst/db before this check'
    exit 3
}
if (-not (Test-Path -LiteralPath (Join-Path $Root 'run-unit-tests.ps1'))) {
    Write-Host 'SETUP unit command missing at the checkout root'
    exit 3
}

$unitDirs = Get-UnitDirNames -Root $Root
$psExe = Get-PowerShellExe

# ---- build in place ----
if (-not $SkipBuild) {
    Write-Host "Building NEsperAll.sln ($Configuration)..."
    $b = Invoke-Captured -FilePath 'dotnet' -ArgumentList @('build', 'NEsperAll.sln', '-c', $Configuration) -WorkingDirectory $Root
    $b.Lines | Set-Content -LiteralPath (Join-Path $OutDir 'unit-run-build.log') -Encoding UTF8
    if ($b.ExitCode -ne 0) {
        $bad = @()
        foreach ($d in $unitDirs) {
            $pb = Invoke-Captured -FilePath 'dotnet' -ArgumentList @('build', "tst\$d\$d.csproj", '-c', $Configuration) -WorkingDirectory $Root
            if ($pb.ExitCode -ne 0) { $bad += $d }
        }
        if ($bad.Count -gt 0) {
            Write-Host ("SETUP build failed for: " + ($bad -join ', '))
            exit 3
        }
    }
}

# ---- C4.1 unit command, timed ----
Write-Host 'Running the unit command (-NoBuild)...'
$unitRun = Invoke-Timed -FilePath $psExe -Arguments "-NoProfile -ExecutionPolicy Bypass -File .\run-unit-tests.ps1 -NoBuild -Configuration $Configuration" -LogName 'unit-run'
$unitSummary = Test-Completed -Run $unitRun -UnitDirs $unitDirs -Id 'C4.1'

# ---- C4.3 baseline: each unit project in turn, same filter ----
Write-Host 'Running the per-project baseline...'
$baselineSeconds = 0.0
$baselineRuns = [ordered] @{}
foreach ($d in $unitDirs) {
    $argsLine = "test tst\$d\$d.csproj -c $Configuration --no-build --filter `"$unitFilter`""
    $br = Invoke-Timed -FilePath 'dotnet' -Arguments $argsLine -LogName "baseline-$d"
    $baselineSeconds += $br.Seconds
    $baselineRuns[$d] = [ordered] @{ seconds = $br.Seconds; exit = $br.ExitCode }
}
$limit = [math]::Round($baselineSeconds * 1.10, 1)
Add-CaseResult -Id 'C4.3' -Pass ($unitRun.Seconds -le $limit) -Message "unit=$($unitRun.Seconds)s baseline=$([math]::Round($baselineSeconds,1))s limit=$($limit)s"

# ---- C4.2 record ----
$unitTotals = Get-FrameworkTotals $unitSummary
$record = [ordered] @{
    date = (Get-Date -Format 'yyyy-MM-dd HH:mm')
    unitSeconds = $unitRun.Seconds
    unitExit = $unitRun.ExitCode
    baselineSeconds = [math]::Round($baselineSeconds, 1)
    baseline = $baselineRuns
    totals = $unitTotals
    perAssembly = @($unitSummary)
    failing = @(Get-FailedTestNames -Lines $unitRun.Lines)
}
$md = New-Object System.Collections.ArrayList
[void] $md.Add('# Unit command run (PostgreSQL stopped)')
[void] $md.Add('')
[void] $md.Add("Date: $($record.date)  ")
[void] $md.Add("Unit command wall time: $($unitRun.Seconds) s (exit $($unitRun.ExitCode))  ")
[void] $md.Add("Per-project baseline wall time: $($record.baselineSeconds) s")
[void] $md.Add('')
[void] $md.Add('| Assembly | Framework | Passed | Failed | Skipped | Total |')
[void] $md.Add('|---|---|---:|---:|---:|---:|')
foreach ($s in ($unitSummary | Sort-Object Assembly, Framework)) {
    [void] $md.Add("| $($s.Assembly) | $($s.Framework) | $($s.Passed) | $($s.Failed) | $($s.Skipped) | $($s.Total) |")
}
[void] $md.Add('')
foreach ($F in $unitTotals.Keys) { [void] $md.Add("Total $($F): $($unitTotals[$F])  ") }

# ---- C5.2 the CI step's exact command, with Windows PowerShell ----
Write-Host 'Running the CI step command with Windows PowerShell...'
$ciRun = Invoke-Timed -FilePath (Get-WindowsPowerShellExe) -Arguments $ciCommandArgs -LogName 'ci-step'
$ciSummary = Test-Completed -Run $ciRun -UnitDirs $unitDirs -Id 'C5.2'
$ciTotals = Get-FrameworkTotals $ciSummary
$record['ciSeconds'] = $ciRun.Seconds
$record['ciExit'] = $ciRun.ExitCode
$record['ciTotals'] = $ciTotals
[void] $md.Add('')
[void] $md.Add("CI step command: $($ciRun.Seconds) s (exit $($ciRun.ExitCode)); totals net8.0=$($ciTotals['net8.0']) net9.0=$($ciTotals['net9.0'])")

ConvertTo-Json -InputObject $record -Depth 6 | Set-Content -LiteralPath (Join-Path $OutDir 'unit-run.json') -Encoding UTF8
$md | Set-Content -LiteralPath (Join-Path $OutDir 'unit-run.md') -Encoding UTF8

Compare-WithListing -Totals $unitTotals -Id 'C4.2'
Compare-WithListing -Totals $ciTotals -Id 'C5.2-counts'

Save-CaseResults -OutDir $OutDir -Name 'unit-run'
Write-Host "Output: $OutDir"
exit (Get-CaseExitCode)
