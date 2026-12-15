#Requires -Version 7.0
# Selected-lane test selector for fuaran-core-compute.
#
# Implements the selected-lane manifest JSON contract:
#   pwsh -NoProfile -File tools/select-tests.ps1 --base <sha> --head <sha> [--declared <file>] --out <manifest>
#   pwsh -NoProfile -File tools/select-tests.ps1 --paths <file> [--declared <file>] --out <manifest>
#
# Deliberately omits [CmdletBinding()] / param() so PowerShell common parameters (-OutVariable / -OutBuffer)
# never collide with the `--out` CLI option.

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

# ---- Parse CLI arguments -------------------------------------------------------------------------
$baseSha = $null
$headSha = $null
$pathsFile = $null
$declaredFile = $null
$outFile = $null
$noBlastCap = $false

$i = 0
while ($i -lt $args.Count) {
    $tok = [string]$args[$i]
    switch ($tok) {
        '--base' {
            if ($i + 1 -ge $args.Count) { [Console]::Error.WriteLine('select-tests: --base requires a value'); exit 2 }
            $baseSha = [string]$args[$i + 1]; $i += 2
        }
        '--head' {
            if ($i + 1 -ge $args.Count) { [Console]::Error.WriteLine('select-tests: --head requires a value'); exit 2 }
            $headSha = [string]$args[$i + 1]; $i += 2
        }
        '--paths' {
            if ($i + 1 -ge $args.Count) { [Console]::Error.WriteLine('select-tests: --paths requires a value'); exit 2 }
            $pathsFile = [string]$args[$i + 1]; $i += 2
        }
        '--declared' {
            if ($i + 1 -ge $args.Count) { [Console]::Error.WriteLine('select-tests: --declared requires a value'); exit 2 }
            $declaredFile = [string]$args[$i + 1]; $i += 2
        }
        '--out' {
            if ($i + 1 -ge $args.Count) { [Console]::Error.WriteLine('select-tests: --out requires a value'); exit 2 }
            $outFile = [string]$args[$i + 1]; $i += 2
        }
        '--no-blast-cap' {
            $noBlastCap = $true; $i += 1
        }
        default {
            [Console]::Error.WriteLine("select-tests: unexpected argument '$tok'")
            exit 2
        }
    }
}

$isPathsMode = -not [string]::IsNullOrWhiteSpace($pathsFile)
$isDiffMode = (-not [string]::IsNullOrWhiteSpace($baseSha)) -or (-not [string]::IsNullOrWhiteSpace($headSha))

if ($isPathsMode -and $isDiffMode) {
    [Console]::Error.WriteLine('select-tests: pass either --base/--head or --paths, not both')
    exit 2
}
if (-not $isPathsMode -and (-not $baseSha -or -not $headSha)) {
    [Console]::Error.WriteLine('select-tests: require --base <sha> --head <sha> or --paths <file>')
    exit 2
}
if ([string]::IsNullOrWhiteSpace($outFile)) {
    [Console]::Error.WriteLine('select-tests: --out <manifest> is required')
    exit 2
}

$repoRoot = if (Test-Path (Join-Path (Get-Location).Path 'Fuaran.Core.Compute.slnx')) {
    (Resolve-Path (Get-Location).Path).Path
} else {
    (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
}

$commandText = 'pwsh -NoProfile -File tools/select-tests.ps1' + $(if ($args.Count -gt 0) { ' ' + ($args -join ' ') } else { '' })

# ---- Policy constants ----------------------------------------------------------------------------
# Build/toolchain files, shared test-runner infrastructure, Fable Node harnesses, proof files, and
# committed conformance vectors escalate directly to the full lane.
$forcingRules = @(
    '*.props',
    '**/*.props',
    '*.targets',
    '**/*.targets',
    '*.slnx',
    '**/*.slnx',
    '*.sln',
    '**/*.sln',
    '*.fsproj',
    '**/*.fsproj',
    '*.csproj',
    '**/*.csproj',
    '**/packages.lock.json',
    'global.json',
    'nuget.config',
    'NuGet.config',
    'NuGet.Config',
    '.config/**',
    '.editorconfig',
    '**/.editorconfig',
    '.fantomasignore',
    '.gitattributes',
    '.gitignore',
    '.github/**',
    'verify.ps1',
    'run.ps1',
    'pack.ps1',
    'gate-reads.json',
    'tools/**',
    'gates/**',
    'proofs/**',
    'proofs.json',
    'conformance/**',
    'benchmarks/Fuaran.Core.Compute.Benchmarks/**',
    'tests/Fuaran.Core.Compute.Tests/Program.fs',
    'tests/Fuaran.Core.Compute.Tests/KitColumn.fs',
    'tests/Fuaran.Core.Compute.Tests/KitRoster.fs',
    'tests/Fuaran.Core.Compute.Tests/Snapshots.fs',
    'tests/Fuaran.Core.Compute.Tests/ChildProcess.fs',
    'tests/Fuaran.Core.Compute.Tests/OwnedConformance.fs',
    'tests/Fuaran.Core.Compute.Tests/SiblingCorpus.fs',
    'tests/Fuaran.Core.Compute.Tests/Node/**',
    'tests/Fuaran.Core.Compute.Tests/LinearAlgebraNode/**'
)

$em = [string][char]0x2014

# Fast repository-wide census & boundary sweeps included in every selected run.
$alwaysLists = @(
    'Compute boundary',
    "gate-reads $em the record of what this repository's gate reads"
)

# Cross-package surface, wire, and proof-coverage checks included whenever any src/ package changes.
$packageContractLists = @(
    'Public surface',
    'Wire surface',
    'Package roster',
    'Proofs.Coverage'
)

# Direct test-file ownership per src/ package; transitive dependents are unioned dynamically from .fsproj edges.
$packageTestFiles = @{
    'Fuaran.Compute.Solvers'             = @('SolversTests.fs', 'GlmSolversTests.fs', 'LawVectorTests.fs')
    'Fuaran.Compute.Elementary'          = @('ElementaryTests.fs', 'SpecialTests.fs', 'LawVectorTests.fs')
    'Fuaran.Compute.Distributions'       = @('DistributionsTests.fs', 'PredictTests.fs', 'LawVectorTests.fs')
    'Fuaran.Compute.LinearAlgebra'       = @('LinearAlgebraTests.fs', 'LawVectorTests.fs')
    'Fuaran.Compute.Regression'          = @('RegressionTests.fs', 'FitTests.fs', 'FitFamiliesTests.fs', 'FitGeneralTests.fs', 'PredictTests.fs', 'GlmSolversTests.fs', 'LawVectorTests.fs')
    'Fuaran.Compute.GeometricAlgebra'    = @('GeometricAlgebraTests.fs', 'ConformalTests.fs', 'VersorTests.fs', 'SpecialisedProductTests.fs', 'LawVectorTests.fs')
    'Fuaran.Compute.GeometricAlgebraOps' = @('GeometricAlgebraOpsTests.fs', 'LawVectorTests.fs')
    'Fuaran.Compute.DataFrame'           = @(
        'DataFrameTests.fs', 'SyntaxTests.fs', 'ConcurrentPipelinesTests.fs', 'MorselHandOffTests.fs',
        'PooledLawTests.fs', 'DeltaTests.fs', 'IncrementalTests.fs', 'IncrementalCorpusTests.fs',
        'ScalingTests.fs', 'IncrementalTopNTests.fs', 'PlanTests.fs', 'DecimalTests.fs',
        'DecimalVectorTests.fs', 'DateCompareTests.fs', 'TimestampCompareTests.fs', 'DecimalStrandTests.fs',
        'DeriveTypingTests.fs', 'SchemaWalkReadsTests.fs', 'UnitPropagationTests.fs',
        'FunctionsAndCurvesTests.fs', 'KnotParamTests.fs', 'FitTests.fs', 'FitFamiliesTests.fs',
        'FitGeneralTests.fs', 'PredictTests.fs', 'SeededStepsTests.fs', 'WeightedAggregateTests.fs',
        'IncrementalGroupByTests.fs', 'IncrementalRefreshCostTests.fs', 'IncrementalStateCodecTests.fs',
        'IncrementalWindowTests.fs', 'PreparedEditRefreshTests.fs', 'PropagationCompositionTests.fs',
        'LawVectorTests.fs', 'ProofOracleTests.fs', 'ProofsLadderTests.fs'
    )
    'Fuaran.Compute.ColumnOps'           = @('ColumnOpsTests.fs', 'DecimalStrandTests.fs', 'ProofOracleTests.fs', 'ProofsLadderTests.fs')
    'Fuaran.Compute.PipelineQuery'       = @('PipelineQueryTests.fs', 'PipelineSpecTests.fs')
    'Fuaran.Compute.PipelineTree'        = @('PipelineTreeTests.fs', 'PooledLawTests.fs', 'LawVectorTests.fs')
    'Fuaran.Compute.Conformance'         = @('ConformanceFamiliesTests.fs', 'ConformanceVacuityTests.fs', 'WitnessTakingFamiliesTests.fs', 'SampleAdequacyTests.fs', 'UnitPropagationTests.fs')
}

# Shared vector / law modules inside tests/Fuaran.Core.Compute.Tests/ mapped to the test files that consume them.
$helperTestFiles = @{
    'TransformVectorSample.fs'     = @('DataFrameTests.fs', 'LawVectorTests.fs', 'SampleAdequacyTests.fs')
    'PipelineHashSample.fs'        = @('PooledLawTests.fs', 'PipelineSpecTests.fs')
    'PreparedResultLaw.fs'         = @('DataFrameTests.fs')
    'MorselHandOffLaw.fs'          = @('MorselHandOffTests.fs')
    'PipelineTreeVectors.fs'       = @('PipelineTreeTests.fs', 'PooledLawTests.fs', 'LawVectorTests.fs')
    'PooledLaw.fs'                 = @('PooledLawTests.fs')
    'DecimalVectorLaw.fs'          = @('DecimalVectorTests.fs', 'LawVectorTests.fs')
    'ElementaryVectors.fs'         = @('ElementaryTests.fs', 'SpecialTests.fs', 'LinearAlgebraTests.fs', 'LawVectorTests.fs')
    'SpecialVectors.fs'            = @('SpecialTests.fs', 'LinearAlgebraTests.fs', 'LawVectorTests.fs')
    'LinearAlgebraVectors.fs'      = @('LinearAlgebraTests.fs', 'RegressionTests.fs', 'LawVectorTests.fs')
    'SolversVectors.fs'            = @('SolversTests.fs', 'LinearAlgebraTests.fs', 'LawVectorTests.fs')
    'RegressionVectors.fs'         = @('RegressionTests.fs', 'LinearAlgebraTests.fs', 'LawVectorTests.fs')
    'DistributionsVectors.fs'      = @('DistributionsTests.fs', 'LinearAlgebraTests.fs', 'LawVectorTests.fs')
    'GeometricAlgebraVectors.fs'   = @('GeometricAlgebraTests.fs', 'GeometricAlgebraOpsTests.fs', 'LinearAlgebraTests.fs', 'LawVectorTests.fs')
    'GeometricAlgebraOpsVectors.fs'= @('GeometricAlgebraOpsTests.fs', 'LinearAlgebraTests.fs', 'LawVectorTests.fs')
    'LawVectorExport.fs'           = @('LawVectorTests.fs', 'ConformanceFamiliesTests.fs', 'SampleAdequacyTests.fs')
    'PipelineSpecCorpus.fs'        = @('PipelineSpecTests.fs', 'WireSurfaceTests.fs')
}

# Non-code documentation, baseline, and metadata files mapped to the Expecto lists that inspect them.
$derivedSpecMap = @(
    @{ spec = 'DECISIONS.md'; lists = @('Package roster') },
    @{ spec = 'docs/decisions/**'; lists = @('Package roster') },
    @{ spec = 'docs/releases/**'; lists = @('Package roster', 'Public surface', 'Wire surface') },
    @{ spec = 'STABILITY.md'; lists = @('Package roster', 'Conformance.Families') },
    @{ spec = 'README.md'; lists = @('Package roster', 'Proofs.Ladder') },
    @{ spec = 'fable-exclusions.json'; lists = @('Package roster') },
    @{ spec = 'api/**'; lists = @('Public surface', 'Wire surface', 'Proofs.Coverage') },
    @{ spec = 'copies.json'; lists = @('Package roster', 'Proofs.Ladder') },
    @{ spec = 'version-derives.json'; lists = @('Package roster') },
    @{ spec = 'CONTRIBUTING.md'; lists = @('Package roster') },
    @{ spec = 'CODE_OF_CONDUCT.md'; lists = @('Package roster') },
    @{ spec = 'SECURITY.md'; lists = @('Package roster') },
    @{ spec = 'docs/**'; lists = @('Package roster') },
    @{ spec = 'benchmarks/results/**'; lists = @('Package roster') }
)

# ---- Helpers -------------------------------------------------------------------------------------
function Normalize-RelPath([string]$p) {
    return $p.Trim().Replace('\', '/').Trim('/')
}

function Test-GlobMatch([string]$spec, [string]$path) {
    $s = Normalize-RelPath $spec
    $p = Normalize-RelPath $path
    if (-not $s -or -not $p) { return $false }
    if (-not $s.Contains('*')) {
        return ($p -eq $s -or $p.StartsWith($s + '/', [System.StringComparison]::Ordinal))
    }
    $sentinel = [string][char]0
    $pattern = [regex]::Escape($s).Replace('\*\*', $sentinel).Replace('\*', '[^/]*').Replace($sentinel, '.*')
    return [regex]::IsMatch($p, "^$pattern$")
}

function Write-ManifestJson {
    param(
        [string]$OutPath,
        [string]$Base,
        [string]$Head,
        [object[]]$Units,
        [string[]]$Skipped,
        [string[]]$ForcingChecked,
        [hashtable]$Forced,
        [string]$Command
    )
    $parent = Split-Path -Parent $OutPath
    if ($parent -and -not (Test-Path -LiteralPath $parent)) {
        [void](New-Item -ItemType Directory -Force -Path $parent)
    }

    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    $nl = "`n"
    $sb = [System.Text.StringBuilder]::new()
    [void]$sb.Append("{$nl")
    [void]$sb.Append('  "base": ').Append((ConvertTo-Json -Compress $Base)).Append(",$nl")
    [void]$sb.Append('  "head": ').Append((ConvertTo-Json -Compress $Head)).Append(",$nl")

    if ($Units.Count -eq 0) {
        [void]$sb.Append("  `"units`": [],$nl")
    } else {
        [void]$sb.Append("  `"units`": [$nl")
        for ($uIdx = 0; $uIdx -lt $Units.Count; $uIdx++) {
            $u = $Units[$uIdx]
            $comma = if ($uIdx + 1 -lt $Units.Count) { ',' } else { '' }
            $uJson = ConvertTo-Json -Compress ([string]$u.unit)
            $sJson = ConvertTo-Json -Compress ([string]$u.source)
            [void]$sb.Append("    { `"unit`": $uJson, `"source`": $sJson }$comma$nl")
        }
        [void]$sb.Append("  ],$nl")
    }

    if ($Skipped.Count -eq 0) {
        [void]$sb.Append("  `"skipped`": [],$nl")
    } else {
        [void]$sb.Append("  `"skipped`": [$nl")
        for ($kIdx = 0; $kIdx -lt $Skipped.Count; $kIdx++) {
            $comma = if ($kIdx + 1 -lt $Skipped.Count) { ',' } else { '' }
            $kJson = ConvertTo-Json -Compress ([string]$Skipped[$kIdx])
            [void]$sb.Append("    $kJson$comma$nl")
        }
        [void]$sb.Append("  ],$nl")
    }

    if ($ForcingChecked.Count -eq 0) {
        [void]$sb.Append("  `"forcingChecked`": [],$nl")
    } else {
        [void]$sb.Append("  `"forcingChecked`": [$nl")
        for ($fIdx = 0; $fIdx -lt $ForcingChecked.Count; $fIdx++) {
            $comma = if ($fIdx + 1 -lt $ForcingChecked.Count) { ',' } else { '' }
            $fJson = ConvertTo-Json -Compress ([string]$ForcingChecked[$fIdx])
            [void]$sb.Append("    $fJson$comma$nl")
        }
        [void]$sb.Append("  ],$nl")
    }

    if ($null -ne $Forced) {
        $rJson = ConvertTo-Json -Compress ([string]$Forced.rule)
        $pJson = ConvertTo-Json -Compress ([string]$Forced.path)
        [void]$sb.Append("  `"forced`": { `"rule`": $rJson, `"path`": $pJson },$nl")
    }

    [void]$sb.Append('  "command": ').Append((ConvertTo-Json -Compress $Command)).Append($nl)
    [void]$sb.Append("}$nl")

    [System.IO.File]::WriteAllText($OutPath, $sb.ToString(), $utf8NoBom)
}

$directTestsPat = [regex]::new(
    '(?s)\[<Tests>\]\s*let\s+(?:rec\s+)?(?:private\s+|internal\s+)?(\w+)[^=\r\n]*=\s*(?:(?:testSequenced(?:Group\s+"[^"]*")?)\s*(?:<\|>|<\|)?\s*\(?\s*)*(?:testList|testLabel|testCase|test)\s+"((?:[^"\\]|\\.)*)"',
    [System.Text.RegularExpressions.RegexOptions]::Compiled
)

function Get-TestFileMap([string]$root) {
    $fileToLists = @{}
    $allLists = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    foreach ($u in $alwaysLists) { [void]$allLists.Add($u) }
    foreach ($u in $packageContractLists) { [void]$allLists.Add($u) }
    foreach ($entry in $derivedSpecMap) {
        foreach ($u in $entry.lists) { [void]$allLists.Add($u) }
    }

    $testDir = Join-Path $root 'tests/Fuaran.Core.Compute.Tests'
    if (Test-Path -LiteralPath $testDir) {
        foreach ($f in (Get-ChildItem -LiteralPath $testDir -Filter '*.fs')) {
            $text = [System.IO.File]::ReadAllText($f.FullName, [System.Text.Encoding]::UTF8)
            $lists = [System.Collections.Generic.List[string]]::new()
            foreach ($m in $directTestsPat.Matches($text)) {
                $raw = $m.Groups[2].Value -replace '\\"', '"' -replace '\\\\', '\'
                if ($raw) {
                    $lists.Add($raw)
                    [void]$allLists.Add($raw)
                }
            }
            $fileToLists[$f.Name] = $lists.ToArray()
        }
    }
    return @{
        FileToLists = $fileToLists
        AllLists    = @($allLists | Sort-Object)
    }
}

function Get-DownstreamPackages([string]$root) {
    $dependents = @{}
    $srcDir = Join-Path $root 'src'
    if (Test-Path -LiteralPath $srcDir) {
        foreach ($proj in (Get-ChildItem -LiteralPath $srcDir -Recurse -Filter '*.fsproj')) {
            $pkg = $proj.BaseName
            if (-not $dependents.ContainsKey($pkg)) {
                $dependents[$pkg] = [System.Collections.Generic.List[string]]::new()
            }
            [xml]$xml = [System.IO.File]::ReadAllText($proj.FullName, [System.Text.Encoding]::UTF8)
            $refs = @($xml.Project.ItemGroup.ProjectReference.Include | Where-Object { $_ })
            foreach ($r in $refs) {
                $targetPkg = [System.IO.Path]::GetFileNameWithoutExtension([string]$r)
                if (-not $dependents.ContainsKey($targetPkg)) {
                    $dependents[$targetPkg] = [System.Collections.Generic.List[string]]::new()
                }
                $dependents[$targetPkg].Add($pkg)
            }
        }
    }

    $closure = @{}
    foreach ($pkg in $dependents.Keys) {
        $visited = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
        $queue = [System.Collections.Generic.Queue[string]]::new()
        [void]$visited.Add($pkg)
        $queue.Enqueue($pkg)
        while ($queue.Count -gt 0) {
            $cur = $queue.Dequeue()
            if ($dependents.ContainsKey($cur)) {
                foreach ($nxt in $dependents[$cur]) {
                    if ($visited.Add($nxt)) { $queue.Enqueue($nxt) }
                }
            }
        }
        $closure[$pkg] = @($visited)
    }
    return $closure
}

# ---- Step 1: Resolve changed paths & declared units ----------------------------------------------
$changedPaths = @()
if ($isPathsMode) {
    if (-not (Test-Path -LiteralPath $pathsFile)) {
        [Console]::Error.WriteLine("select-tests: --paths file not found: $pathsFile")
        exit 1
    }
    $changedPaths = @(
        [System.IO.File]::ReadAllLines($pathsFile, [System.Text.Encoding]::UTF8) |
            ForEach-Object { Normalize-RelPath $_ } |
            Where-Object { $_ -ne '' } |
            Select-Object -Unique
    )
    $manifestBase = 'paths'
    $manifestHead = 'paths'
} else {
    $gitOut = & git -C $repoRoot diff --name-only "$baseSha..$headSha" 2>&1
    if ($LASTEXITCODE -ne 0) {
        [Console]::Error.WriteLine("select-tests: git diff --name-only $baseSha..$headSha failed: $($gitOut -join ' ')")
        exit 1
    }
    $changedPaths = @(
        $gitOut |
            ForEach-Object { Normalize-RelPath ([string]$_) } |
            Where-Object { $_ -ne '' } |
            Select-Object -Unique
    )
    $manifestBase = $baseSha
    $manifestHead = $headSha
}

$declaredUnits = @()
if (-not [string]::IsNullOrWhiteSpace($declaredFile) -and (Test-Path -LiteralPath $declaredFile)) {
    $declaredUnits = @(
        [System.IO.File]::ReadAllLines($declaredFile, [System.Text.Encoding]::UTF8) |
            ForEach-Object { $_.Trim() } |
            Where-Object { $_ -ne '' } |
            Select-Object -Unique
    )
}

# ---- Step 2: Check forcing rules first (fast exit) -----------------------------------------------
$forcingChecked = @($forcingRules)
if (-not $noBlastCap) { $forcingChecked += 'blast-radius >= 50%' }

foreach ($rule in $forcingRules) {
    foreach ($p in $changedPaths) {
        if (Test-GlobMatch $rule $p) {
            Write-ManifestJson $outFile $manifestBase $manifestHead @() @() $forcingChecked @{ rule = $rule; path = $p } $commandText
            exit 0
        }
    }
}

# ---- Step 3: Derive units from src/ package graph, test files, and non-code specs ----------------
$testMap = Get-TestFileMap $repoRoot
$fileToLists = $testMap.FileToLists
$knownNames = $testMap.AllLists
$pkgClosure = Get-DownstreamPackages $repoRoot

$unitSource = [ordered]@{}

foreach ($d in $declaredUnits) {
    if (-not $unitSource.Contains($d)) { $unitSource[$d] = 'declared' }
}

foreach ($p in $changedPaths) {
    $matchedAny = $false

    if ($p -match '^src/([^/]+)/') {
        $pkg = $Matches[1]
        if ($pkgClosure.ContainsKey($pkg)) {
            $matchedAny = $true
            foreach ($u in $packageContractLists) {
                if (-not $unitSource.Contains($u)) { $unitSource[$u] = 'derived' }
            }
            foreach ($depPkg in $pkgClosure[$pkg]) {
                if ($packageTestFiles.ContainsKey($depPkg)) {
                    foreach ($tf in $packageTestFiles[$depPkg]) {
                        if ($fileToLists.ContainsKey($tf)) {
                            foreach ($u in $fileToLists[$tf]) {
                                if (-not $unitSource.Contains($u)) { $unitSource[$u] = 'derived' }
                            }
                        }
                    }
                }
            }
        } else {
            Write-ManifestJson $outFile $manifestBase $manifestHead @() @() $forcingChecked @{ rule = 'unmapped-src-package'; path = $p } $commandText
            exit 0
        }
    }
    elseif ($p -match '^tests/Fuaran\.Core\.Compute\.Tests/([^/]+\.fs)$') {
        $tfName = $Matches[1]
        if ($helperTestFiles.ContainsKey($tfName)) {
            $matchedAny = $true
            foreach ($consumerTf in $helperTestFiles[$tfName]) {
                if ($fileToLists.ContainsKey($consumerTf)) {
                    foreach ($u in $fileToLists[$consumerTf]) {
                        if (-not $unitSource.Contains($u)) { $unitSource[$u] = 'derived' }
                    }
                }
            }
        }
        elseif ($fileToLists.ContainsKey($tfName) -and $fileToLists[$tfName].Count -gt 0) {
            $matchedAny = $true
            foreach ($u in $fileToLists[$tfName]) {
                if (-not $unitSource.Contains($u)) { $unitSource[$u] = 'derived' }
            }
        }
        else {
            Write-ManifestJson $outFile $manifestBase $manifestHead @() @() $forcingChecked @{ rule = 'unmapped-test-source'; path = $p } $commandText
            exit 0
        }
    }
    else {
        foreach ($entry in $derivedSpecMap) {
            if (Test-GlobMatch $entry.spec $p) {
                $matchedAny = $true
                foreach ($u in $entry.lists) {
                    if (-not $unitSource.Contains($u)) { $unitSource[$u] = 'derived' }
                }
            }
        }
    }

    if (-not $matchedAny) {
        # Any unrecognised file outside known doc/source/test locations escalates conservatively to full.
        Write-ManifestJson $outFile $manifestBase $manifestHead @() @() $forcingChecked @{ rule = 'unmapped-path'; path = $p } $commandText
        exit 0
    }
}

foreach ($u in $alwaysLists) {
    if (-not $unitSource.Contains($u)) { $unitSource[$u] = 'always' }
}

# ---- Step 4: Blast-radius guard ------------------------------------------------------------------
if (-not $noBlastCap -and $knownNames.Count -gt 0 -and ($unitSource.Count * 2 -ge $knownNames.Count)) {
    $firstPath = if ($changedPaths.Count -gt 0) { $changedPaths[0] } else { '(selection)' }
    Write-ManifestJson $outFile $manifestBase $manifestHead @() @() $forcingChecked @{ rule = 'blast-radius >= 50%'; path = $firstPath } $commandText
    exit 0
}

# ---- Step 5: Emit manifest JSON ------------------------------------------------------------------
$selectedSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
$unitsArr = [System.Collections.Generic.List[object]]::new()
foreach ($k in $unitSource.Keys) {
    [void]$selectedSet.Add($k)
    $unitsArr.Add([ordered]@{ unit = $k; source = $unitSource[$k] })
}

$skippedArr = @(
    $knownNames |
        Where-Object { -not $selectedSet.Contains($_) } |
        Sort-Object
)

Write-ManifestJson $outFile $manifestBase $manifestHead $unitsArr.ToArray() $skippedArr $forcingChecked $null $commandText
exit 0
