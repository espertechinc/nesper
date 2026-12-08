<#
.SYNOPSIS
  Checks the unit command's project guard in a throwaway copy (test plan C9.1-C9.5).
.DESCRIPTION
  Copies the unit command and the unit solution filter to a temp root under -OutDir, creates
  empty placeholder projects, and runs the copy with -ListOnly. A stub `dotnet` script first
  on PATH records its arguments, so no case reaches the real dotnet. Never touches the checkout.
  Exit 0 = all passed, 1 = a case failed, 3 = setup error.
#>
param(
    [string] $Root = '',
    [string] $OutDir = ''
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
$srcScript = Join-Path $Root 'run-unit-tests.ps1'
$srcSlnf = Join-Path $Root 'NEsper.UnitTests.slnf'
if (-not (Test-Path -LiteralPath $srcScript) -or -not (Test-Path -LiteralPath $srcSlnf)) {
    Write-Host 'SETUP unit command or unit solution filter missing at the checkout root'
    exit 3
}
$unitDirs = Get-UnitDirNames -Root $Root
if ($unitDirs.Count -eq 0) {
    Write-Host 'SETUP no tst/*.Tests folders found'
    exit 3
}
$psExe = Get-PowerShellExe
$guardRoot = Join-Path $OutDir 'guard'
$unitFilter = 'TestCategory!=IntegrationTest&TestCategory!=DatabaseTest'

$stubDir = Join-Path $guardRoot 'stub-bin'
New-Item -ItemType Directory -Path $stubDir -Force | Out-Null
$stubLines = @(
    '$argFile = Join-Path $PSScriptRoot ''args.txt''',
    '$args | ForEach-Object { [string] $_ } | Set-Content -LiteralPath $argFile -Encoding UTF8',
    'exit 0'
)
$stubLines | Set-Content -LiteralPath (Join-Path $stubDir 'dotnet.ps1') -Encoding UTF8
$stubArgs = Join-Path $stubDir 'args.txt'

$caseNo = 0
function New-GuardCopy {
    $script:caseNo++
    $dir = Join-Path $guardRoot ("case" + $script:caseNo)
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    Copy-Item -LiteralPath $srcScript -Destination (Join-Path $dir 'run-unit-tests.ps1')
    Copy-Item -LiteralPath $srcSlnf -Destination (Join-Path $dir 'NEsper.UnitTests.slnf')
    foreach ($d in $unitDirs) { New-Placeholder -Dir $dir -Relative "tst\$d\$d.csproj" }
    return $dir
}

function New-Placeholder {
    param([string] $Dir, [string] $Relative)
    $p = Join-Path $Dir $Relative
    New-Item -ItemType Directory -Path (Split-Path -Parent $p) -Force | Out-Null
    Set-Content -LiteralPath $p -Value '' -Encoding UTF8
}

function Remove-SlnfProject {
    param([string] $Dir, [string] $ProjectName)
    $path = Join-Path $Dir 'NEsper.UnitTests.slnf'
    $json = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    $json.solution.projects = @($json.solution.projects | Where-Object { $_ -notmatch [regex]::Escape($ProjectName + '.csproj') })
    ConvertTo-Json -InputObject $json -Depth 5 | Set-Content -LiteralPath $path -Encoding UTF8
}

function Invoke-GuardCopy {
    param([string] $Dir)
    if (Test-Path -LiteralPath $stubArgs) { Remove-Item -LiteralPath $stubArgs -Force }
    $oldPath = $env:PATH
    try {
        $env:PATH = $stubDir + ';' + $oldPath
        $res = Invoke-RootScript -ScriptPath (Join-Path $Dir 'run-unit-tests.ps1') -ScriptArgs @('-ListOnly') -WorkingDirectory $Dir -PowerShellExe $psExe
    }
    finally {
        $env:PATH = $oldPath
    }
    $stubCalled = Test-Path -LiteralPath $stubArgs
    $stubSeen = @()
    if ($stubCalled) { $stubSeen = @(Get-Content -LiteralPath $stubArgs) }
    return [pscustomobject] @{ ExitCode = $res.ExitCode; Text = ($res.Lines -join "`n"); StubCalled = $stubCalled; StubArgs = $stubSeen }
}

function Test-GuardFails {
    param($Run, [string[]] $Names, [string] $Id)
    $problems = @()
    if ($Run.ExitCode -ne 2) { $problems += "exit $($Run.ExitCode), expected 2" }
    foreach ($n in $Names) {
        if ($Run.Text -notmatch [regex]::Escape($n)) { $problems += "output does not name $n" }
    }
    if ($Run.StubCalled) { $problems += 'dotnet was invoked despite the guard' }
    Add-CaseResult -Id $Id -Pass ($problems.Count -eq 0) -Message ($problems -join '; ')
}

function Test-GuardPasses {
    param($Run, [string] $Id)
    $problems = @()
    if ($Run.ExitCode -ne 0) { $problems += "exit $($Run.ExitCode), expected 0" }
    if (-not $Run.StubCalled) { $problems += 'dotnet was not invoked' }
    else {
        $a = @($Run.StubArgs | ForEach-Object { $_.Trim().Trim('"') })
        if ($a.Count -lt 2 -or $a[0] -ne 'test') { $problems += 'first argument is not test' }
        if (-not (@($a | Where-Object { $_ -like '*NEsper.UnitTests.slnf' }).Count -gt 0)) { $problems += 'unit solution filter not passed' }
        $fi = [array]::IndexOf($a, '--filter')
        if ($fi -lt 0 -or $fi + 1 -ge $a.Count -or $a[$fi + 1] -ne $unitFilter) { $problems += 'unit category filter not passed' }
        if ($a -notcontains '--list-tests') { $problems += 'list flag not passed' }
    }
    Add-CaseResult -Id $Id -Pass ($problems.Count -eq 0) -Message ($problems -join '; ')
}

$missingName = 'NEsper.IO.Tests'
if ($unitDirs -notcontains $missingName) { $missingName = $unitDirs[0] }

# C9.1 extra project on disk
$d = New-GuardCopy
New-Placeholder -Dir $d -Relative 'tst\NEsper.Zz.Tests\NEsper.Zz.Tests.csproj'
Test-GuardFails -Run (Invoke-GuardCopy $d) -Names @('NEsper.Zz.Tests') -Id 'C9.1'

# C9.2 project missing from the solution filter
$d = New-GuardCopy
Remove-SlnfProject -Dir $d -ProjectName $missingName
Test-GuardFails -Run (Invoke-GuardCopy $d) -Names @($missingName) -Id 'C9.2'

# C9.3 both at once
$d = New-GuardCopy
New-Placeholder -Dir $d -Relative 'tst\NEsper.Zz.Tests\NEsper.Zz.Tests.csproj'
Remove-SlnfProject -Dir $d -ProjectName $missingName
Test-GuardFails -Run (Invoke-GuardCopy $d) -Names @('NEsper.Zz.Tests', $missingName) -Id 'C9.3'

# C9.4 non-.Tests folder and a nested project are not counted
$d = New-GuardCopy
New-Placeholder -Dir $d -Relative 'tst\NEsper.Zz\NEsper.Zz.csproj'
New-Placeholder -Dir $d -Relative 'tst\NEsper.Zz.Tests\sub\X.csproj'
Test-GuardPasses -Run (Invoke-GuardCopy $d) -Id 'C9.4'

# C9.5 forward slashes in the solution filter
$d = New-GuardCopy
$slnfPath = Join-Path $d 'NEsper.UnitTests.slnf'
$text = Get-Content -LiteralPath $slnfPath -Raw
$text = $text.Replace('\\', '/')
Set-Content -LiteralPath $slnfPath -Value $text -Encoding UTF8
Test-GuardPasses -Run (Invoke-GuardCopy $d) -Id 'C9.5'

Save-CaseResults -OutDir $OutDir -Name 'unit-guard'
exit (Get-CaseExitCode)
