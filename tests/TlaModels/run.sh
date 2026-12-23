#!/usr/bin/env bash
# Runs one configuration, as it lies in this folder, through TLC in a throwaway container and prints what TLC
# reported, as expected.txt words it. The log goes to logs/<configuration>.log. A run is stopped with:
# docker stop tla-run
# Exit code 2: TLC ended in neither a pass nor a violation, or the run could not start.
# Usage: ./run.sh <configuration>      for example: ./run.sh ActaLease.safety
set -u
cd "$(dirname "$0")" || exit 2
name="${1:?usage: run.sh <configuration>}"
spec="${name%%.*}"
[ -f "$name.cfg" ] || { echo "$name: no such configuration" >&2; exit 2; }
jar=tools/tla2tools.jar
if [ ! -f "$jar" ]; then
  mkdir -p tools
  # Fetched under another name, so a download cut short is never taken for the file.
  curl -fsSL -o "$jar.part" https://github.com/tlaplus/tlaplus/releases/download/v1.7.4/tla2tools.jar && mv "$jar.part" "$jar" || exit 2
fi
echo "936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88  $jar" | sha256sum -c --quiet - || exit 2
log="logs/$name.log"
# An earlier log that cannot be removed is never read as this run's.
mkdir -p logs && rm -f "$log" || exit 2
# -deadlock turns the deadlock check off: a bounded model ends in states with no next step by design.
MSYS_NO_PATHCONV=1 docker run --rm --name tla-run -v "$(pwd -W 2> /dev/null || pwd):/work" -w /work eclipse-temurin:21-jre \
  java -XX:ActiveProcessorCount=8 -XX:+UseParallelGC -Xmx12g -cp "$jar" tlc2.TLC -workers 8 -deadlock -metadir /tmp/tlc \
  -config "$name.cfg" "$spec.tla" > "$log" 2>&1
# TLC's exit code says how the run ended: 0 for no error, 12 for an invariant, 13 for a temporal property.
case $? in
  0) echo "$name: no error" ;;
  12) echo "$name: violated $(grep -m1 -oE 'Invariant .* is violated' "$log" | sed -E 's/^Invariant //; s/ is violated$//')" ;;
  13) echo "$name: violated a temporal property" ;;
  *)
    echo "$name: error, see $log"
    exit 2
    ;;
esac
