#!/usr/bin/env bash
# Writes every configuration that differs from a base one: ActaLease.safety.cfg, ActaLease.live.cfg,
# ActaWait.signal-length.cfg and ActaStep.ordinary.cfg. What TLC must report for each is in expected.txt.
set -eu
cd "$(dirname "$0")"

# Every configuration but the four bases is written below, so whatever else an earlier run left goes first.
for f in *.cfg; do
  case "$f" in
    ActaLease.safety.cfg | ActaLease.live.cfg | ActaWait.signal-length.cfg | ActaStep.ordinary.cfg) ;;
    *) rm -f "$f" ;;
  esac
done

# mk <spec> <base> <name> <first line> [sed expression...]: the base with the expressions applied.
mk() {
  local spec="$1" base="$2" name="$3" comment="$4" e; shift 4
  local args=(-e "1s/.*/\\\\* $comment/")
  for e in "$@"; do args+=(-e "$e"); done
  sed "${args[@]}" "$spec.$base.cfg" > "$spec.$name.cfg"
}
# alone <spec> <name> <INVARIANTS|PROPERTIES> <property>...: the configuration checks these and nothing else.
alone() {
  local file="$1.$2.cfg" kind="$3"; shift 3
  sed -i -e '/^INVARIANTS/,$d' -e '/^PROPERTIES/,$d' "$file"
  { echo "$kind"; printf '    %s\n' "$@"; } >> "$file"
}
# mutation <spec> <base> <mutation> [<INVARIANTS|PROPERTIES> <property>]: the base under the mutation, checked
# against the one property when it is named.
mutation() {
  local spec="$1" base="$2" m="$3"
  if [ $# -eq 3 ]; then
    mk "$spec" "$base" "mut-$m" "Mutation $m of $spec.$base.cfg." "s/Mutation = \"none\"/Mutation = \"$m\"/"
  else
    mk "$spec" "$base" "mut-$m-$5" "Mutation $m of $spec.$base.cfg, checked against $5 alone." "s/Mutation = \"none\"/Mutation = \"$m\"/"
    alone "$spec" "mut-$m-$5" "$4" "$5"
  fi
}

# ActaLease
database=(TypeOK Fence EndOnce SucceededStays ChargeOnce CountExact FailedMeansSpent)
for f in pause stop; do
  mk ActaLease safety "$f-overlap" "A process frozen ($f): does a second attempt run while the first still has handler code in flight?" "s/Faults = .*/Faults = {\"$f\"}/"
  alone ActaLease "$f-overlap" INVARIANTS NoOverlap
  mk ActaLease safety "$f-core" "A process frozen ($f): what the database promises." "s/Faults = .*/Faults = {\"$f\", \"crash\", \"lose\"}/"
  alone ActaLease "$f-core" INVARIANTS "${database[@]}"
done
mk ActaLease safety ignorecancel-overlap "A handler that ignores its token: does a second attempt run beside it?" 's/Faults = .*/Faults = {"outage", "ignorecancel"}/'
alone ActaLease ignorecancel-overlap INVARIANTS NoOverlap
mk ActaLease safety ignorecancel-core "A handler that ignores its token: what the database promises." 's/Faults = .*/Faults = {"outage", "ignorecancel", "crash", "lose"}/'
alone ActaLease ignorecancel-core INVARIANTS "${database[@]}"
mk ActaLease safety late "Requests the database runs after their worker gave up on them or died." 's/Faults = .*/Faults = {"crash", "late", "lose"}/'
mk ActaLease safety permits2 "One worker with two executor slots and three executions: it can hold two attempts of the job at once." 's/Workers = .*/Workers = {w1}/' 's/Permits = 1/Permits = 2/' 's/MaxExec = 2/MaxExec = 3/' 's/Faults = .*/Faults = {"outage", "lose", "hbskip"}/' 's/FaultBudget = 2/FaultBudget = 3/' '/^SYMMETRY/d'
mk ActaLease safety exec3 "The safety run with three executions and one fault event." 's/MaxExec = 2/MaxExec = 3/' 's/FaultBudget = 2/FaultBudget = 1/'
mk ActaLease safety budget3 "The safety run with three fault events." 's/FaultBudget = 2/FaultBudget = 3/'
for m in noExecCheck noOwnerCheck noStatusCheck reclaimNoRecheck runwayFromAnswer; do mutation ActaLease safety "$m"; done
for p in EndOnce SucceededStays ChargeOnce CountExact FailedMeansSpent; do mutation ActaLease safety noStatusCheck INVARIANTS "$p"; done
for p in SucceededStays ChargeOnce; do mutation ActaLease safety reclaimNoRecheck INVARIANTS "$p"; done
for p in NoOverlap RunningOwns; do mutation ActaLease safety runwayFromAnswer INVARIANTS "$p"; done
mutation ActaLease safety staleCount INVARIANTS CountExact
mutation ActaLease safety finalEarly INVARIANTS FailedMeansSpent
mutation ActaLease live noHandBack PROPERTIES ReadyIsClaimed
for p in DeadIsReclaimed UnheldIsReclaimed; do mutation ActaLease live noRecovery PROPERTIES "$p"; done

# ActaWait
mk ActaWait signal-length signal-none "A signal wait with no bound." 's/Bound = "length"/Bound = "none"/'
mk ActaWait signal-length signal-instant "A signal wait bound by an instant (tick 2), which can be past when the wait is armed." 's/Bound = "length"/Bound = "instant"/'
mk ActaWait signal-length child "A wait on a child latch: the latch is raised again when a restarted child lands again." 's/Kind = "signal"/Kind = "child"/'
mk ActaWait signal-length sleep "A sleep of two ticks." 's/Program = "signal"/Program = "sleep"/' 's/Raises = 2/Raises = 1/'
for c in signal-length signal-none signal-instant child sleep; do
  mk ActaWait "$c" "$c-live" "Liveness of ActaWait.$c.cfg: the same constants under fairness." 's/^SPECIFICATION Spec/SPECIFICATION FairSpec/'
  alone ActaWait "$c-live" PROPERTIES RaiseIsSeen DeadlineFires SleepEnds
done
mutation ActaWait signal-length noCheckpointLock INVARIANTS NoLostWake
mutation ActaWait signal-none-live noCheckpointLock PROPERTIES RaiseIsSeen
mutation ActaWait signal-length raiseNoWake INVARIANTS NoLostWake
mutation ActaWait signal-none-live raiseNoWake PROPERTIES RaiseIsSeen
mutation ActaWait signal-length suspendDropsDue INVARIANTS NoLostWake
mutation ActaWait signal-length-live suspendDropsDue PROPERTIES DeadlineFires
mutation ActaWait signal-length-live claimSkipsSuspended PROPERTIES DeadlineFires
mutation ActaWait signal-length noWaitFence INVARIANTS Fence
mutation ActaWait signal-none noWaitFence INVARIANTS NoLostWake
mutation ActaWait signal-length raiseOverExpired INVARIANTS OneOutcome
mutation ActaWait sleep reclaimKeepsNext INVARIANTS ReadyHasDue
mutation ActaWait sleep reclaimKeepsNext INVARIANTS SleepWakes
mutation ActaWait sleep-live reclaimKeepsNext PROPERTIES SleepEnds
mutation ActaWait sleep sleepDropsDue INVARIANTS SleepWakes
mutation ActaWait sleep-live sleepDropsDue PROPERTIES SleepEnds

# ActaStep
mk ActaStep ordinary recordStart "A step that stores its start (recordStart: true)." 's/Mode = "ordinary"/Mode = "recordStart"/'
mk ActaStep ordinary atMostOnce "An at-most-once step." 's/Mode = "ordinary"/Mode = "atMostOnce"/'
for m in ordinary recordStart atMostOnce; do
  mk ActaStep "$m" "$m-retry" "ActaStep.$m.cfg with a handler that catches a failed step call and calls the step again, up to twice." 's/CallRetries = 0/CallRetries = 2/'
  mk ActaStep "$m-retry" "$m-db" "ActaStep.$m-retry.cfg with the success on the body's transaction." 's/Database = FALSE/Database = TRUE/' 's/"throw"}/"throw", "rollback"}/'
done
mutation ActaStep recordStart-db unlockEarly INVARIANTS Fence
mutation ActaStep recordStart-db skipStart INVARIANTS StartStored
mutation ActaStep recordStart-db recordApart INVARIANTS AtomicWrite
mutation ActaStep atMostOnce-db commitStale INVARIANTS AtomicWrite
mutation ActaStep ordinary-db retryUnknown INVARIANTS RecordedNeverReruns
mutation ActaStep atMostOnce noInterrupt INVARIANTS AtMostOnce
mutation ActaStep ordinary noStepFence INVARIANTS Fence
mutation ActaStep atMostOnce-retry noVersionCheck INVARIANTS SettledStays
mutation ActaStep ordinary noPreload INVARIANTS RecordedNeverReruns
mutation ActaStep ordinary-retry rememberAfterAnswer INVARIANTS RecordedNeverReruns
mutation ActaStep atMostOnce-retry staleIsSuccess INVARIANTS SucceededMeansRecorded
