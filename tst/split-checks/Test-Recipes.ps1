<#
.SYNOPSIS
  Reads the commands, recipes and docs of the unit/regression split (test plan C1.2, C1.3,
  C5.1, C6.*, C7.*, C8.1, C10.1). Reads files only; runs no tests.
.DESCRIPTION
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

# Patterns are held in variables so the self-check (C8.1) sees no command naming them.
$unitName = 'run-unit-tests.ps1'
$regName = 'run-regression-tests.ps1'
$batchName = 'run-test-batches.ps1'
$unitRx = 'run-unit-tests\.ps1'
$regRx = 'run-regression-tests\.ps1'
$batchRx = 'run-test-batches(\.ps1)?'
$runnerRx = 'Regression\.Runner'
$regressionAnyRx = "($regRx|$batchRx|$runnerRx)"
$testRunRx = "(?i)(dotnet\s+test|vstest|$unitRx|$regressionAnyRx)"
$ciCommand = 'powershell -NoProfile -ExecutionPolicy Bypass -File .\run-unit-tests.ps1'
$docs = @('CLAUDE.md', 'AGENTS.md', 'QUICK-TEST-GUIDE.md', 'TEST-BATCHES-README.md')
$example = '.github-actions-example.yml'
$manualIfRx = '^\s+if:\s*\$?\{?\{?\s*github\.event_name\s*==\s*[''"]workflow_dispatch[''"]\s*\}?\}?\s*$'

function Read-Lines {
    param([string] $Relative)
    $p = Join-Path $Root $Relative
    if (-not (Test-Path -LiteralPath $p)) { return $null }
    return , @(Get-Content -LiteralPath $p)
}

function Remove-Quotes {
    param([string] $Text)
    return ($Text -replace '["\[\],]', ' ' -replace '\s+', ' ').Trim()
}

# Splits a GitHub Actions workflow into its top-level `on` text and job blocks.
function Get-WorkflowJobs {
    param([string[]] $Lines)
    $jobs = [ordered] @{}
    $onText = New-Object System.Collections.ArrayList
    $section = ''
    $current = $null
    foreach ($l in $Lines) {
        if ($l -match '^\s*#') { continue }
        if ($l -match '^(\S[^:]*):(.*)$') {
            $section = $Matches[1].Trim().Trim('"', "'")
            $current = $null
            if ($section -eq 'on' -or $section -eq 'true') { [void] $onText.Add($Matches[2]) }
            continue
        }
        if ($section -eq 'on' -or $section -eq 'true') { [void] $onText.Add($l); continue }
        if ($section -eq 'jobs') {
            $m = [regex]::Match($l, '^  ([A-Za-z0-9_-]+):\s*$')
            if ($m.Success) {
                $current = $m.Groups[1].Value
                $jobs[$current] = New-Object System.Collections.ArrayList
                continue
            }
            if ($null -ne $current) { [void] $jobs[$current].Add($l) }
        }
    }
    return [pscustomobject] @{ On = ($onText -join "`n"); Jobs = $jobs }
}

function Get-CodeLines {
    param($Lines)
    return @($Lines | Where-Object { $_ -notmatch '^\s*#' })
}

# Checks a workflow: on includes workflow_dispatch if needed; every job that runs regression
# has the manual-only if. Returns a list of problems.
function Test-WorkflowManualRegression {
    param([string[]] $Lines, [switch] $RequireDispatch)
    $problems = New-Object System.Collections.ArrayList
    $wf = Get-WorkflowJobs -Lines $Lines
    $anyRegression = $false
    foreach ($j in $wf.Jobs.Keys) {
        $code = Get-CodeLines $wf.Jobs[$j]
        $runsReg = @($code | Where-Object { $_ -match $regressionAnyRx }).Count -gt 0
        if ($runsReg) {
            $anyRegression = $true
            $hasIf = @($code | Where-Object { $_ -match $manualIfRx }).Count -gt 0
            if (-not $hasIf) { [void] $problems.Add("job $j runs regression without the manual-only condition") }
        }
    }
    if (($RequireDispatch -or $anyRegression) -and ($wf.On -notmatch 'workflow_dispatch')) {
        [void] $problems.Add('on: lacks workflow_dispatch')
    }
    return , $problems.ToArray()
}

# ---------------- C1.2 script parameters ----------------
foreach ($s in @($unitName, $regName)) {
    $path = Join-Path $Root $s
    if (-not (Test-Path -LiteralPath $path)) { Add-CaseResult -Id "C1.2[$s]" -Pass $false -Message 'file missing'; continue }
    $tokens = $null; $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref] $tokens, [ref] $errors)
    $problems = New-Object System.Collections.ArrayList
    if (@($errors).Count -gt 0) { [void] $problems.Add("parse errors: $(@($errors).Count)") }
    $params = @{}
    if ($null -ne $ast.ParamBlock) {
        foreach ($p in $ast.ParamBlock.Parameters) { $params[$p.Name.VariablePath.UserPath] = $p }
    }
    $expected = [ordered] @{ Framework = 'System.String'; Configuration = 'System.String'; NoBuild = 'System.Management.Automation.SwitchParameter'; ListOnly = 'System.Management.Automation.SwitchParameter' }
    foreach ($n in $params.Keys) {
        if (-not $expected.Contains($n)) { [void] $problems.Add("unexpected parameter $n") }
    }
    foreach ($n in $expected.Keys) {
        if (-not $params.ContainsKey($n)) { [void] $problems.Add("missing parameter $n"); continue }
        $t = $params[$n].StaticType.FullName
        if ($t -ne $expected[$n]) { [void] $problems.Add("parameter $n has type $t") }
    }
    if ($params.ContainsKey('Configuration')) {
        $dv = $params['Configuration'].DefaultValue
        $txt = ''
        if ($null -ne $dv) { $txt = $dv.Extent.Text.Trim('"', "'") }
        if ($txt -ne 'Release') { [void] $problems.Add("Configuration default is '$txt'") }
    }
    if ($params.ContainsKey('Framework')) {
        $dv = $params['Framework'].DefaultValue
        if ($null -ne $dv) {
            $txt = $dv.Extent.Text.Trim('"', "'")
            if ($txt -ne '' -and $dv.Extent.Text -notmatch '^\[string\]::Empty$') { [void] $problems.Add("Framework default is '$txt'") }
        }
    }
    Add-CaseResult -Id "C1.2[$s]" -Pass ($problems.Count -eq 0) -Message ($problems -join '; ')
}

# ---------------- C1.3 docs name both commands ----------------
foreach ($d in $docs) {
    $lines = Read-Lines $d
    if ($null -eq $lines) { Add-CaseResult -Id "C1.3[$d]" -Pass $false -Message 'file missing'; continue }
    $text = $lines -join "`n"
    $miss = @()
    if ($text -notmatch $unitRx) { $miss += 'unit command' }
    if ($text -notmatch $regRx) { $miss += 'regression command' }
    Add-CaseResult -Id "C1.3[$d]" -Pass ($miss.Count -eq 0) -Message (($miss | ForEach-Object { "does not name the $_" }) -join '; ')
}

# ---------------- C5.1 CircleCI ----------------
$ci = Read-Lines '.circleci\config.yml'
if ($null -eq $ci) { Add-CaseResult -Id 'C5.1' -Pass $false -Message 'config missing' }
else {
    $problems = New-Object System.Collections.ArrayList
    $code = @()
    for ($i = 0; $i -lt $ci.Count; $i++) {
        if ($ci[$i] -notmatch '^\s*#') { $code += [pscustomobject] @{ Index = $i; Text = $ci[$i] } }
    }
    $testLines = @($code | Where-Object { $_.Text -match $testRunRx })
    if ($testLines.Count -ne 1) { [void] $problems.Add("test-running lines: $($testLines.Count), expected 1") }
    $all = $ci -join "`n"
    if ($all -match $regressionAnyRx) { [void] $problems.Add('names a regression script or the regression runner') }
    if ($all -match '(?i)dotnet\s+test|vstest') { [void] $problems.Add('has a direct dotnet test or vstest command') }
    if ($testLines.Count -ge 1) {
        $t = $testLines[0].Text.Trim()
        $t = $t -replace '^-\s*', ''
        $t = $t -replace '^(run|command):\s*', ''
        $t = $t.Trim().Trim('"', "'").Trim()
        if ($t -ne $ciCommand) { [void] $problems.Add("unit step command is '$t'") }
        $ms = @($code | Where-Object { $_.Text -match 'msbuild\s+NEsper\.proj' })
        if ($ms.Count -eq 0) { [void] $problems.Add('no msbuild NEsper.proj step') }
        elseif ($ms[0].Index -gt $testLines[0].Index) { [void] $problems.Add('unit step comes before the build') }
    }
    Add-CaseResult -Id 'C5.1' -Pass ($problems.Count -eq 0) -Message ($problems -join '; ')

    $cli = Get-Command circleci -ErrorAction SilentlyContinue
    if ($null -eq $cli) { Add-CaseResult -Id 'C5.1-validate' -Pass $true -Skipped -Message 'circleci CLI not on PATH' }
    else {
        $v = Invoke-Captured -FilePath $cli.Source -ArgumentList @('config', 'validate', '.circleci/config.yml') -WorkingDirectory $Root
        Add-CaseResult -Id 'C5.1-validate' -Pass ($v.ExitCode -eq 0) -Message "exit $($v.ExitCode)"
    }
}

# ---------------- C6.1 recipes without tests ----------------
foreach ($f in @('NEsper.proj', 'buildspec.yml', '.travis.yml')) {
    $lines = Read-Lines $f
    if ($null -eq $lines) { Add-CaseResult -Id "C6.1[$f]" -Pass $true -Skipped -Message 'file not present'; continue }
    $hits = @()
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $l = $lines[$i]
        if ($l -match '(?i)dotnet\s+test|vstest' -or $l -match $regRx -or $l -match $batchRx) { $hits += ($i + 1) }
        elseif ($l -match $runnerRx -and $l -match '(?i)(\btest\b|Exec|run)' -and $l -notmatch '(?i)(ProjectReference|Include=|build)') { $hits += ($i + 1) }
    }
    $m = ''
    if ($hits.Count -gt 0) { $m = "test invocation at lines " + ($hits -join ', ') }
    Add-CaseResult -Id "C6.1[$f]" -Pass ($hits.Count -eq 0) -Message $m
}

# ---------------- C6.2 Dockerfile ----------------
$dock = Read-Lines 'Dockerfile'
if ($null -eq $dock) { Add-CaseResult -Id 'C6.2' -Pass $true -Skipped -Message 'Dockerfile not present' }
else {
    # Join continuation lines (live or commented) into logical instructions.
    $logical = New-Object System.Collections.ArrayList
    $buf = ''
    foreach ($l in $dock) {
        $part = $l
        if ($buf -ne '') { $part = $part -replace '^\s*#', '' }
        $trim = $part.TrimEnd()
        if ($trim.EndsWith('\')) { $buf += $trim.Substring(0, $trim.Length - 1) + ' '; continue }
        [void] $logical.Add($buf + $part)
        $buf = ''
    }
    if ($buf -ne '') { [void] $logical.Add($buf) }
    $problems = New-Object System.Collections.ArrayList
    $testInstr = 0
    $n = 0
    foreach ($ins in $logical) {
        $n++
        $flat = Remove-Quotes $ins
        if ($flat -notmatch '^#?\s*(RUN|ENTRYPOINT|CMD)\b') { continue }
        if ($flat -notmatch $testRunRx) { continue }
        $testInstr++
        if ($flat -notmatch $unitRx) { [void] $problems.Add("instruction $n runs tests without the unit command") }
        if ($flat -match $regressionAnyRx) { [void] $problems.Add("instruction $n names a regression script or the runner") }
        if ($flat -match '(?i)dotnet\s+test\b.*\.sln\b') { [void] $problems.Add("instruction $n runs dotnet test on a solution") }
    }
    $entry = @($logical | Where-Object { (Remove-Quotes $_) -match '^\s*ENTRYPOINT\b' })
    foreach ($e in $entry) {
        $flat = Remove-Quotes $e
        if ($flat -match '(?i)\btest\b|\.ps1' -and $flat -notmatch $unitRx) { [void] $problems.Add('entry point runs tests without the unit command') }
    }
    $copies = @($logical | Where-Object { $_ -match '^\s*COPY\b' -and $_ -notmatch '--from' })
    if (@($copies | Where-Object { $_ -match '\*\.slnf|NEsper\.UnitTests\.slnf' }).Count -eq 0) { [void] $problems.Add('no COPY of the solution filter') }
    if (@($copies | Where-Object { $_ -match '\*\.ps1|run-unit-tests\.ps1' }).Count -eq 0) { [void] $problems.Add('no COPY of the unit command') }
    $fromCopies = @($logical | Where-Object { $_ -match '^\s*COPY\b' -and $_ -match '--from' })
    if ($fromCopies.Count -gt 0) {
        if (@($fromCopies | Where-Object { $_ -match '\*\.slnf|NEsper\.UnitTests\.slnf' }).Count -eq 0) { [void] $problems.Add('no COPY --from of the solution filter') }
        if (@($fromCopies | Where-Object { $_ -match '\*\.ps1|run-unit-tests\.ps1' }).Count -eq 0) { [void] $problems.Add('no COPY --from of the unit command') }
    }
    if ($testInstr -eq 0) { [void] $problems.Add('no test instruction found (expected the entry point to run unit tests)') }
    Add-CaseResult -Id 'C6.2' -Pass ($problems.Count -eq 0) -Message ($problems -join '; ')
}

# ---------------- C6.3 / C6.4 example workflow ----------------
$ex = Read-Lines $example
if ($null -eq $ex) {
    Add-CaseResult -Id 'C6.3' -Pass $false -Message 'example workflow missing'
    Add-CaseResult -Id 'C6.4' -Pass $false -Message 'example workflow missing'
}
else {
    $p63 = Test-WorkflowManualRegression -Lines $ex -RequireDispatch
    Add-CaseResult -Id 'C6.3' -Pass (@($p63).Count -eq 0) -Message ($p63 -join '; ')

    $wf = Get-WorkflowJobs -Lines $ex
    $problems = New-Object System.Collections.ArrayList
    if (-not $wf.Jobs.Contains('unit-tests')) { [void] $problems.Add('no unit-tests job') }
    else {
        $code = Get-CodeLines $wf.Jobs['unit-tests']
        $tl = @($code | Where-Object { $_ -match $testRunRx })
        if ($tl.Count -ne 1) { [void] $problems.Add("unit-tests job has $($tl.Count) test-running lines, expected 1") }
        elseif ($tl[0] -notmatch $unitRx) { [void] $problems.Add('unit-tests job test step does not use the unit command') }
        if (@($code | Where-Object { $_ -match $regressionAnyRx }).Count -gt 0) { [void] $problems.Add('unit-tests job names a regression script') }
        if (@($code | Where-Object { $_ -match $manualIfRx }).Count -gt 0) { [void] $problems.Add('unit-tests job is manual-only') }
    }
    if (($ex -join "`n") -match [regex]::Escape('FullyQualifiedName!~Regression')) { [void] $problems.Add('old name-based filter still present') }
    Add-CaseResult -Id 'C6.4' -Pass ($problems.Count -eq 0) -Message ($problems -join '; ')
}

# ---------------- C6.5 other workflows / yml ----------------
$others = @()
$wfDir = Join-Path $Root '.github\workflows'
if (Test-Path -LiteralPath $wfDir) { $others += @(Get-ChildItem -LiteralPath $wfDir -File | Where-Object { $_.Extension -in '.yml', '.yaml' }) }
$others += @(Get-ChildItem -LiteralPath $Root -File -Force | Where-Object { $_.Extension -in '.yml', '.yaml' -and $_.Name -ne $example })
$problems = New-Object System.Collections.ArrayList
foreach ($o in $others) {
    $lines = @(Get-Content -LiteralPath $o.FullName)
    $text = (Get-CodeLines $lines) -join "`n"
    if ($text -notmatch $regressionAnyRx) { continue }
    if ($text -match '(?m)^jobs:') {
        foreach ($p in (Test-WorkflowManualRegression -Lines $lines)) { [void] $problems.Add("$($o.Name): $p") }
    }
    else { [void] $problems.Add("$($o.Name) runs regression") }
}
Add-CaseResult -Id 'C6.5' -Pass ($problems.Count -eq 0) -Message (("checked " + @($others).Count + " files") + $(if ($problems.Count -gt 0) { '; ' + ($problems -join '; ') } else { '' }))

# ---------------- C7.1 the rule in CLAUDE.md and AGENTS.md ----------------
foreach ($d in @('CLAUDE.md', 'AGENTS.md')) {
    $lines = Read-Lines $d
    if ($null -eq $lines) { Add-CaseResult -Id "C7.1[$d]" -Pass $false -Message 'file missing'; continue }
    $sec = Get-MarkdownSectionWithChildren -Lines $lines -HeadingPattern '(?i)^Unit vs\.? regression tests\b'
    if ($null -eq $sec) { Add-CaseResult -Id "C7.1[$d]" -Pass $false -Message 'no Unit vs regression tests section'; continue }
    $t = $sec -join "`n"
    $miss = @()
    foreach ($w in @('NEsper.Regression.Runner', 'IntegrationTest', 'DatabaseTest')) {
        if ($t -notmatch [regex]::Escape($w)) { $miss += $w }
    }
    Add-CaseResult -Id "C7.1[$d]" -Pass ($miss.Count -eq 0) -Message $(if ($miss.Count -gt 0) { 'section lacks: ' + ($miss -join ', ') } else { '' })
}

# ---------------- C7.2 no "Run all tests" pointing at everything ----------------
foreach ($d in ($docs + @($example))) {
    $lines = Read-Lines $d
    if ($null -eq $lines) { Add-CaseResult -Id "C7.2[$d]" -Pass $false -Message 'file missing'; continue }
    $hits = @()
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -notmatch '(?i)\bRun all tests\b') { continue }
        $end = [math]::Min($lines.Count - 1, $i + 5)
        for ($k = $i; $k -le $end; $k++) {
            $l = $lines[$k]
            if (($l -match '(?i)dotnet\s+test\s+NEsperAll\.sln' -and $l -notmatch '--filter') -or $l -match $batchRx) { $hits += ($i + 1); break }
        }
    }
    $m = ''
    if ($hits.Count -gt 0) { $m = 'Run all tests followed by an all-tests or batch command at lines ' + ($hits -join ', ') }
    Add-CaseResult -Id "C7.2[$d]" -Pass ($hits.Count -eq 0) -Message $m
}

# ---------------- C7.3 Before committing uses the unit command ----------------
foreach ($d in $docs) {
    $lines = Read-Lines $d
    if ($null -eq $lines) { Add-CaseResult -Id "C7.3[$d]" -Pass $false -Message 'file missing'; continue }
    $problems = @()
    $found = 0
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -notmatch '(?i)before commit') { continue }
        $found++
        $block = @()
        if ($lines[$i] -match '^#{1,6}\s') {
            $lv = ([regex]::Match($lines[$i], '^(#+)')).Groups[1].Value.Length
            for ($k = $i + 1; $k -lt $lines.Count; $k++) {
                $hm = [regex]::Match($lines[$k], '^(#{1,6})\s')
                if ($hm.Success -and $hm.Groups[1].Value.Length -le $lv) { break }
                $block += $lines[$k]
            }
        }
        else {
            $end = [math]::Min($lines.Count - 1, $i + 8)
            for ($k = $i; $k -le $end; $k++) { $block += $lines[$k] }
        }
        $bt = $block -join "`n"
        if ($bt -notmatch $unitRx) { $problems += "line $($i + 1): no unit command" }
        if ($bt -match $batchRx -or $bt -match $regRx) { $problems += "line $($i + 1): names a regression command" }
    }
    $m = "before-commit sections: $found"
    if ($problems.Count -gt 0) { $m += '; ' + ($problems -join '; ') }
    Add-CaseResult -Id "C7.3[$d]" -Pass ($problems.Count -eq 0) -Message $m
}

# ---------------- C7.4 regression command presented as deliberate ----------------
foreach ($d in $docs) {
    $lines = Read-Lines $d
    if ($null -eq $lines) { Add-CaseResult -Id "C7.4[$d]" -Pass $false -Message 'file missing'; continue }
    $sections = Get-MarkdownSections -Lines $lines
    $naming = 0
    $bad = @()
    foreach ($s in $sections) {
        $t = ($s.Heading + "`n" + ($s.Lines -join "`n"))
        if ($t -notmatch $regRx) { continue }
        $naming++
        if ($t -notmatch '(?i)(PostgreSQL|deliberate|manual|release)') {
            $h = $s.Heading
            if (-not $h) { $h = '(top)' }
            $bad += $h
        }
    }
    $p = ($naming -gt 0) -and ($bad.Count -eq 0)
    $m = "sections naming it: $naming"
    if ($bad.Count -gt 0) { $m += '; not marked deliberate: ' + ($bad -join ', ') }
    Add-CaseResult -Id "C7.4[$d]" -Pass $p -Message $m
}

# ---------------- C7.5 boundary words ----------------
$boundaryRx = '(?i)(pg-lock|\bledger\b|\bcertify\b|dx-hub)'
foreach ($f in ($docs + @($unitName, $regName, $example))) {
    $lines = Read-Lines $f
    if ($null -eq $lines) { Add-CaseResult -Id "C7.5[$f]" -Pass $false -Message 'file missing'; continue }
    $hits = @()
    for ($i = 0; $i -lt $lines.Count; $i++) { if ($lines[$i] -match $boundaryRx) { $hits += ($i + 1) } }
    $m = ''
    if ($hits.Count -gt 0) { $m = 'hub tooling words at lines ' + ($hits -join ', ') }
    Add-CaseResult -Id "C7.5[$f]" -Pass ($hits.Count -eq 0) -Message $m
}

# ---------------- C8.1 self-check of these check scripts ----------------
$problems = New-Object System.Collections.ArrayList
$checkFiles = @(Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object { $_.Extension -in '.ps1', '.psm1' })
foreach ($cf in $checkFiles) {
    $tokens = $null; $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($cf.FullName, [ref] $tokens, [ref] $errors)
    $cmds = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true)
    foreach ($c in $cmds) {
        $t = $c.Extent.Text
        if ($t -match $batchRx) { [void] $problems.Add("$($cf.Name) line $($c.Extent.StartLineNumber): batch script command") }
        if ($t -match $runnerRx) { [void] $problems.Add("$($cf.Name) line $($c.Extent.StartLineNumber): runner named in a command") }
        if (($t -match $regRx -or $t -match '\$RegressionScript\b') -and $t -notmatch '-ListOnly') {
            [void] $problems.Add("$($cf.Name) line $($c.Extent.StartLineNumber): regression command without listing only")
        }
    }
}
Add-CaseResult -Id 'C8.1' -Pass ($problems.Count -eq 0) -Message (("scanned " + $checkFiles.Count + " files") + $(if ($problems.Count -gt 0) { '; ' + ($problems -join '; ') } else { '' }))

# ---------------- C10.1 nothing under tst/ changed but these checks ----------------
$mb = Invoke-Captured -FilePath 'git' -ArgumentList @('merge-base', 'origin/master', 'HEAD') -WorkingDirectory $Root
if ($mb.ExitCode -ne 0 -or @($mb.Lines).Count -eq 0) {
    Add-CaseResult -Id 'C10.1' -Pass $false -Message 'could not find the merge base with origin/master'
}
else {
    $base = ([string] $mb.Lines[0]).Trim()
    $df = Invoke-Captured -FilePath 'git' -ArgumentList @('diff', '--name-only', $base, 'HEAD', '--', 'tst/') -WorkingDirectory $Root
    $changed = @($df.Lines | Where-Object { $_ -and $_.Trim() })
    $outside = @($changed | Where-Object { $_ -notlike 'tst/split-checks/*' })
    $m = "changed under tst/: $($changed.Count)"
    if ($outside.Count -gt 0) { $m += '; outside the checks: ' + (Format-NameSample $outside) }
    Add-CaseResult -Id 'C10.1' -Pass (($df.ExitCode -eq 0) -and ($outside.Count -eq 0)) -Message $m
}

Save-CaseResults -OutDir $OutDir -Name 'recipes'
exit (Get-CaseExitCode)
