<#
.SYNOPSIS
  Runs the unit/regression split checks in order: Recipes, UnitGuard, SplitListing, and,
  only with -IncludeUnitRun, UnitRun.
.DESCRIPTION
  None of these checks runs a regression test: the regression command is only listed.
  -IncludeUnitRun needs PostgreSQL stopped (nothing on port 5432) and takes long: the unit
  command, a per-project baseline and the CI step's command.
  Output (counts.md, unit-run.md, *-results.json and logs) goes to -OutDir, by default a new
  folder under $env:TEMP. Exit 0 = all passed, 1 = a case failed, 3 = setup error.
#>
param(
    [string] $Root = '',
    [string] $OutDir = '',
    [switch] $IncludeUnitRun,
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

$psExe = Get-PowerShellExe
$steps = New-Object System.Collections.ArrayList
[void] $steps.Add(@{ Name = 'Test-Recipes.ps1'; Args = @() })
[void] $steps.Add(@{ Name = 'Test-UnitGuard.ps1'; Args = @() })
$listArgs = @()
if ($SkipBuild) { $listArgs += '-SkipBuild' }
[void] $steps.Add(@{ Name = 'Test-SplitListing.ps1'; Args = $listArgs })
if ($IncludeUnitRun) {
    # The listing step has built Release in place; the unit run reuses it.
    [void] $steps.Add(@{ Name = 'Test-UnitRun.ps1'; Args = @('-SkipBuild') })
}

$worst = 0
$summary = @()
foreach ($s in $steps) {
    Write-Host "=== $($s.Name)"
    $argv = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $PSScriptRoot $s.Name), '-Root', $Root, '-OutDir', $OutDir) + $s.Args
    & $psExe @argv
    $code = $LASTEXITCODE
    $summary += "$($s.Name): exit $code"
    if ($code -gt $worst) { $worst = $code }
}

Write-Host '=== Summary'
$summary | ForEach-Object { Write-Host $_ }
Write-Host "Output: $OutDir"
exit $worst
