# Pack the six packages this repository produces into a local folder feed:
# Fuaran.Compute.DataFrame, Fuaran.Compute.ColumnOps, Fuaran.Compute.PipelineQuery,
# Fuaran.Compute.PipelineTree, Fuaran.Compute.DataFrame.Describe and Fuaran.Compute.Conformance, at
# the standing <Version> in
# Directory.Build.props, in dependency order. (The pinned mathematics and the geometric algebra are
# produced by repositories of their own since Phase 806, and the dataframe restores them by package.)
#
#   pwsh ./pack.ps1                 pack into ../../local-nuget-feed (the development loop's feed)
#   pwsh ./pack.ps1 -Feed <path>    pack elsewhere
#
# Releases do not come from here: a `v*` tag runs .github/workflows/publish-packages.yml.
#Requires -Version 7.0
[CmdletBinding()]
param(
    [string] $Feed = (Join-Path $PSScriptRoot '../../local-nuget-feed'),
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$global:LASTEXITCODE = 0

if (-not (Test-Path $Feed)) { New-Item -ItemType Directory -Force $Feed | Out-Null }
$Feed = (Resolve-Path $Feed).Path

$projects = @(
    'src/Fuaran.Compute.DataFrame/Fuaran.Compute.DataFrame.fsproj'
    'src/Fuaran.Compute.ColumnOps/Fuaran.Compute.ColumnOps.fsproj'
    'src/Fuaran.Compute.PipelineQuery/Fuaran.Compute.PipelineQuery.fsproj'
    'src/Fuaran.Compute.PipelineTree/Fuaran.Compute.PipelineTree.fsproj'
    'src/Fuaran.Compute.DataFrame.Describe/Fuaran.Compute.DataFrame.Describe.fsproj'
    'src/Fuaran.Compute.Conformance/Fuaran.Compute.Conformance.fsproj'
)

foreach ($project in $projects) {
    dotnet pack $project -c $Configuration -o $Feed --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "packed $($projects.Count) packages to $Feed"
exit 0
