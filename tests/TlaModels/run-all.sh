#!/usr/bin/env bash
# Writes the configurations, runs each through TLC and compares what TLC reported with expected.txt.
# Exit code 1: a run reported something else. Exit code 2: a run did not finish, and nothing after it ran.
# Usage: ./run-all.sh [<model>...]      default: every model; for example: ./run-all.sh ActaStep
set -u
cd "$(dirname "$0")" || exit 2
models=("$@")
[ ${#models[@]} -eq 0 ] && models=(ActaStep ActaWait ActaLease)
for model in "${models[@]}"; do
  [ -f "$model.tla" ] || { echo "$model: no such model" >&2; exit 2; }
done
"$BASH" write-configurations.sh || exit 2
reported=""
for model in "${models[@]}"; do
  for cfg in "$model".*.cfg; do
    line=$("$BASH" run.sh "${cfg%.cfg}") || { echo "$line"; exit 2; }
    echo "$line"
    reported+="$line"$'\n'
  done
done
pattern="^($(IFS='|'; echo "${models[*]}"))\."
expected=$(grep -E "$pattern" expected.txt | LC_ALL=C sort)
reported=$(printf '%s' "$reported" | LC_ALL=C sort)
[ -n "$expected" ] || { echo "expected.txt names no configuration of ${models[*]}" >&2; exit 2; }
if [ "$expected" = "$reported" ]; then
  echo "Every run reported what expected.txt says."
else
  diff <(echo "$expected") <(echo "$reported")
  echo "Runs differ from expected.txt: '<' is expected, '>' is reported."
  exit 1
fi
