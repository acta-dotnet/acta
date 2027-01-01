#!/usr/bin/env bash
# The benchmark round (CONTRIBUTING.md, "Releasing", "Benchmark"), for a scheduler to start every night:
#   tools/releasing/nightly.sh <folder>
# It runs the release suite on all three databases on the tree this script is in, once for each commit, and writes
# the run's bundle and a log under <folder>, which is on the drive the earlier rounds used.
# A round a crash or a reboot stopped goes on the next night, since the same command resumes it.
set -u
export MSBUILDDISABLENODEREUSE=1
out=${1:?a folder for the bundles, on the benchmark drive}
mkdir -p "$out" && out=$(cd "$out" && pwd)
cd "$(dirname "$0")/../.." || exit 9
tip=$(git rev-parse HEAD)
log="$out/nightly.log"
say() { echo "$(date -Is) $*" | tee -a "$log"; }
if [ -n "$(git status --porcelain --untracked-files=no)" ]; then
  say "skipped: the tree at $tip has changes, and a round runs on a commit"
  exit 2
fi
if [ "$(cat "$out/finished" 2>/dev/null)" = "$tip" ]; then
  say "skipped: a round already finished on $tip"
  exit 0
fi
# The Compose servers are sized for the suites and would share the machine with the round's own.
docker compose stop >> "$log" 2>&1
say "round on $tip"
dotnet run -c Release --project tools/Acta.Verify -p:ActaDashboardSkipNpm=true -- release --db all --output "$out" >> "$out/round-$tip.log" 2>&1
code=$?
# 0 is a pass and 2 a round that ran to its end without one; anything else stopped early and resumes next time.
if [ $code -eq 0 ] || [ $code -eq 2 ]; then
  echo "$tip" > "$out/finished"
fi
say "round on $tip ended with exit $code: $(tail -n 2 "$out/round-$tip.log" | tr '\n' ' ' | cut -c1-200)"
exit $code
