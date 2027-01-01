#!/usr/bin/env bash
# The candidate's checks (CONTRIBUTING.md, "Releasing"), one after another, on the tree this script is in:
#   tools/releasing/checklist.sh <folder> <previous-version> [<older-version>...]
# <folder> takes one log per step and exits.txt, the verdict: a line per step with its exit code, seconds and test counts.
# A step that fails does not stop the ones after it, so one run shows every failure. It exits 1 when any step failed.
# It needs Docker, PowerShell 7 and Node, starts the Compose servers, and makes CockroachDB and YugabyteDB anew.
set -u
export MSBUILDDISABLENODEREUSE=1
G=${1:?a folder for the logs and exits.txt}
previous=${2:?the previous release, for the upgrade proof, such as 1.1.1}
shift 2
mkdir -p "$G" && G=$(cd "$G" && pwd)
cd "$(dirname "$0")/../.." || exit 9
# The ILCompiler finds the linker through vswhere.exe, which Git Bash's PATH lacks.
export PATH="$PATH:/c/Program Files (x86)/Microsoft Visual Studio/Installer"
: > "$G/exits.txt"
bad=0
say() { echo "$*" | tee -a "$G/exits.txt"; }
mask() { sed -E 's/(Password=)[^;"<]*/\1***/Ig' "$1" > "$2"; rm -f "$1"; }
step() {
  local name=$1 limit=$2; shift 2; local t=$SECONDS
  timeout "$limit" "$@" > "$G/$name.raw" 2>&1; local c=$?
  mask "$G/$name.raw" "$G/$name.log"
  say "$name $c ($((SECONDS-t))s) $(grep -E '^(Passed!|Failed!)|Tests +[0-9]+ |[0-9]+ passed \(|UpgradeProof: all green' "$G/$name.log" | sed 's/ - Acta.*//;s/ - [A-Za-z0-9.-]*\.dll.*//' | tr -s ' ' | tr '\n' ';' | cut -c1-400)"
  [ $c -eq 0 ] || bad=1
  return $c
}
changed() { git status --porcelain --untracked-files=no | wc -l; }
say "start $(date -Is) tip $(git rev-parse HEAD) plus $(changed) changed files"
S="--settings tests/Acta.runsettings"
step compose-up 600 docker compose up -d --wait --wait-timeout 300
step tool-restore 600 dotnet tool restore
step restore 900 dotnet restore Acta.slnx
if step release-build 1500 dotnet build Acta.slnx -c Release -v q -nologo -p:ActaDashboardSkipNpm=true; then
  step release-tests 2700 dotnet test Acta.slnx -c Release --no-build $S --filter "FullyQualifiedName!~Acta.Tests.EntityFrameworkCore."
  step release-ef 900 dotnet test tests/Acta.Tests.EntityFrameworkCore -c Release --no-build $S
  # The globalization modes GitHub's checks do not run: ActaName and the key rule read no table of the runtime's.
  F="FullyQualifiedName~ActaNameTests|FullyQualifiedName~Every_character_is_taken_or_refused|FullyQualifiedName~White_space_is_one_list|FullyQualifiedName~Only_the_prefix_itself|FullyQualifiedName~A_key_past_its_length|FullyQualifiedName~A_key_keeps_a_delimiter|FullyQualifiedName~A_segment_is_trimmed"
  step pins-nls 600 env DOTNET_SYSTEM_GLOBALIZATION_USENLS=1 dotnet test tests/Acta.Tests -c Release --no-build --filter "$F"
  step pins-invariant 600 env DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 dotnet test tests/Acta.Tests -c Release --no-build --filter "$F"
  step rcsi-off 1500 env ACTA_TEST_MSSQL_RCSI=off dotnet test tests/Acta.Tests.Conformance.SqlServer -c Release --no-build $S
  step aot-publish 2700 env ACTA_AOT_PUBLISH_TEST=1 dotnet test tests/Acta.Tests/Acta.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~NativeAotPublishTests"
  for server in cockroach yugabyte; do
    docker compose rm -sfv $server > "$G/$server-up.log" 2>&1
    if docker compose up -d --wait $server >> "$G/$server-up.log" 2>&1; then
      guard=5m; limit=2700; [ $server = yugabyte ] && { guard=40m; limit=4500; }
      step $server $limit dotnet test tests/Acta.Tests.Conformance.Postgres -c Release --no-build --settings tests/Acta.$server.runsettings --blame-hang --blame-hang-timeout $guard --results-directory "$G/$server-results"
    else
      say "$server-up 1"; bad=1
    fi
    docker compose stop $server >> "$G/$server-up.log" 2>&1
  done
fi
step release-learn 2700 dotnet test learn/Learn.slnx -c Release $S -p:ActaDashboardSkipNpm=true
step csharpier 600 dotnet csharpier check .
step emit-check-release 900 dotnet run --project tools/Acta.Emit -p:ActaDashboardSkipNpm=true -- check --release
step emit-docs 900 dotnet run --project tools/Acta.Emit -p:ActaDashboardSkipNpm=true -- docs
step learn-search 600 node --test "tests/LearnSearch/*.test.js"
say "tree after the emitters: $(changed) changed files"
step package-smoke 2700 pwsh -NoProfile -File tests/PackageSmoke/run.ps1
for version in "$previous" "$@"; do
  for provider in Sqlite Postgres SqlServer; do
    step upgrade-$version-$provider 2700 pwsh -NoProfile -File tests/UpgradeProof/run.ps1 -PreviousVersion "$version" -Provider $provider
  done
done
step verify-learn 3600 dotnet run -c Release --project tools/Acta.Verify -p:ActaDashboardSkipNpm=true -- learn
step tla 9000 bash tests/TlaModels/run-all.sh
# Last, since these build the tests again on other dependency versions.
step driver-7.1 1800 env ActaSqlClientVersion=7.1.2 dotnet test tests/Acta.Tests.Conformance.SqlServer -c Release $S -p:ActaDashboardSkipNpm=true
if step floors-build 1500 env ActaFloors=true dotnet build tests/Acta.Tests -c Release -v q -nologo -p:ActaDashboardSkipNpm=true \
  && step floors-build-mssql 1500 env ActaFloors=true dotnet build tests/Acta.Tests.Conformance.SqlServer -c Release -v q -nologo -p:ActaDashboardSkipNpm=true; then
  step floors-fast 1800 env ActaFloors=true dotnet test tests/Acta.Tests -c Release --no-build $S
  step floors-mssql 1800 env ActaFloors=true dotnet test tests/Acta.Tests.Conformance.SqlServer -c Release --no-build $S
fi
(
  cd src/Acta.Dashboard/DashboardApp || exit 9
  step dash-test 900 npm test
  step dash-build 900 npm run build
  step dash-size 300 npm run size
  step dash-smoke 2700 npm run test:smoke
  exit $bad
) || bad=1
say "tree at the end: $(changed) changed files, tip $(git rev-parse --short HEAD)"
say "done $(date -Is) bad=$bad"
exit $bad
