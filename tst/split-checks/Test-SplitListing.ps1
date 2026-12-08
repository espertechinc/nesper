<#
.SYNOPSIS
  Listing-only checks of the unit/regression split (test plan C1.1, C1.4, C2.*, C3.*, C10.2).
.DESCRIPTION
  Builds Release once, then lists (never runs) every test in the tst/ projects, the unit
  command's selection and the regression command's selection, for net8.0 and net9.0, and
  checks that every test is selected by exactly one command. Writes counts.json and
  counts.md to -OutDir. Exit 0 = all passed, 1 = a case failed, 3 = setup error.
#>
param(
    [string] $Root = '',
    [string] $OutDir = '',
    [switch] $SkipBuild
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
$Frameworks = @('net8.0', 'net9.0')
$UnitScript = Join-Path $Root 'run-unit-tests.ps1'
$UnitSlnf = Join-Path $Root 'NEsper.UnitTests.slnf'
$listTail = @('--list-tests', '--', 'NUnit.DisplayName=FullName')
$taggedFilter = 'TestCategory=IntegrationTest|TestCategory=DatabaseTest'
$runnerName = 'NEsper.Regression.Runner'

# ---- C1.1 files present ----
$missing = @()
foreach ($f in @('run-unit-tests.ps1', 'run-regression-tests.ps1', 'NEsper.UnitTests.slnf')) {
    if (-not (Test-Path -LiteralPath (Join-Path $Root $f))) { $missing += $f }
}
if ($missing.Count -gt 0) {
    Add-CaseResult -Id 'C1.1' -Pass $false -Message ("missing at the checkout root: " + ($missing -join ', '))
    Save-CaseResults -OutDir $OutDir -Name 'split-listing'
    exit 1
}

# ---- build ----
if (-not $SkipBuild) {
    Write-Host "Building NEsperAll.sln ($Configuration)..."
    $b = Invoke-Captured -FilePath 'dotnet' -ArgumentList @('build', 'NEsperAll.sln', '-c', $Configuration) -WorkingDirectory $Root
    $b.Lines | Set-Content -LiteralPath (Join-Path $OutDir 'build.log') -Encoding UTF8
    if ($b.ExitCode -ne 0) {
        Write-Host "Solution build failed (exit $($b.ExitCode)); building each tst project instead."
        $bad = @()
        foreach ($p in (Get-TestDirProjects -Root $Root)) {
            $pb = Invoke-Captured -FilePath 'dotnet' -ArgumentList @('build', $p.Path, '-c', $Configuration) -WorkingDirectory $Root
            $pb.Lines | Add-Content -LiteralPath (Join-Path $OutDir 'build.log') -Encoding UTF8
            if ($pb.ExitCode -ne 0 -and $p.Name -notlike 'NEsper.Benchmarks*') { $bad += $p.Name }
        }
        if ($bad.Count -gt 0) {
            Write-Host ("SETUP build failed for: " + ($bad -join ', '))
            exit 3
        }
    }
}

$projects = Get-TestDirProjects -Root $Root
$unitDirs = Get-UnitDirNames -Root $Root
$counts = [ordered] @{}
$unitNet9 = $null
$regressionExit = @{}

foreach ($F in $Frameworks) {
    Write-Host "Listing for $F..."

    # ---- ALL: one project at a time (exact attribution) ----
    $allEntries = New-Object System.Collections.ArrayList
    $perProject = [ordered] @{}
    $projectOf = @{}        # name -> list of projects (for C2.6)
    $allExitBad = @()
    foreach ($p in $projects) {
        $res = Invoke-Captured -FilePath 'dotnet' -ArgumentList (@('test', $p.Path, '-c', $Configuration, '--no-build', '-f', $F) + $listTail) -WorkingDirectory $Root
        $res.Lines | Set-Content -LiteralPath (Join-Path $OutDir ("all-$F-$($p.Name).txt")) -Encoding UTF8
        $entries = ConvertFrom-TestListing -Lines $res.Lines
        $perProject[$p.Name] = @($entries).Count
        if (@($entries).Count -gt 0 -and $res.ExitCode -ne 0) { $allExitBad += "$($p.Name) exit $($res.ExitCode)" }
        foreach ($e in $entries) {
            [void] $allEntries.Add($e)
            if (-not $projectOf.ContainsKey($e.Name)) { $projectOf[$e.Name] = New-Object System.Collections.ArrayList }
            if (-not $projectOf[$e.Name].Contains($p.Name)) { [void] $projectOf[$e.Name].Add($p.Name) }
        }
    }
    $allCounts = Get-NameCounts $allEntries

    # ---- U and R ----
    $u = Invoke-RootScript -ScriptPath $UnitScript -ScriptArgs @('-NoBuild', '-ListOnly', '-Framework', $F, '-Configuration', $Configuration) -WorkingDirectory $Root
    $u.Lines | Set-Content -LiteralPath (Join-Path $OutDir "unit-$F.txt") -Encoding UTF8
    $uEntries = ConvertFrom-TestListing -Lines $u.Lines
    $uCounts = Get-NameCounts $uEntries
    if ($F -eq 'net9.0') { $unitNet9 = $uCounts }

    $r = Invoke-RegressionListing -Root $Root -Framework $F -Configuration $Configuration
    $r.Lines | Set-Content -LiteralPath (Join-Path $OutDir "regression-$F.txt") -Encoding UTF8
    $rEntries = ConvertFrom-TestListing -Lines $r.Lines
    $rCounts = Get-NameCounts $rEntries
    $regressionExit[$F] = $r.ExitCode

    # ---- TAGGED ----
    $t = Invoke-Captured -FilePath 'dotnet' -ArgumentList (@('test', $UnitSlnf, '-c', $Configuration, '--no-build', '-f', $F, '--filter', $taggedFilter) + $listTail) -WorkingDirectory $Root
    $t.Lines | Set-Content -LiteralPath (Join-Path $OutDir "tagged-$F.txt") -Encoding UTF8
    $tEntries = ConvertFrom-TestListing -Lines $t.Lines

    # ---- C2.1 projects with tests ----
    $withTests = @($perProject.Keys | Where-Object { $perProject[$_] -gt 0 } | Sort-Object)
    $expected = @(@($unitDirs) + @($runnerName) | Sort-Object)
    $diff = @($expected | Where-Object { $withTests -notcontains $_ }) + @($withTests | Where-Object { $expected -notcontains $_ })
    $msg = "projects with tests: " + ($withTests -join ', ')
    Add-CaseResult -Id "C2.1[$F]" -Pass (($diff.Count -eq 0) -and ($withTests.Count -eq 7)) -Message $msg

    # ---- C2.2 / C2.3 ----
    $cmp = Compare-Split -All $allCounts -Unit $uCounts -Regression $rCounts
    $ok22 = (@($cmp.Neither).Count -eq 0) -and (@($cmp.Extra).Count -eq 0)
    $m22 = ''
    if (-not $ok22) { $m22 = "neither: " + (Format-NameSample $cmp.Neither) + " | extra: " + (Format-NameSample $cmp.Extra) }
    Add-CaseResult -Id "C2.2[$F]" -Pass $ok22 -Message $m22
    $ok23 = (@($cmp.Both).Count -eq 0)
    $m23 = ''
    if (-not $ok23) { $m23 = "on both sides: " + (Format-NameSample $cmp.Both) }
    Add-CaseResult -Id "C2.3[$F]" -Pass $ok23 -Message $m23

    # ---- C2.4 exits, non-empty, each unit project represented ----
    $p24 = New-Object System.Collections.ArrayList
    if ($u.ExitCode -ne 0) { [void] $p24.Add("unit exit $($u.ExitCode)") }
    if ($r.ExitCode -ne 0) { [void] $p24.Add("regression exit $($r.ExitCode)") }
    if ($allExitBad.Count -gt 0) { [void] $p24.Add("all: " + ($allExitBad -join ', ')) }
    if ($uCounts.Count -eq 0) { [void] $p24.Add('unit listing empty') }
    if ($rCounts.Count -eq 0) { [void] $p24.Add('regression listing empty') }
    if ($allCounts.Count -eq 0) { [void] $p24.Add('all listing empty') }
    foreach ($d in $unitDirs) {
        $hit = $false
        foreach ($n in $uCounts.Keys) {
            if ($projectOf.ContainsKey($n) -and $projectOf[$n].Contains($d)) { $hit = $true; break }
        }
        if (-not $hit) { [void] $p24.Add("no unit test from $d") }
    }
    Add-CaseResult -Id "C2.4[$F]" -Pass ($p24.Count -eq 0) -Message ($p24 -join '; ')

    # ---- per-project attribution of U and R (via ALL) ----
    $uByProject = [ordered] @{}
    $rByProject = [ordered] @{}
    foreach ($p in $projects) { $uByProject[$p.Name] = 0; $rByProject[$p.Name] = 0 }
    foreach ($n in $uCounts.Keys) {
        if ($projectOf.ContainsKey($n)) { $uByProject[$projectOf[$n][0]] += $uCounts[$n] }
    }
    foreach ($n in $rCounts.Keys) {
        if ($projectOf.ContainsKey($n)) { $rByProject[$projectOf[$n][0]] += $rCounts[$n] }
    }
    $totAll = Get-CounterTotal $allCounts
    $totU = Get-CounterTotal $uCounts
    $totR = Get-CounterTotal $rCounts
    $counts[$F] = [ordered] @{
        all = [ordered] @{ total = $totAll; byProject = $perProject }
        unit = [ordered] @{ total = $totU; byProject = $uByProject }
        regression = [ordered] @{ total = $totR; byProject = $rByProject }
        tagged = @($tEntries).Count
    }

    # ---- C2.5 / C10.2 totals ----
    Add-CaseResult -Id "C2.5[$F]" -Pass ($totU + $totR -eq $totAll) -Message "all=$totAll unit=$totU regression=$totR"
    Add-CaseResult -Id "C10.2[$F]" -Pass ($totU + $totR -eq $totAll) -Message "all=$totAll unit+regression=$($totU + $totR)"

    # ---- C2.6 no name in two projects ----
    $dups = @($projectOf.Keys | Where-Object { $projectOf[$_].Count -gt 1 })
    $m26 = ''
    if ($dups.Count -gt 0) { $m26 = "names in two projects: " + (Format-NameSample $dups) }
    Add-CaseResult -Id "C2.6[$F]" -Pass ($dups.Count -eq 0) -Message $m26

    # ---- C2.7 the listings name only F ----
    $fw = @()
    $fw += Get-ListingFrameworks -Lines $u.Lines
    $fw += Get-ListingFrameworks -Lines $r.Lines
    $fw = @($fw | Sort-Object -Unique)
    $ok27 = ($fw.Count -eq 1) -and ($fw[0] -eq $F)
    Add-CaseResult -Id "C2.7[$F]" -Pass $ok27 -Message ("frameworks in listings: " + ($fw -join ', '))

    # ---- C3.1 no Runner test in U ----
    $runnerInU = @($uCounts.Keys | Where-Object { $projectOf.ContainsKey($_) -and $projectOf[$_].Contains($runnerName) })
    $m31 = "runner names in unit: $($runnerInU.Count)"
    if ($runnerInU.Count -gt 0) { $m31 += " (" + (Format-NameSample $runnerInU) + ")" }
    Add-CaseResult -Id "C3.1[$F]" -Pass ($runnerInU.Count -eq 0) -Message $m31

    # ---- C3.2 tagged tests: non-empty, include TestDatabaseDMConnFactory, not in U, all in R ----
    $p32 = New-Object System.Collections.ArrayList
    $tNames = @($tEntries | ForEach-Object { $_.Name } | Sort-Object -Unique)
    if ($tNames.Count -eq 0) { [void] $p32.Add('tagged listing empty') }
    $dmHit = @($tNames | Where-Object { $_ -match '(?i)TestDatabaseDMConnFactory' })
    if ($dmHit.Count -eq 0) { [void] $p32.Add('TestDatabaseDMConnFactory not among tagged tests') }
    $tagInU = @($tNames | Where-Object { $uCounts.ContainsKey($_) })
    if ($tagInU.Count -gt 0) { [void] $p32.Add("tagged in unit: " + (Format-NameSample $tagInU)) }
    $tagNotR = @($tNames | Where-Object { -not $rCounts.ContainsKey($_) })
    if ($tagNotR.Count -gt 0) { [void] $p32.Add("tagged missing from regression: " + (Format-NameSample $tagNotR)) }
    Add-CaseResult -Id "C3.2[$F]" -Pass ($p32.Count -eq 0) -Message (($p32 -join '; ') + " (tagged=$($tNames.Count))")

    # ---- C3.3 every Runner test in R ----
    $runnerNames = @($projectOf.Keys | Where-Object { $projectOf[$_].Contains($runnerName) })
    $runnerMissing = @($runnerNames | Where-Object { (Get-CountOf $rCounts $_) -lt (Get-CountOf $allCounts $_) })
    $m33 = "runner tests=$($runnerNames.Count)"
    if ($runnerMissing.Count -gt 0) { $m33 += "; missing from regression: " + (Format-NameSample $runnerMissing) }
    Add-CaseResult -Id "C3.3[$F]" -Pass (($runnerNames.Count -gt 0) -and ($runnerMissing.Count -eq 0)) -Message $m33
}

# ---- C1.1 regression listing from the root exits 0 ----
$bad11 = @($regressionExit.Keys | Where-Object { $regressionExit[$_] -ne 0 })
Add-CaseResult -Id 'C1.1' -Pass ($bad11.Count -eq 0) -Message ("files present; regression -ListOnly exit codes: " + (($regressionExit.Keys | ForEach-Object { "$_=$($regressionExit[$_])" }) -join ', '))

# ---- C1.4 unit command from another cwd gives the same listing ----
$elsewhere = Invoke-RootScript -ScriptPath $UnitScript -ScriptArgs @('-ListOnly', '-NoBuild', '-Framework', 'net9.0', '-Configuration', $Configuration) -WorkingDirectory $env:TEMP
$elsewhere.Lines | Set-Content -LiteralPath (Join-Path $OutDir 'unit-net9.0-from-temp.txt') -Encoding UTF8
$eCounts = Get-NameCounts (ConvertFrom-TestListing -Lines $elsewhere.Lines)
$p14 = $true
$m14 = ''
if ($elsewhere.ExitCode -ne 0) { $p14 = $false; $m14 = "exit $($elsewhere.ExitCode)" }
elseif ($null -eq $unitNet9) { $p14 = $false; $m14 = 'no root listing to compare' }
else {
    $empty = New-NameCounter
    $c = Compare-Split -All $unitNet9 -Unit $eCounts -Regression $empty
    if (@($c.Neither).Count -gt 0 -or @($c.Extra).Count -gt 0) {
        $p14 = $false
        $m14 = "differs from root listing: missing " + (Format-NameSample $c.Neither) + " | extra " + (Format-NameSample $c.Extra)
    }
    else { $m14 = "same listing ($(Get-CounterTotal $eCounts) tests)" }
}
Add-CaseResult -Id 'C1.4' -Pass $p14 -Message $m14

# ---- record counts ----
ConvertTo-Json -InputObject $counts -Depth 6 | Set-Content -LiteralPath (Join-Path $OutDir 'counts.json') -Encoding UTF8
$md = New-Object System.Collections.ArrayList
[void] $md.Add('# Unit/regression split: listing counts')
[void] $md.Add('')
[void] $md.Add("Root: $Root  ")
[void] $md.Add("Date: $(Get-Date -Format 'yyyy-MM-dd HH:mm')")
foreach ($F in $counts.Keys) {
    $c = $counts[$F]
    [void] $md.Add('')
    [void] $md.Add("## $F")
    [void] $md.Add('')
    [void] $md.Add('| Project | All | Unit | Regression |')
    [void] $md.Add('|---|---:|---:|---:|')
    foreach ($p in $c.all.byProject.Keys) {
        [void] $md.Add("| $p | $($c.all.byProject[$p]) | $($c.unit.byProject[$p]) | $($c.regression.byProject[$p]) |")
    }
    [void] $md.Add("| **Total** | $($c.all.total) | $($c.unit.total) | $($c.regression.total) |")
    [void] $md.Add('')
    [void] $md.Add("Tagged IntegrationTest/DatabaseTest in unit projects: $($c.tagged)")
}
$md | Set-Content -LiteralPath (Join-Path $OutDir 'counts.md') -Encoding UTF8

Save-CaseResults -OutDir $OutDir -Name 'split-listing'
Write-Host "Output: $OutDir"
exit (Get-CaseExitCode)
