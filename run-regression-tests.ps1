<#
.SYNOPSIS
    Runs the NEsper regression tests, and only the regression tests.

.DESCRIPTION
    A test is a regression test if it lives in NEsper.Regression.Runner (which runs the
    fixtures of the NEsper.Regression library) or carries the NUnit category
    IntegrationTest or DatabaseTest. Every other test is a unit test; run those with
    run-unit-tests.ps1.

    This is a deliberate run, not a per-commit step. It needs PostgreSQL from tst/db
    (docker-compose up -d); the script does not start or check the database.

    Step A runs all of NEsper.Regression.Runner. Step B runs the IntegrationTest and
    DatabaseTest tests in the unit-test projects (NEsper.UnitTests.slnf). Step B runs even
    if step A fails. The exit code is 0 only if both steps pass.

    To run parts of the Runner in batches, use run-test-batches.ps1.

.PARAMETER Framework
    Target framework to test (for example net8.0). Empty runs every target framework.

.PARAMETER Configuration
    Build configuration. Default: Release.

.PARAMETER NoBuild
    Do not build before testing.

.PARAMETER ListOnly
    List the selected tests by fully-qualified name; run nothing.

.EXAMPLE
    .\run-regression-tests.ps1
    .\run-regression-tests.ps1 -Framework net9.0 -ListOnly
#>
param(
    [string]$Framework = "",
    [string]$Configuration = "Release",
    [switch]$NoBuild,
    [switch]$ListOnly
)

$ErrorActionPreference = "Stop"
$RunnerProject = "tst/NEsper.Regression.Runner/NEsper.Regression.Runner.csproj"
$SolutionFilter = "NEsper.UnitTests.slnf"
$TaggedFilter = "TestCategory=IntegrationTest|TestCategory=DatabaseTest"

function Get-CommonArgs {
    $common = @("-c", $Configuration, "--settings", "NEsper.runsettings")
    if ($Framework -ne "") { $common += @("-f", $Framework) }
    if ($NoBuild) { $common += "--no-build" }
    return $common
}

function Get-TrailingArgs {
    if ($ListOnly) { return @("--list-tests", "--", "NUnit.DisplayName=FullName") }
    return @()
}

Push-Location $PSScriptRoot
try {
    if (-not $ListOnly) {
        Write-Host "Regression tests need PostgreSQL from tst/db to be running (cd tst/db; docker-compose up -d)."
    }

    # Step A: the whole regression runner.
    $argsA = @("test", $RunnerProject) + (Get-CommonArgs) + (Get-TrailingArgs)
    & dotnet @argsA
    $exitA = $LASTEXITCODE

    # Step B: IntegrationTest/DatabaseTest tests in the unit-test projects.
    $argsB = @("test", $SolutionFilter) + (Get-CommonArgs) + @("--filter", $TaggedFilter) + (Get-TrailingArgs)
    & dotnet @argsB
    $exitB = $LASTEXITCODE

    if ($exitA -ne 0) { exit $exitA }
    exit $exitB
}
finally {
    Pop-Location
}
