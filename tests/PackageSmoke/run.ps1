param(
    [string]$ExistingFeed = '',
    [string]$Framework = 'net10.0'
)

# Pack-and-consume smoke: builds and runs the standalone Smoke consumer from packages only. By
# default it packs each provider chain to a local feed; CI can pass -ExistingFeed to consume the
# packages already produced by the preceding pack step. Proves a single provider PackageReference
# delivers the runtime, the [Job] source generator, and the ACTA analyzers - no project references.
# Repeats the consume for every provider so each shippable provider package is proven self-contained.
# -Framework builds the consumer for a later framework than the packages target, on an SDK that has it.
$ErrorActionPreference = 'Stop'
$root = Resolve-Path "$PSScriptRoot/../.."
$feed = Join-Path $PSScriptRoot 'feed'

# The providers differ only in their native data-access dependency, and a provider leg never opens a
# connection. The Acta.Testing leg further down is the one that runs a job, on a SQLite file.
$providers = @('Acta.Postgres', 'Acta.Sqlite', 'Acta.SqlServer')

foreach ($stale in @(
        $feed,
        "$PSScriptRoot/.packages",
        "$PSScriptRoot/Smoke/bin",
        "$PSScriptRoot/Smoke/obj",
        "$PSScriptRoot/SmokeCpm/bin",
        "$PSScriptRoot/SmokeCpm/obj")) {
    if (Test-Path $stale) { Remove-Item -Recurse -Force $stale }
}

if ($ExistingFeed) {
    $existingFeedPath = Resolve-Path $ExistingFeed
    New-Item -ItemType Directory -Force $feed | Out-Null
    Copy-Item (Join-Path $existingFeedPath '*.nupkg') -Destination $feed
}
else {
    # Acta packs the generator DLL from src/Acta.Generators/bin/$Configuration; build it
    # first so the pack never picks up a stale or missing assembly.
    dotnet build "$root/src/Acta.Generators/Acta.Generators.csproj" -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'build failed: Acta.Generators' }

    # Testing, AspNetCore, and EntityFrameworkCore are packed here and consumed below; Acta.Dashboard needs
    # Node-built dashboard assets so it is only consumed when an existing feed (CI) already contains it.
    foreach ($project in @('Acta', 'Acta.Testing', 'Acta.AspNetCore', 'Acta.EntityFrameworkCore') + $providers) {
        dotnet pack "$root/src/$project/$project.csproj" -c Release -o $feed --nologo
        if ($LASTEXITCODE -ne 0) { throw "pack failed: $project" }
    }
}

# Floors only, by policy. An upper bound in a nuspec is a fake lock - NuGet reports a violated range as
# the NU1608 warning, not an error - so bounds would cost every host app its freedom to manage its own
# driver version while locking nothing. A major Acta was not certified on is reported by the driver-major
# check at provider bootstrap, one warning naming both versions. Do not "fix" this openness by adding bounds.
#
# Bracket notation is the form that carries an explicit upper bound: "[1.0,)" is still a floor, while
# "[1.0]" (exact pin), "[1.0,2.0)" and "(,2.0]" are not.
#
# A floating floor bounds without brackets. NuGet.Versioning parses "1.*" as "[1.*, )" and reports no
# upper bound, but FindBestMatch never leaves the prefix: offered 1.9.9 and 3.1.0 it resolves 1.9.9.
# That is the ceiling this policy is about - the host app is held on the 1.x line by our nuspec - so a
# wildcard floor counts as bounded here whether or not it is written in brackets. Bare "*" is the one
# wildcard that floats to anything and locks nothing.
function Test-UpperBoundedRange {
    param([string]$Range)
    $value = "$Range".Trim()
    if (-not $value) { return $false }
    if ($value -match '^[\[\(](.*)[\]\)]$') {
        $bounds = $Matches[1] -split ',', 2
        if ($bounds.Count -eq 1 -or [bool]$bounds[1].Trim()) { return $true }
        $floor = $bounds[0]
    }
    else { $floor = $value }
    $floor = $floor.Trim()
    return $floor -ne '*' -and $floor.Contains('*')
}

# Proven before it is trusted: the gate below is only as good as this classifier, and a silently
# broken one would pass every package forever without anyone noticing it had stopped looking.
foreach ($case in @(
        @{ Range = '10.0.3'; Bounded = $false },
        @{ Range = '[1.0,)'; Bounded = $false },
        @{ Range = '[1.0.0, )'; Bounded = $false },
        @{ Range = '[1.0]'; Bounded = $true },
        @{ Range = '[1.0,2.0)'; Bounded = $true },
        @{ Range = '(,2.0]'; Bounded = $true },
        @{ Range = '(1.0,2.0)'; Bounded = $true },
        @{ Range = '1.*'; Bounded = $true },
        @{ Range = '1.2.*'; Bounded = $true },
        @{ Range = '1.0.0-*'; Bounded = $true },
        @{ Range = '[1.0,2.*)'; Bounded = $true },
        @{ Range = '[1.*,)'; Bounded = $true },
        @{ Range = '*'; Bounded = $false },
        @{ Range = ' * '; Bounded = $false },
        @{ Range = '[*,)'; Bounded = $false },
        @{ Range = ''; Bounded = $false })) {
    $actual = Test-UpperBoundedRange $case.Range
    if ($actual -ne $case.Bounded) {
        throw "upper-bound classifier self-test failed: '$($case.Range)' classified as bounded=$actual, expected $($case.Bounded)"
    }
}

# The minimum each dependency must declare: the Floor its pin names, or its Version where it names none.
$floors = @{}
foreach ($pin in ([xml](Get-Content "$root/Directory.Packages.props" -Raw)).SelectNodes('//PackageVersion[@Include]')) {
    $floors[$pin.Include] = if ($pin.Floor) { $pin.Floor } else { $pin.Version }
}

# Metadata gate: every packed nupkg must carry the shared NuGet metadata and a MinVer tag-derived
# version. The release checklist in CONTRIBUTING.md relies on this check.
Add-Type -AssemblyName System.IO.Compression.FileSystem
foreach ($package in Get-ChildItem $feed -Filter '*.nupkg') {
    $zip = [System.IO.Compression.ZipFile]::OpenRead($package.FullName)
    try {
        $entries = $zip.Entries | ForEach-Object { $_.FullName }
        $nuspecEntry = $zip.Entries | Where-Object { $_.FullName -match '^[^/]+\.nuspec$' }
        $reader = New-Object System.IO.StreamReader($nuspecEntry.Open())
        try { [xml]$nuspec = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $meta = $nuspec.package.metadata

        $failures = @()
        if (-not $meta.description) { $failures += 'missing description' }
        if ($meta.license.'#text' -ne 'Apache-2.0') { $failures += "license '$($meta.license.'#text')' is not Apache-2.0" }
        if ($meta.repository.url -ne 'https://github.com/acta-dotnet/acta') { $failures += "repository url '$($meta.repository.url)'" }
        if (-not $meta.readme -or $entries -notcontains $meta.readme) { $failures += 'readme not declared or not packed' }
        else {
            $readmeReader = New-Object System.IO.StreamReader(($zip.Entries | Where-Object { $_.FullName -eq $meta.readme }).Open())
            try { $readme = $readmeReader.ReadToEnd() } finally { $readmeReader.Dispose() }
            # nuget.org gives a relative link an empty address.
            if ($readme -match '\]\((?!https?://|#|mailto:)') { $failures += 'readme holds a relative link, which nuget.org shows dead' }
        }
        if ($meta.version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { $failures += "version '$($meta.version)' is not a MinVer semver" }
        # Repo-internal assemblies (Acta.Generators.Internal, Acta.SchemaModel) must never ship in any package or nuspec; Acta itself must pack Acta.Generators.dll.
        if ($entries | Where-Object { $_ -like '*Acta.Generators.Internal*' }) {
            $failures += 'Acta.Generators.Internal assembly leaked into package'
        }
        if ($nuspec.OuterXml -match 'Acta\.Generators\.Internal') {
            $failures += 'Acta.Generators.Internal referenced in nuspec'
        }
        if ($entries | Where-Object { $_ -like '*Acta.SchemaModel*' }) {
            $failures += 'Acta.SchemaModel assembly leaked into package'
        }
        if ($nuspec.OuterXml -match 'Acta\.SchemaModel') {
            $failures += 'Acta.SchemaModel referenced in nuspec'
        }
        if ($package.Name -match '^Acta\.\d' -and $entries -notcontains 'analyzers/dotnet/cs/Acta.Generators.dll') {
            $failures += 'analyzers/dotnet/cs/Acta.Generators.dll missing from Acta package'
        }
        # Every package carries the SBOM of this very build: it names the package as the nuspec does, and the
        # dependency check below looks each dependency up in it.
        $sbom = $null
        $sbomEntry = $zip.Entries | Where-Object { $_.FullName -eq '_manifest/spdx_2.2/manifest.spdx.json' }
        if (-not $sbomEntry) { $failures += 'SBOM not packed' }
        else {
            $sbomReader = New-Object System.IO.StreamReader($sbomEntry.Open())
            try { $sbom = $sbomReader.ReadToEnd() | ConvertFrom-Json } finally { $sbomReader.Dispose() }
            $described = $sbom.packages | Where-Object { $_.SPDXID -eq 'SPDXRef-RootPackage' }
            if ($described.name -ne $meta.id -or $described.versionInfo -ne $meta.version) {
                $failures += "SBOM describes $($described.name) $($described.versionInfo)"
            }
        }
        # The dashboard bundles open-source components; the notices generated from the bundle ship at
        # the package root and must name the packages known to survive minification. The API package
        # bundles none, so it carries no notices file.
        if ($package.Name -like 'Acta.AspNetCore.*' -and $entries -contains 'THIRD-PARTY-NOTICES.txt') {
            $failures += 'THIRD-PARTY-NOTICES.txt packed into the API package'
        }
        if ($package.Name -like 'Acta.Dashboard.*') {
            $noticesEntry = $zip.Entries | Where-Object { $_.FullName -eq 'THIRD-PARTY-NOTICES.txt' }
            if (-not $noticesEntry) { $failures += 'THIRD-PARTY-NOTICES.txt not packed' }
            else {
                $noticesReader = New-Object System.IO.StreamReader($noticesEntry.Open())
                try { $notices = $noticesReader.ReadToEnd() } finally { $noticesReader.Dispose() }
                foreach ($bundled in @('svelte', '@tanstack/query-core', '@tanstack/svelte-query', 'clsx')) {
                    if ($notices -notmatch [regex]::Escape($bundled)) { $failures += "THIRD-PARTY-NOTICES.txt does not name $bundled" }
                }
                foreach ($removed in @('@tanstack/svelte-virtual', '@tanstack/virtual-core')) {
                    if ($notices -match [regex]::Escape($removed)) { $failures += "THIRD-PARTY-NOTICES.txt unexpectedly names removed $removed" }
                }
                # The SBOM's npm packages are the bundled ones, version for version, as each notice is headed.
                $noticed = ([regex]::Matches($notices, '(?m)^-{80}\n(.+)$') | ForEach-Object { $_.Groups[1].Value } | Sort-Object) -join ', '
                $listed = ($sbom.packages | Where-Object { $_.externalRefs.referenceLocator -like 'pkg:npm/*' } |
                        ForEach-Object { "$($_.name) $($_.versionInfo)" } | Sort-Object) -join ', '
                if (-not $listed -or $listed -ne $noticed) { $failures += "SBOM lists the npm packages '$listed', and the notices name '$noticed'" }
            }
        }

        # Dependencies are floors and nothing else (see Test-UpperBoundedRange above for why, and for
        # the self-test that keeps this accurate), and each is the floor its pin names: a package that
        # declares the version the repository runs on would raise every application to it. Group-agnostic,
        # so every target-framework group of every shipped package is covered.
        foreach ($dependency in $nuspec.SelectNodes('//*[local-name()="dependency"]')) {
            if (Test-UpperBoundedRange $dependency.version) {
                $failures += "dependency $($dependency.id) declares the upper-bounded range '$($dependency.version)'"
            }
            $floor = if ($dependency.id -match '^Acta(\.|$)') { $meta.version } else { $floors[$dependency.id] }
            if ($dependency.version -ne $floor) {
                $failures += "$($dependency.ParentNode.targetFramework) dependency $($dependency.id) declares '$($dependency.version)', not its floor '$floor'"
            }
            if ($sbom -and -not ($sbom.packages | Where-Object { $_.name -eq $dependency.id -and $_.versionInfo -eq $dependency.version })) {
                $failures += "SBOM does not list dependency $($dependency.id) $($dependency.version)"
            }
        }

        if ($failures) { throw "package metadata failed for $($package.Name): $($failures -join '; ')" }
    }
    finally { $zip.Dispose() }
}
Write-Host "PackageSmoke: metadata and SBOM verified for $((Get-ChildItem $feed -Filter '*.nupkg').Count) packages"

# A private packages folder for the consumer only: the freshly packed version must never be shadowed
# by an immutable copy in the user/machine global cache (NUGET_PACKAGES outranks nuget.config).
$savedPackagesFolder = $env:NUGET_PACKAGES
$env:NUGET_PACKAGES = Join-Path $PSScriptRoot '.packages'
try {
    foreach ($provider in $providers) {
        # MinVer makes the packed version dynamic, so the consumer pins exactly what was just produced.
        # The $feed wipe above guarantees a single package per provider.
        $packages = @(Get-ChildItem $feed -Filter "$provider.*.nupkg")
        if ($packages.Count -ne 1) { throw "expected exactly one $provider package, found $($packages.Count)" }
        $version = $packages[0].BaseName -replace ('^' + [regex]::Escape($provider) + '\.'), ''

        # A fresh obj/bin per provider so the previous provider's restore graph never leaks in.
        foreach ($stale in @("$PSScriptRoot/Smoke/bin", "$PSScriptRoot/Smoke/obj")) {
            if (Test-Path $stale) { Remove-Item -Recurse -Force $stale }
        }

        Write-Host "PackageSmoke: consuming $provider $version"
        dotnet run --project "$PSScriptRoot/Smoke/Smoke.csproj" -c Release --nologo `
            -p:ActaPackageVersion=$version -p:ActaProvider=$provider -p:ConsumerFramework=$Framework
        if ($LASTEXITCODE -ne 0) { throw "package smoke failed: $provider" }
    }

    # Central Package Management leg: the same consumer sources, built by a host that manages its own
    # package versions centrally - including the ADO driver Acta depends on transitively, pinned by the
    # host and referenced directly alongside the provider package. That is the coexistence claim the
    # open dependency floors make, so it is proven rather than asserted.
    foreach ($provider in $providers) {
        $packages = @(Get-ChildItem $feed -Filter "$provider.*.nupkg")
        if ($packages.Count -ne 1) { throw "expected exactly one $provider package, found $($packages.Count)" }
        $version = $packages[0].BaseName -replace ('^' + [regex]::Escape($provider) + '\.'), ''

        foreach ($stale in @("$PSScriptRoot/SmokeCpm/bin", "$PSScriptRoot/SmokeCpm/obj")) {
            if (Test-Path $stale) { Remove-Item -Recurse -Force $stale }
        }

        Write-Host "PackageSmoke: consuming $provider $version under central package management"
        dotnet run --project "$PSScriptRoot/SmokeCpm/SmokeCpm.csproj" -c Release --nologo `
            -p:ActaPackageVersion=$version -p:ActaProvider=$provider -p:ConsumerFramework=$Framework
        if ($LASTEXITCODE -ne 0) { throw "package smoke (central package management) failed: $provider" }
    }

    # Non-provider packages, each layered once on the cheapest provider (Sqlite) so their dependency
    # graphs are consume-proven from the feed too. Dashboard only exists in a CI-produced feed.
    $extras = @('Acta.Testing', 'Acta.AspNetCore', 'Acta.EntityFrameworkCore')
    if (Get-ChildItem $feed -Filter 'Acta.Dashboard.*.nupkg' -ErrorAction SilentlyContinue) { $extras += 'Acta.Dashboard' }
    foreach ($extra in $extras) {
        $packages = @(Get-ChildItem $feed -Filter "$extra.*.nupkg")
        if ($packages.Count -ne 1) { throw "expected exactly one $extra package, found $($packages.Count)" }
        $version = $packages[0].BaseName -replace ('^' + [regex]::Escape($extra) + '\.'), ''

        foreach ($stale in @("$PSScriptRoot/Smoke/bin", "$PSScriptRoot/Smoke/obj")) {
            if (Test-Path $stale) { Remove-Item -Recurse -Force $stale }
        }

        Write-Host "PackageSmoke: consuming $extra $version (on Acta.Sqlite)"
        dotnet run --project "$PSScriptRoot/Smoke/Smoke.csproj" -c Release --nologo `
            -p:ActaPackageVersion=$version -p:ActaProvider=Acta.Sqlite -p:ActaExtra=$extra -p:ConsumerFramework=$Framework
        if ($LASTEXITCODE -ne 0) { throw "package smoke failed: $extra" }
    }
}
finally {
    $env:NUGET_PACKAGES = $savedPackagesFolder
}
Write-Host 'PackageSmoke: all green'
