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
    List the selected tests by fully-qualified name, one per line; run nothing. The
    projects are listed one at a time (the runner first, then the unit-test projects in
    name order), one target framework at a time.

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

# dotnet test runs the projects of a solution filter (and the target frameworks of a
# project) in parallel, and their listings interleave within lines. List one project and
# one framework at a time, in a fixed order, so that each test name is on its own line.
# Records the first failing exit code in $script:ListExitCode.
function Invoke-ListTests([string]$Project, [string[]]$FilterArgs) {
    foreach ($tfm in @(Get-Frameworks $Project)) {
        $listArgs = @("test", $Project, "-c", $Configuration, "--settings", "NEsper.runsettings", "-f", $tfm)
        if ($NoBuild) { $listArgs += "--no-build" }
        $listArgs += $FilterArgs
        $listArgs += @("--list-tests", "--", "NUnit.DisplayName=FullName")
        & dotnet @listArgs
        if ($LASTEXITCODE -ne 0 -and $script:ListExitCode -eq 0) { $script:ListExitCode = $LASTEXITCODE }
    }
}

Push-Location $PSScriptRoot
try {
    if ($ListOnly) {
        $script:ListExitCode = 0
        Invoke-ListTests $RunnerProject @()
        $slnf = Get-Content -Raw -Path $SolutionFilter | ConvertFrom-Json
        $projects = @($slnf.solution.projects | ForEach-Object { $_ -replace '\\', '/' } | Sort-Object)
        foreach ($project in $projects) {
            Invoke-ListTests $project @("--filter", $TaggedFilter)
        }
        exit $script:ListExitCode
    }

    Write-Host "Regression tests need PostgreSQL from tst/db to be running (cd tst/db; docker-compose up -d)."

    # Step A: the whole regression runner.
    $argsA = @("test", $RunnerProject) + (Get-CommonArgs)
    & dotnet @argsA
    $exitA = $LASTEXITCODE

    # Step B: IntegrationTest/DatabaseTest tests in the unit-test projects.
    $argsB = @("test", $SolutionFilter) + (Get-CommonArgs) + @("--filter", $TaggedFilter)
    & dotnet @argsB
    $exitB = $LASTEXITCODE

    if ($exitA -ne 0) { exit $exitA }
    exit $exitB
}
finally {
    Pop-Location
}
