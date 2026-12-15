# fuaran-core-compute — the repository's verify gate: the "is the repo green" command.
# Format check, publication-boundary sweep, build and the Expecto suite (with its clock leg),
# in that order; a non-zero exit on the first failing stage. `-Proofs` adds the proof leg.
#
#   pwsh ./verify.ps1                                     the full gate
#   pwsh ./verify.ps1 -Lane selected -Manifest <path>     the selected lane from tools/select-tests.ps1
#   pwsh ./verify.ps1 -Proofs                             the gate plus the F* proof leg (installs the pinned prover)
#   pwsh ./verify.ps1 -SkipFormatCheck                    skip the Fantomas check
#   pwsh ./verify.ps1 -Configuration Release              the build and the main suite in Release
#Requires -Version 7.0
[CmdletBinding()]
param(
    [switch] $SkipFormatCheck,
    # The proof leg (proofs/check.ps1): verify proofs/ColumnOps.fst and proofs/Pipeline.fst with the
    # pinned F*/Z3 and hold the committed oracle to a fresh extraction. Opt-in here because it
    # installs a prover; CI's proofs job runs it on every push. The oracle HOST (the Proofs.Oracle
    # differential family) needs no prover and runs in the ordinary suite below, always.
    [switch] $Proofs,
    # Phase 404 - the configuration the solution is built in and the main suite runs in. Debug stays
    # the default, so a contributor's command is unchanged; ci runs both, and publish-packages runs
    # `-Configuration Release` and then packs `--no-build` from that same output, so the bytes the
    # gate verified are the bytes that ship. A Release-only red (an optimiser-sensitive answer, as
    # the window law's NaN sign was) then shows on the commit that caused it, not on a tag push.
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Debug',
    # Lane selection (`full` runs the entire suite + Release clock leg; `selected` runs the Expecto
    # lists named in `-Manifest`, produced by tools/select-tests.ps1).
    [ValidateSet('full', 'selected')]
    [string] $Lane = 'full',
    [string] $Manifest = ''
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Set-Location $PSScriptRoot

function Fail-GateLeg([string] $Leg, [string] $Step, [int] $Code) {
    $exitCode = if ($Code -ne 0) { $Code } else { 1 }
    Write-Host "GATE-LEG $Leg passed=0 failed=1"
    Write-Host "== verify FAILED at: $Step (exit $exitCode)" -ForegroundColor Red
    exit $exitCode
}

$selectedUnits = @()
if ($Lane -eq 'selected') {
    if ([string]::IsNullOrWhiteSpace($Manifest) -or -not (Test-Path -LiteralPath $Manifest)) {
        Write-Host "==== verify: -Lane selected requires an existing -Manifest <file> (got: '$Manifest')" -ForegroundColor Red
        Fail-GateLeg 'manifest' 'selected manifest check' 1
    }
    $manifestObj = [System.IO.File]::ReadAllText($Manifest, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
    if ($null -ne $manifestObj.PSObject.Properties['forced']) {
        Write-Host "==== verify: selected manifest is FORCED ($($manifestObj.forced.rule): $($manifestObj.forced.path)) - run -Lane full instead" -ForegroundColor Red
        Fail-GateLeg 'manifest' 'selected manifest forced' 1
    }
    $selectedUnits = @(
        $manifestObj.units |
            ForEach-Object {
                $u = [string]$_.unit
                if ($u.StartsWith('Fuaran.Core.Compute.Tests/')) { $u.Substring('Fuaran.Core.Compute.Tests/'.Length) } else { $u }
            } |
            Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
            Select-Object -Unique
    )
    if ($selectedUnits.Count -eq 0) {
        Write-Host "==== verify: selected manifest at $Manifest names 0 units - refusing empty selected run" -ForegroundColor Red
        Fail-GateLeg 'manifest' 'selected manifest empty' 1
    }
}

# Seeded because `$LASTEXITCODE` is $null until a native command runs, and seeded GLOBALLY: a plain
# `$LASTEXITCODE = 0` creates a script-scope copy that shadows the global one whenever this script
# runs in a child scope (invoked with `&`), and every stage check below would then read a stale 0.
$global:LASTEXITCODE = 0
dotnet tool restore
if ($LASTEXITCODE -ne 0) { Fail-GateLeg 'tool-restore' 'dotnet tool restore' $LASTEXITCODE }
Write-Host 'GATE-LEG tool-restore passed=1 failed=0'

if (-not $SkipFormatCheck) {
    $global:LASTEXITCODE = 0
    dotnet fantomas --check src tests
    if ($LASTEXITCODE -ne 0) {
        Write-Host '==== verify: fantomas format-check FAILED (run ./run.ps1 to format)' -ForegroundColor Red
        Fail-GateLeg 'fantomas' 'fantomas format-check' $LASTEXITCODE
    }
    Write-Host 'GATE-LEG fantomas passed=1 failed=0'
}

# The publication boundary: this repository is public, and no tracked file may name anything a
# reader outside it cannot look up. Always run on both `full` and `selected` lanes.
$global:LASTEXITCODE = 0
pwsh -NoProfile -File ./gates/check-publication-boundary.ps1
if ($LASTEXITCODE -ne 0) {
    Write-Host '==== verify: the publication-boundary sweep FAILED' -ForegroundColor Red
    Fail-GateLeg 'publication-boundary' 'publication-boundary sweep' $LASTEXITCODE
}
Write-Host 'GATE-LEG publication-boundary passed=1 failed=0'

$buildTarget = if ($Lane -eq 'selected') { 'tests/Fuaran.Core.Compute.Tests/Fuaran.Core.Compute.Tests.fsproj' } else { 'Fuaran.Core.Compute.slnx' }
$global:LASTEXITCODE = 0
dotnet build $buildTarget --nologo -c $Configuration
if ($LASTEXITCODE -ne 0) { Fail-GateLeg 'build' "dotnet build $buildTarget" $LASTEXITCODE }
Write-Host 'GATE-LEG build passed=1 failed=0'

$testDll = Join-Path $PSScriptRoot "tests/Fuaran.Core.Compute.Tests/bin/$Configuration/net10.0/Fuaran.Core.Compute.Tests.dll"
if (-not (Test-Path -LiteralPath $testDll)) {
    Write-Host "==== verify: test dll not found at $testDll" -ForegroundColor Red
    Fail-GateLeg 'expecto' 'locate test dll' 1
}

if ($Lane -eq 'selected') {
    Write-Host "==== verify: selected lane running $($selectedUnits.Count) Expecto list(s) from $Manifest"
    $global:LASTEXITCODE = 0
    $listedAll = @(& dotnet $testDll --list-tests) | Where-Object { $_ -and $_ -notmatch '^\[' -and $_ -notmatch '<Expecto>' }
    if ($LASTEXITCODE -ne 0) { Fail-GateLeg 'expecto' 'list Expecto tests' $LASTEXITCODE }

    $matchedCases = [System.Collections.Generic.List[string]]::new()
    $fallbackUnits = [System.Collections.Generic.List[string]]::new()
    foreach ($u in $selectedUnits) {
        $hits = @(
            $listedAll | Where-Object {
                $_ -eq $u -or $_.StartsWith($u + '.', [System.StringComparison]::Ordinal)
            }
        )
        if ($hits.Count -gt 0) {
            foreach ($h in $hits) { $matchedCases.Add($h) }
        } else {
            $fallbackUnits.Add($u)
        }
    }

    $joinedLen = (($matchedCases | ForEach-Object { $_.Length + 3 }) | Measure-Object -Sum).Sum
    if ($fallbackUnits.Count -eq 0 -and $matchedCases.Count -gt 0 -and $joinedLen -lt 20000) {
        $global:LASTEXITCODE = 0
        & dotnet $testDll --run @($matchedCases.ToArray())
        if ($LASTEXITCODE -ne 0) { Fail-GateLeg 'expecto' 'Expecto selected suite' $LASTEXITCODE }
    } else {
        foreach ($u in $selectedUnits) {
            $global:LASTEXITCODE = 0
            $outLines = @(& dotnet $testDll --filter-test-list $u)
            $outLines | ForEach-Object { Write-Host $_ }
            if ($LASTEXITCODE -ne 0) { Fail-GateLeg 'expecto' "Expecto selected list '$u'" $LASTEXITCODE }
            if (@($outLines | Where-Object { $_ -match 'EXPECTO! 0 tests run' }).Count -gt 0) {
                Write-Host "==== verify: selected unit '$u' matched 0 Expecto tests" -ForegroundColor Red
                Fail-GateLeg 'expecto' "Expecto empty list '$u'" 1
            }
        }
    }
} else {
    $global:LASTEXITCODE = 0
    & dotnet $testDll
    if ($LASTEXITCODE -ne 0) { Fail-GateLeg 'expecto' 'Expecto main suite' $LASTEXITCODE }
}

# The clock leg (Phase 282): the cases whose claim is about TIME, alone in their own process after
# the main suite (which no longer contains them), each red only if red on three attempts. The leg
# fails if it ran fewer cases than its inventory, so a filter cannot pass it vacuously.
# Runs on `-Lane full`, or on `-Lane selected` whenever `Scaling` is among the selected lists.
$runClockLeg = ($Lane -ne 'selected') -or ($selectedUnits -contains 'Scaling')
if ($runClockLeg) {
    if ($Configuration -ne 'Release') {
        $global:LASTEXITCODE = 0
        dotnet build tests/Fuaran.Core.Compute.Tests -c Release --nologo
        if ($LASTEXITCODE -ne 0) { Fail-GateLeg 'clock-leg-build' 'dotnet build tests/Fuaran.Core.Compute.Tests -c Release' $LASTEXITCODE }
        Write-Host 'GATE-LEG clock-leg-build passed=1 failed=0'
    }
    $global:LASTEXITCODE = 0
    # Run the built assembly through the dotnet host, as gates/record-tick-baselines.ps1 does: the
    # baselines and ceilings the leg compares against were recorded that way. `dotnet run` starts the
    # build's apphost executable instead, which Windows can power-throttle where the dotnet host is
    # exempt (measured on Arm64: calibration 1.88x baseline through the apphost, 1.00x through the host).
    dotnet tests/Fuaran.Core.Compute.Tests/bin/Release/net10.0/Fuaran.Core.Compute.Tests.dll --clock-leg
    if ($LASTEXITCODE -eq 3) {
        # Phase 285: no verdict, not a red - a case found no unsaturated calibration window in its budget.
        Write-Host '==== verify: the clock leg reached NO VERDICT (machine saturated) - not a timing red; re-run when the machine is quieter' -ForegroundColor Yellow
        Fail-GateLeg 'clock-leg' 'clock leg (machine saturated)' 3
    }
    if ($LASTEXITCODE -ne 0) {
        Write-Host '==== verify: the clock leg FAILED (a timing case red on all three counted attempts, or cases missing)' -ForegroundColor Red
        Fail-GateLeg 'clock-leg' 'clock leg' $LASTEXITCODE
    }
    Write-Host 'GATE-LEG clock-leg passed=1 failed=0'
}

if ($Proofs) {
    $global:LASTEXITCODE = 0
    pwsh ./proofs/check.ps1 -Runs 3 -SkipOracleHost
    if ($LASTEXITCODE -ne 0) {
        Write-Host '==== verify: the proof leg FAILED (see proofs/README.md)' -ForegroundColor Red
        Fail-GateLeg 'proofs' 'proof leg' $LASTEXITCODE
    }
    Write-Host 'GATE-LEG proofs passed=1 failed=0'
}

$laneNote = if ($Lane -eq 'selected') { " [lane=selected, $($selectedUnits.Count) list(s)]" } else { '' }
Write-Host "==== verify: fuaran-core-compute green ($Configuration)$laneNote" -ForegroundColor Green
exit 0
