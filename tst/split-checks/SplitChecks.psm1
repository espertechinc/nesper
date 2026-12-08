# Shared helpers for the unit/regression split checks.
# Runs under Windows PowerShell 5.1 and PowerShell 7.
# These checks never run the regression suite: the regression command is only ever
# invoked through Invoke-RegressionListing, which always passes -ListOnly.

Set-StrictMode -Version 2

$script:Results = New-Object System.Collections.ArrayList

function Resolve-CheckRoot {
    param([string] $Root, [string] $ScriptDir)
    if ([string]::IsNullOrEmpty($Root)) {
        $Root = Split-Path -Parent (Split-Path -Parent $ScriptDir)
    }
    return (Resolve-Path -LiteralPath $Root).Path
}

function Resolve-CheckOutDir {
    param([string] $OutDir, [string] $Root)
    if ([string]::IsNullOrEmpty($OutDir)) {
        $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
        $OutDir = Join-Path $env:TEMP ("split-checks-" + $stamp)
    }
    if (-not (Test-Path -LiteralPath $OutDir)) {
        New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
    }
    $full = (Resolve-Path -LiteralPath $OutDir).Path.TrimEnd('\', '/')
    $rootFull = $Root.TrimEnd('\', '/')
    if ($full.Equals($rootFull, [StringComparison]::OrdinalIgnoreCase) -or
        $full.StartsWith($rootFull + '\', [StringComparison]::OrdinalIgnoreCase) -or
        $full.StartsWith($rootFull + '/', [StringComparison]::OrdinalIgnoreCase)) {
        throw "OutDir must not be inside the checkout: $full"
    }
    return $full
}

function Get-PowerShellExe {
    return (Get-Process -Id $PID).Path
}

function Get-WindowsPowerShellExe {
    $p = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    if (Test-Path -LiteralPath $p) { return $p }
    return 'powershell.exe'
}

function Reset-CaseResults {
    $script:Results.Clear()
}

function Add-CaseResult {
    param(
        [Parameter(Mandatory = $true)] [string] $Id,
        [Parameter(Mandatory = $true)] [bool] $Pass,
        [string] $Message = '',
        [switch] $Skipped
    )
    $status = 'FAIL'
    if ($Skipped) { $status = 'SKIP' }
    elseif ($Pass) { $status = 'PASS' }
    $line = "$status $Id"
    if ($Message) { $line = "$line - $Message" }
    Write-Host $line
    [void] $script:Results.Add([pscustomobject] @{ Id = $Id; Status = $status; Message = $Message })
}

function Get-CaseResults {
    return , $script:Results.ToArray()
}

function Save-CaseResults {
    param([string] $OutDir, [string] $Name)
    $path = Join-Path $OutDir ($Name + '-results.json')
    ConvertTo-Json -InputObject @($script:Results.ToArray()) -Depth 4 | Set-Content -LiteralPath $path -Encoding UTF8
}

function Get-CaseExitCode {
    foreach ($r in $script:Results) {
        if ($r.Status -eq 'FAIL') { return 1 }
    }
    return 0
}

# Runs a native command, capturing stdout and stderr as strings.
function Invoke-Captured {
    param(
        [Parameter(Mandatory = $true)] [string] $FilePath,
        [string[]] $ArgumentList = @(),
        [string] $WorkingDirectory = ''
    )
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $pushed = $false
    try {
        if ($WorkingDirectory) { Push-Location -LiteralPath $WorkingDirectory; $pushed = $true }
        $lines = @(& $FilePath @ArgumentList 2>&1 | ForEach-Object { [string] $_ })
        $code = $LASTEXITCODE
    }
    finally {
        if ($pushed) { Pop-Location }
        $ErrorActionPreference = $old
    }
    return [pscustomobject] @{ ExitCode = $code; Lines = $lines }
}

# Runs a root PowerShell script in a child process, with the given parameters.
function Invoke-RootScript {
    param(
        [Parameter(Mandatory = $true)] [string] $ScriptPath,
        [string[]] $ScriptArgs = @(),
        [string] $WorkingDirectory = '',
        [string] $PowerShellExe = ''
    )
    if (-not $PowerShellExe) { $PowerShellExe = Get-PowerShellExe }
    $argv = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $ScriptPath) + $ScriptArgs
    return Invoke-Captured -FilePath $PowerShellExe -ArgumentList $argv -WorkingDirectory $WorkingDirectory
}

# The only way these checks invoke the regression command: always listing only.
function Invoke-RegressionListing {
    param(
        [Parameter(Mandatory = $true)] [string] $Root,
        [string] $Framework = '',
        [string] $Configuration = 'Release'
    )
    $RegressionScript = [IO.Path]::Combine($Root, 'run-regression-tests.ps1')
    $extra = @('-NoBuild', '-Configuration', $Configuration)
    if ($Framework) { $extra += @('-Framework', $Framework) }
    $exe = Get-PowerShellExe
    $argv = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $RegressionScript, '-ListOnly') + $extra
    return Invoke-Captured -FilePath $exe -ArgumentList $argv -WorkingDirectory $Root
}

function Get-FrameworkFromHeader {
    param([string] $Line)
    $m = [regex]::Match($Line, 'Version=v(\d+\.\d+)\)')
    if ($m.Success) { return 'net' + $m.Groups[1].Value }
    return ''
}

function Get-AssemblyFromHeader {
    param([string] $Line)
    $m = [regex]::Match($Line, '^Test run for (.+?\.dll)\s*\(')
    if ($m.Success) { return [IO.Path]::GetFileNameWithoutExtension($m.Groups[1].Value.Trim()) }
    return ''
}

# Parses `dotnet test --list-tests` output into entries { Framework, Assembly, Name }.
# Assembly/framework come from the nearest preceding header; with interleaved output they
# may be imprecise, so comparisons key on (framework, name) only.
function ConvertFrom-TestListing {
    param([string[]] $Lines)
    $entries = New-Object System.Collections.ArrayList
    $framework = ''
    $assembly = ''
    $inList = $false
    $noise = '^\s*(Determining projects|All projects are up-to-date|Restored |Restore |Build |Time Elapsed|\d+ Warning|\d+ Error|.*\swarning\s[A-Z]+\d+|.*\serror\s[A-Z]+\d+|.*\s->\s)'
    foreach ($raw in $Lines) {
        if ($null -eq $raw) { continue }
        $line = $raw.TrimEnd()
        if ($line -match '^Test run for ') {
            $framework = Get-FrameworkFromHeader $line
            $assembly = Get-AssemblyFromHeader $line
            continue
        }
        if ($line -match '^The following Tests are available:') { $inList = $true; continue }
        if (-not $inList) { continue }
        if ($line.Length -eq 0) { continue }
        if ($line -notmatch '^\s') { continue }
        if ($line -match $noise) { continue }
        [void] $entries.Add([pscustomobject] @{ Framework = $framework; Assembly = $assembly; Name = $line.Trim() })
    }
    return , $entries.ToArray()
}

function Get-ListingFrameworks {
    param([string[]] $Lines)
    $set = @{}
    foreach ($l in $Lines) {
        if ($l -match '^Test run for ') {
            $f = Get-FrameworkFromHeader $l
            if ($f) { $set[$f] = $true }
        }
    }
    return , @($set.Keys)
}

function New-NameCounter {
    return New-Object 'System.Collections.Generic.Dictionary[string,int]' ([StringComparer]::Ordinal)
}

function Get-NameCounts {
    param($Entries)
    $d = New-NameCounter
    foreach ($e in $Entries) {
        $n = $e.Name
        if ($d.ContainsKey($n)) { $d[$n] = $d[$n] + 1 } else { $d[$n] = 1 }
    }
    return , $d
}

function Get-CountOf {
    param($Counter, [string] $Name)
    if ($Counter.ContainsKey($Name)) { return $Counter[$Name] }
    return 0
}

function Get-CounterTotal {
    param($Counter)
    $t = 0
    foreach ($v in $Counter.Values) { $t += $v }
    return $t
}

# Compares U + R against ALL as multisets. Returns { Neither; Extra; Both }.
function Compare-Split {
    param($All, $Unit, $Regression)
    $neither = New-Object System.Collections.ArrayList
    $extra = New-Object System.Collections.ArrayList
    $both = New-Object System.Collections.ArrayList
    $names = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($k in $All.Keys) { [void] $names.Add($k) }
    foreach ($k in $Unit.Keys) { [void] $names.Add($k) }
    foreach ($k in $Regression.Keys) { [void] $names.Add($k) }
    foreach ($n in $names) {
        $a = Get-CountOf $All $n
        $u = Get-CountOf $Unit $n
        $r = Get-CountOf $Regression $n
        if ($u -gt 0 -and $r -gt 0) { [void] $both.Add($n) }
        if ($u + $r -lt $a) { [void] $neither.Add($n) }
        elseif ($u + $r -gt $a) { [void] $extra.Add($n) }
    }
    return [pscustomobject] @{
        Neither = $neither.ToArray()
        Extra   = $extra.ToArray()
        Both    = $both.ToArray()
    }
}

function Format-NameSample {
    param([string[]] $Names, [int] $Max = 10)
    $arr = @($Names)
    if ($arr.Count -eq 0) { return '' }
    $shown = @($arr | Select-Object -First $Max)
    $s = ($shown -join '; ')
    if ($arr.Count -gt $Max) { $s += "; ... ($($arr.Count) in all)" }
    return $s
}

# Parses VSTest result summary lines:
#   Passed!  - Failed: 0, Passed: 402, Skipped: 0, Total: 402, Duration: 3 s - X.Tests.dll (net9.0)
function ConvertFrom-TestSummary {
    param([string[]] $Lines)
    $out = New-Object System.Collections.ArrayList
    $rx = '^\s*(Passed|Failed)!\s+-\s+Failed:\s+(\d+),\s+Passed:\s+(\d+),\s+Skipped:\s+(\d+),\s+Total:\s+(\d+),\s+Duration:.*?-\s+(\S+?)(\.dll)?\s+\((net[\d.]+)\)'
    foreach ($l in $Lines) {
        if ($null -eq $l) { continue }
        $m = [regex]::Match($l, $rx)
        if ($m.Success) {
            [void] $out.Add([pscustomobject] @{
                Assembly  = $m.Groups[6].Value
                Framework = $m.Groups[8].Value
                Failed    = [int] $m.Groups[2].Value
                Passed    = [int] $m.Groups[3].Value
                Skipped   = [int] $m.Groups[4].Value
                Total     = [int] $m.Groups[5].Value
            })
        }
    }
    return , $out.ToArray()
}

function Get-FailedTestNames {
    param([string[]] $Lines)
    $out = New-Object System.Collections.ArrayList
    foreach ($l in $Lines) {
        if ($null -eq $l) { continue }
        $m = [regex]::Match($l, '^\s+Failed\s+(\S.*?)\s+\[[^\]]*\]\s*$')
        if ($m.Success) { [void] $out.Add($m.Groups[1].Value) }
    }
    return , $out.ToArray()
}

# Every tst/<dir>/<dir>.csproj style project one level below tst/.
function Get-TestDirProjects {
    param([string] $Root)
    $tst = Join-Path $Root 'tst'
    $out = New-Object System.Collections.ArrayList
    foreach ($d in (Get-ChildItem -LiteralPath $tst -Directory | Sort-Object Name)) {
        foreach ($p in (Get-ChildItem -LiteralPath $d.FullName -Filter '*.csproj' -File)) {
            [void] $out.Add([pscustomobject] @{ Name = [IO.Path]::GetFileNameWithoutExtension($p.Name); Dir = $d.Name; Path = $p.FullName })
        }
    }
    return , $out.ToArray()
}

function Get-UnitDirNames {
    param([string] $Root)
    $tst = Join-Path $Root 'tst'
    return , @(Get-ChildItem -LiteralPath $tst -Directory | Where-Object { $_.Name -like '*.Tests' } | Sort-Object Name | ForEach-Object { $_.Name })
}

# Splits a Markdown file into sections at headings. Each: { Heading; Level; Lines }.
function Get-MarkdownSections {
    param([string[]] $Lines)
    $sections = New-Object System.Collections.ArrayList
    $cur = [pscustomobject] @{ Heading = ''; Level = 0; Lines = (New-Object System.Collections.ArrayList) }
    $inFence = $false
    foreach ($l in $Lines) {
        if ($l -match '^\s*```') { $inFence = -not $inFence }
        $m = [regex]::Match($l, '^(#{1,6})\s+(.*)$')
        if (-not $inFence -and $m.Success) {
            [void] $sections.Add($cur)
            $cur = [pscustomobject] @{ Heading = $m.Groups[2].Value.Trim(); Level = $m.Groups[1].Value.Length; Lines = (New-Object System.Collections.ArrayList) }
            continue
        }
        [void] $cur.Lines.Add($l)
    }
    [void] $sections.Add($cur)
    return , $sections.ToArray()
}

# The section under a heading including its subsections (until a heading of the same or higher level).
function Get-MarkdownSectionWithChildren {
    param([string[]] $Lines, [string] $HeadingPattern)
    $out = New-Object System.Collections.ArrayList
    $inFence = $false
    $collect = $false
    $level = 0
    foreach ($l in $Lines) {
        if ($l -match '^\s*```') { $inFence = -not $inFence }
        $m = [regex]::Match($l, '^(#{1,6})\s+(.*)$')
        if (-not $inFence -and $m.Success) {
            $lv = $m.Groups[1].Value.Length
            if ($collect -and $lv -le $level) { break }
            if (-not $collect -and $m.Groups[2].Value -match $HeadingPattern) {
                $collect = $true; $level = $lv; continue
            }
        }
        if ($collect) { [void] $out.Add($l) }
    }
    if (-not $collect) { return $null }
    return , $out.ToArray()
}

Export-ModuleMember -Function *
