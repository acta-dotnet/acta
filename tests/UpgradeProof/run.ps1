param(
    [Parameter(Mandatory)][string]$PreviousVersion,
    [ValidateSet('Sqlite', 'Postgres', 'SqlServer')][string]$Provider = 'Sqlite',
    [string]$Settings = "$PSScriptRoot/../Acta.runsettings"
)

# Upgrade proof: one small app built twice from packages alone, on the previous release from nuget.org and on what this tree
# packs. Program.cs holds the claims of each leg.
#
# Part 1, one process at a time: the previous release ends with work in flight, the packed build migrates and finishes that
# work, and the previous release then starts again on that database: its deploy changes nothing, and it runs one more job.
#
# Part 2, on a server, both at once: the migration is applied while the previous release's worker runs, each build claims
# jobs the other enqueued, and each worker is killed inside its bodies and the other finishes them.
#
# -Settings is a runsettings file whose connection string names the server. The proof drops and creates two databases of its
# own there, and leaves them, as it leaves .work, for a look at a run that failed.
$ErrorActionPreference = 'Stop'
$root = Resolve-Path "$PSScriptRoot/../.."
$Settings = Resolve-Path $Settings
$work = Join-Path $PSScriptRoot '.work'
$feed = Join-Path $work 'feed'
$background = @()

# Runs a leg to its end; the program itself bounds how long that takes.
function Invoke-Leg([string]$Build, [string]$Leg, [string]$Round) {
    dotnet "$work/$Build/bin/UpgradeProof/release/UpgradeProof.dll" $Leg $Provider $folder $Settings $Round
    if ($LASTEXITCODE -ne 0) { throw "upgrade proof failed: '$Leg' on the $Build build" }
}

function Start-Leg([string]$Build, [string]$Leg) {
    $log = Join-Path $folder "$Build-$Leg-$($background.Count + 1).log"
    $dll = "$work/$Build/bin/UpgradeProof/release/UpgradeProof.dll"
    $process = Start-Process dotnet -ArgumentList "`"$dll`" $Leg $Provider `"$folder`" `"$Settings`"" -NoNewWindow -PassThru `
        -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    # Without a handle taken while the process runs, its exit code is lost.
    $null = $process.Handle
    $script:background += [pscustomobject]@{ Process = $process; Log = $log; Name = "'$Leg' on the $Build build" }
    return $script:background[-1]
}

function Wait-Leg($Started) {
    if (-not $Started.Process.WaitForExit(180000)) { throw "upgrade proof failed: $($Started.Name) did not end" }
    Get-Content $Started.Log | Write-Host
    if ($Started.Process.ExitCode -ne 0) { throw "upgrade proof failed: $($Started.Name)" }
}

function Stop-Leg($Started) {
    if ($Started.Process.HasExited) { throw "upgrade proof failed: $($Started.Name) ended before it was killed" }
    $Started.Process.Kill()
    if (-not $Started.Process.WaitForExit(30000)) { throw "$($Started.Name) outlives its kill" }
    Get-Content $Started.Log | Write-Host
    Write-Host "killed: $($Started.Name)"
}

if (Test-Path $work) { Remove-Item -Recurse -Force $work }

# Acta packs the generator assembly from its Release output, so that is built first.
dotnet build "$root/src/Acta.Generators/Acta.Generators.csproj" -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw 'build failed: Acta.Generators' }
foreach ($project in @('Acta', 'Acta.Postgres', 'Acta.Sqlite', 'Acta.SqlServer')) {
    dotnet pack "$root/src/$project/$project.csproj" -c Release -o $feed --nologo
    if ($LASTEXITCODE -ne 0) { throw "pack failed: $project" }
}

# MinVer makes the packed version dynamic, so the app pins what the feed holds.
$currentVersion = (Get-Item "$feed/Acta.Sqlite.*.nupkg").BaseName -replace '^Acta\.Sqlite\.', ''
if (($currentVersion -replace '-.*') -eq $PreviousVersion) {
    throw "This tree packs as $currentVersion, the release given as -PreviousVersion: name the release before it, or run a tree that descends from the tag v$PreviousVersion."
}

foreach ($build in @(@('previous', $PreviousVersion), @('current', $currentVersion))) {
    dotnet build "$PSScriptRoot/UpgradeProof.csproj" -c Release --nologo --artifacts-path "$work/$($build[0])" `
        -p:ActaBuild=$($build[0]) -p:ActaPackageVersion=$($build[1])
    if ($LASTEXITCODE -ne 0) { throw "build failed: the app on Acta $($build[1])" }
}

try {
    Write-Host "UpgradeProof on ${Provider}: from $PreviousVersion to $currentVersion, one process at a time"
    $folder = (New-Item -ItemType Directory "$work/acta-upgrade-proof").FullName
    Invoke-Leg previous create
    Invoke-Leg previous start
    Invoke-Leg current finish
    Invoke-Leg previous after

    if ($Provider -ne 'Sqlite') {
        Write-Host "UpgradeProof on ${Provider}: from $PreviousVersion to $currentVersion, both at work"
        $folder = (New-Item -ItemType Directory "$work/acta-upgrade-proof-2").FullName
        Invoke-Leg previous create
        $published = Start-Leg previous worker
        $stream = Start-Leg previous stream
        Invoke-Leg current migrate
        Wait-Leg $stream

        $packed = Start-Leg current worker
        Invoke-Leg previous meet first
        Stop-Leg $published
        Invoke-Leg current take-over first

        $published = Start-Leg previous worker
        Invoke-Leg current meet second
        Stop-Leg $packed
        Invoke-Leg previous take-over second

        New-Item "$folder/stop-workers" | Out-Null
        Wait-Leg $published
    }
    Write-Host 'UpgradeProof: all green'
}
catch {
    foreach ($started in $background) {
        Write-Host "-- $($started.Name)"
        Get-Content $started.Log, "$($started.Log).err" | Write-Host
    }
    throw
}
finally {
    foreach ($started in $background | Where-Object { -not $_.Process.HasExited }) {
        $started.Process.Kill()
        $null = $started.Process.WaitForExit(30000)
    }
}
