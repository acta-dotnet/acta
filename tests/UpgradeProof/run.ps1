param([Parameter(Mandatory)][string]$PreviousVersion)

# Upgrade proof: one small app built twice from packages alone, on the previous release from nuget.org and on what this tree
# packs. The previous release writes a SQLite ledger and ends with work in flight, the packed build deploys over it and
# finishes that work, and the previous release then runs one more job on the same file. Program.cs holds the claims.
$ErrorActionPreference = 'Stop'
$root = Resolve-Path "$PSScriptRoot/../.."
$work = Join-Path $PSScriptRoot '.work'
$feed = Join-Path $work 'feed'
$ledger = Join-Path $work 'ledger'

if (Test-Path $work) { Remove-Item -Recurse -Force $work }
New-Item -ItemType Directory $ledger | Out-Null

# Acta packs the generator assembly from its Release output, so that is built first.
dotnet build "$root/src/Acta.Generators/Acta.Generators.csproj" -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw 'build failed: Acta.Generators' }
foreach ($project in @('Acta', 'Acta.Sqlite')) {
    dotnet pack "$root/src/$project/$project.csproj" -c Release -o $feed --nologo
    if ($LASTEXITCODE -ne 0) { throw "pack failed: $project" }
}

# MinVer makes the packed version dynamic, so the app pins what the feed holds.
$currentVersion = (Get-Item "$feed/Acta.Sqlite.*.nupkg").BaseName -replace '^Acta\.Sqlite\.', ''

foreach ($build in @(@('previous', $PreviousVersion), @('current', $currentVersion))) {
    dotnet build "$PSScriptRoot/UpgradeProof.csproj" -c Release --nologo --artifacts-path "$work/$($build[0])" `
        -p:ActaBuild=$($build[0]) -p:ActaPackageVersion=$($build[1])
    if ($LASTEXITCODE -ne 0) { throw "build failed: the app on Acta $($build[1])" }
}

Write-Host "UpgradeProof: from $PreviousVersion to $currentVersion"
foreach ($leg in @(@('previous', 'start'), @('current', 'finish'), @('previous', 'after'))) {
    dotnet "$work/$($leg[0])/bin/UpgradeProof/release/UpgradeProof.dll" $leg[1] $ledger
    if ($LASTEXITCODE -ne 0) { throw "upgrade proof failed: '$($leg[1])' on the $($leg[0]) build" }
}
Write-Host 'UpgradeProof: all green'
