<#
.SYNOPSIS
    Runs the NEsper unit tests, and only the unit tests.

.DESCRIPTION
    A test is a regression test if it lives in NEsper.Regression.Runner (which runs the
    fixtures of the NEsper.Regression library) or carries the NUnit category
    IntegrationTest or DatabaseTest. Every other test in a tst/NEsper.*.Tests project is
    a unit test. A test that needs PostgreSQL or any other external service must carry
    [Category("IntegrationTest")] (and [Category("DatabaseTest")] if it is a database).

    This script runs every unit test: the projects named in NEsper.UnitTests.slnf, minus
    the IntegrationTest and DatabaseTest categories. It needs no database or other
    external service. Run the regression tests with run-regression-tests.ps1.

.PARAMETER Framework
    Target framework to test (for example net8.0). Empty runs every target framework.

.PARAMETER Configuration
    Build configuration. Default: Release.

.PARAMETER NoBuild
    Do not build before testing.

.PARAMETER ListOnly
    List the selected tests by fully-qualified name, one per line; run nothing. The
    projects are listed one at a time, in name order, one target framework at a time.

.EXAMPLE
    .\run-unit-tests.ps1
    .\run-unit-tests.ps1 -Framework net9.0
    .\run-unit-tests.ps1 -ListOnly
#>
param(
    [string]$Framework = "",
    [string]$Configuration = "Release",
    [switch]$NoBuild,
    [switch]$ListOnly
)

$ErrorActionPreference = "Stop"
$SolutionFilter = "NEsper.UnitTests.slnf"
$UnitFilter = "TestCategory!=IntegrationTest&TestCategory!=DatabaseTest"

# Returns the last non-empty line that dotnet msbuild prints for a property of a project.
function Get-MSBuildProperty([string]$Project, [string]$Name) {
    $output = @(& dotnet msbuild $Project "-getProperty:$Name")
    $code = $LASTEXITCODE
    if ($code -ne 0) { throw "Could not read $Name of $Project (dotnet msbuild exit code $code)." }
    $lines = @($output | ForEach-Object { ("" + $_).Trim() } | Where-Object { $_ -ne "" })
    if ($lines.Count -eq 0) { return "" }
    return $lines[$lines.Count - 1]
}

# The target frameworks to list for a project: -Framework if given, else the project's
# TargetFrameworks, or its TargetFramework when it has only one.
function Get-Frameworks([string]$Project) {
    if ($Framework -ne "") { return @($Framework) }
    $value = Get-MSBuildProperty $Project "TargetFrameworks"
    if ($value -eq "") { $value = Get-MSBuildProperty $Project "TargetFramework" }
    $tfms = @($value.Split(";") | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne "" })
    if ($tfms.Count -eq 0) { throw "Could not find a target framework for $Project." }
    return $tfms
}

Push-Location $PSScriptRoot
try {
    # Guard: the solution filter must name exactly the tst/*.Tests projects on disk, so
    # that a new test project cannot fall on neither side of the unit/regression split.
    $slnf = Get-Content -Raw -Path $SolutionFilter | ConvertFrom-Json
    # -contains / -notcontains compare strings case-insensitively.
    $listed = @($slnf.solution.projects | ForEach-Object { $_ -replace '\\', '/' })
    $onDisk = @()
    foreach ($dir in Get-ChildItem -Path "tst" -Directory | Where-Object { $_.Name -like "*.Tests" }) {
        foreach ($proj in Get-ChildItem -Path $dir.FullName -Filter "*.csproj" -File) {
            $onDisk += ("tst/" + $dir.Name + "/" + $proj.Name)
        }
    }
    $missing = @($onDisk | Where-Object { $listed -notcontains $_ })
    $extra = @($listed | Where-Object { $onDisk -notcontains $_ })
    if ($missing.Count -gt 0 -or $extra.Count -gt 0) {
        foreach ($p in $missing) {
            Write-Error "Test project $p is not listed in $SolutionFilter." -ErrorAction Continue
        }
        foreach ($p in $extra) {
            Write-Error "$SolutionFilter lists $p, which is not a tst/*.Tests project on disk." -ErrorAction Continue
        }
        exit 2
    }

    if ($ListOnly) {
        # dotnet test runs the projects of a solution filter (and the target frameworks of
        # a project) in parallel, and their listings interleave within lines. List one
        # project and one framework at a time, in a fixed order, so that each test name is
        # on its own line.
        $exitCode = 0
        foreach ($project in @($listed | Sort-Object)) {
            foreach ($tfm in @(Get-Frameworks $project)) {
                $listArgs = @("test", $project, "-c", $Configuration, "-f", $tfm, "--filter", $UnitFilter)
                if ($NoBuild) { $listArgs += "--no-build" }
                $listArgs += @("--list-tests", "--", "NUnit.DisplayName=FullName")
                & dotnet @listArgs
                if ($LASTEXITCODE -ne 0 -and $exitCode -eq 0) { $exitCode = $LASTEXITCODE }
            }
        }
        exit $exitCode
    }

    $dotnetArgs = @("test", $SolutionFilter, "-c", $Configuration, "--filter", $UnitFilter)
    if ($Framework -ne "") { $dotnetArgs += @("-f", $Framework) }
    if ($NoBuild) { $dotnetArgs += "--no-build" }

    & dotnet @dotnetArgs
    exit $LASTEXITCODE
}
finally {
    Pop-Location
}
