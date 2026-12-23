------------------------------ MODULE ActaLease ------------------------------
(***************************************************************************)
(* Lease, renewal, reclaim and completion of ONE job by several workers.   *)
(*                                                                         *)
(* Every action is one of: a worker-local step, one database call as it    *)
(* commits (the *Exec actions), a fault, or a clock tick.  A database call *)
(* is two steps: the database runs it as one transaction (the request is   *)
(* built from the worker's state at that instant), and later the worker    *)
(* reads the answer, or an error.  Anything can happen in between.  A      *)
(* request that the database runs after its worker gave up on it, or died, *)
(* is the "late" fault (z).                                                *)
(*                                                                         *)
(* Time is relative.  One Tick moves the database clock one unit.          *)
(*   row.lease  lease_expires_at_utc - now; -1 means "strictly past",      *)
(*              the test reclaim_stuck_jobs makes (lease < v_now).         *)
(*   row.due    next_run_at_utc - now, 0 means due.                        *)
(*   ent.dl     the attempt's lease deadline (InFlightJob._leaseDeadline)  *)
(*              on the WORKER's clock, 0 means the timer is due.           *)
(*   call.age   worker ticks since the database ran the call.  The worker  *)
(*              counts from the request's start, which is earlier, so the  *)
(*              model's deadlines are the latest the code can set.         *)
(* A worker's clock follows the database clock unless the worker is frozen *)
(* with kind "stop" (a paused machine whose monotonic clock stood still).  *)
(*                                                                         *)
(* Source of each action: README.md, "ActaLease action map".               *)
(***************************************************************************)
EXTENDS Integers, FiniteSets, TLC

CONSTANTS
    Workers,      \* worker ids
    Healthy,      \* workers that never crash or freeze (liveness runs); {} otherwise
    Permits,      \* executor slots of one worker
    TTL,          \* Advanced.LeaseTtl, in ticks
    RUNWAY,       \* InFlightJob.LeaseRunway = (TTL + HeartbeatInterval) / 2, in ticks
    BACKOFF,      \* retry and hand-back delay, in ticks
    MaxAttempts,  \* definitions.max_attempts_effective
    MaxExec,      \* model bound: no claim past this execution number
    Faults,       \* subset of {"crash","pause","stop","outage","lose","late","hbskip","ignorecancel"}
    FaultBudget,  \* fault events allowed in one behaviour; 99 = no limit
    Mutation      \* "none", or a deliberate break (README.md, "Mutations")

ASSUME RUNWAY < TTL /\ RUNWAY >= 1 /\ MaxAttempts >= 1 /\ MaxExec >= 1 /\ Permits >= 1

VARIABLES
    row,      \* the job's jobs_state row
    recDue,   \* namespaces.recovery_due_at_utc - now, 0 = due
    dbUp,     \* the database answers
    up,       \* up[w]: the worker process exists
    frozen,   \* frozen[w]: "no", "pause" (clock keeps running), "stop" (clock stands)
    ent,      \* ent[w][n]: the worker's InFlightJob for execution n
    claim,    \* claim[w]: the answer of a claim_jobs call on its way back
    hb,       \* hb[w]: the answer of an extend_worker_leases call on its way back
    cc,       \* cc[w][n]: "resp" while the answer of a complete_executions call is on its way back
    rp,       \* rp[w]: the recovery pass this worker took
    z,        \* z[w]: requests nobody waits for that the database may still run
    budget,   \* fault events left
    g         \* history (ghost) variables, read only by the properties

vars == <<row, recDue, dbUp, up, frozen, ent, claim, hb, cc, rp, z, budget, g>>

Execs == 1..MaxExec
None == "none"
NoLimit == 99

Max(a, b) == IF a > b THEN a ELSE b
Min(a, b) == IF a < b THEN a ELSE b
Dec(x) == IF x > 0 THEN x - 1 ELSE 0

NoEnt == [state |-> "none", dl |-> 0, cancelled |-> FALSE, fc0 |-> 0, plan |-> "none"]
IdleClaim == [ph |-> "idle", age |-> 0, got |-> 0, fc0 |-> 0]
IdleHb == [ph |-> "idle", age |-> 0, snap |-> {}, live |-> {}, renewed |-> {}, rec |-> FALSE]
IdleRp == [ph |-> "idle", batch |-> FALSE]
NoPlan == [plan |-> "none", fc0 |-> 0]
NoZ == [claim |-> FALSE, hb |-> FALSE, snap |-> {}, cc |-> [n \in Execs |-> NoPlan]]

Finalizing(fc0, plan) == [state |-> "Finalizing", dl |-> 0, cancelled |-> FALSE, fc0 |-> fc0, plan |-> plan]

Awake(w) == up[w] /\ frozen[w] = "no"
ClockRuns(w) == up[w] /\ frozen[w] # "stop"
Entries(w) == {n \in Execs : ent[w][n].state # "none"}

\* The fence every write of an attempt carries: status, execution number, owner.
OwnsRow(w, n) == row.st = "Executing" /\ row.exec = n /\ row.owner = w

CanFault == budget # 0
Spend == budget' = IF budget = NoLimit THEN budget ELSE budget - 1

-----------------------------------------------------------------------------
Init ==
    /\ row = [st |-> "Ready", exec |-> 0, owner |-> None, lease |-> -1, fc |-> 0, due |-> 0]
    /\ recDue = 0
    /\ dbUp = TRUE
    /\ up = [w \in Workers |-> TRUE]
    /\ frozen = [w \in Workers |-> "no"]
    /\ ent = [w \in Workers |-> [n \in Execs |-> NoEnt]]
    /\ claim = [w \in Workers |-> IdleClaim]
    /\ hb = [w \in Workers |-> IdleHb]
    /\ cc = [w \in Workers |-> [n \in Execs |-> "idle"]]
    /\ rp = [w \in Workers |-> IdleRp]
    /\ z = [w \in Workers |-> NoZ]
    /\ budget = FaultBudget
    /\ g = [late |-> FALSE, succ |-> FALSE,
            ends |-> [n \in Execs |-> 0], charges |-> [n \in Execs |-> 0]]

-----------------------------------------------------------------------------
(* Time *)

\* The lease timer of a live attempt is due and has not fired yet.
TimerPending(w) ==
    \E n \in Execs : ent[w][n].state \in {"Claimed", "Running"} /\ ent[w][n].dl = 0 /\ ~ent[w][n].cancelled

\* A handler that honours its token ends within the tick in which it was cancelled, which here means before
\* the unwind margin (TTL - RUNWAY) is spent.
MustStop(w) ==
    "ignorecancel" \notin Faults /\ \E n \in Execs : ent[w][n].state = "Running" /\ ent[w][n].cancelled

Tick ==
    \* A routine call does not span a tick, and a running process fires a due timer before more time passes.
    /\ \A w \in Workers : rp[w].ph # "mid"
    /\ \A w \in Workers : Awake(w) => ~TimerPending(w) /\ ~MustStop(w)
    /\ row' = [row EXCEPT !.lease = IF row.st = "Executing" THEN Max(@ - 1, -1) ELSE @, !.due = Dec(@)]
    /\ recDue' = Dec(recDue)
    /\ ent' = [w \in Workers |-> [n \in Execs |->
                 IF ClockRuns(w) /\ ent[w][n].state \in {"Claimed", "Running"}
                 THEN [ent[w][n] EXCEPT !.dl = Dec(@)] ELSE ent[w][n]]]
    /\ claim' = [w \in Workers |->
                 IF ClockRuns(w) /\ claim[w].ph = "resp" THEN [claim[w] EXCEPT !.age = Min(@ + 1, RUNWAY)] ELSE claim[w]]
    /\ hb' = [w \in Workers |->
                 IF ClockRuns(w) /\ hb[w].ph = "resp" THEN [hb[w] EXCEPT !.age = Min(@ + 1, RUNWAY)] ELSE hb[w]]
    /\ UNCHANGED <<dbUp, up, frozen, cc, rp, z, budget, g>>

-----------------------------------------------------------------------------
(* The database's side of each call.  The same transaction runs whether a worker waits for the answer or not. *)

\* claim_jobs: one statement locks a due Ready row (SKIP LOCKED) and writes it Executing under the next number.
Claimable == row.st = "Ready" /\ row.due = 0 /\ row.exec < MaxExec
ClaimedRow(w) == [row EXCEPT !.st = "Executing", !.exec = @ + 1, !.owner = w, !.lease = TTL]

\* The "eligible" predicate of complete_executions; the row is locked FOR UPDATE by the same statement.
\* noStatusCheck takes a row with no owner too: a row that left Executing has none, so without that the status
\* test removed alone would change nothing.
CasPred(w, n) ==
    CASE Mutation = "noExecCheck" -> row.st = "Executing" /\ row.owner = w
      [] Mutation = "noOwnerCheck" -> row.st = "Executing" /\ row.exec = n
      [] Mutation = "noStatusCheck" -> row.exec = n /\ row.owner \in {w, None}
      [] OTHER -> OwnsRow(w, n)

CompletedRow(c) ==
    CASE c.plan = "succ" -> [row EXCEPT !.st = "Succeeded", !.fc = 0, !.owner = None, !.lease = -1, !.due = 0]
      [] c.plan = "retry" -> [row EXCEPT !.st = "Ready", !.fc = Min(c.fc0 + 1, MaxAttempts), !.owner = None,
                                         !.lease = -1, !.due = BACKOFF]
      [] c.plan = "final" -> [row EXCEPT !.st = "Failed", !.fc = Min(c.fc0 + 1, MaxAttempts), !.owner = None,
                                         !.lease = -1, !.due = 0]
      \* handback: Ready again after the poll interval, the count untouched
      [] OTHER -> [row EXCEPT !.st = "Ready", !.owner = None, !.lease = -1, !.due = BACKOFF]

\* What a completion call c = [plan, fc0] of worker w for execution n does to the row and to the history.
CompleteEffect(w, n, c) ==
    LET hit == CasPred(w, n)
        e == row.exec
    IN /\ row' = IF hit THEN CompletedRow(c) ELSE row
       /\ g' = IF ~hit THEN g
               ELSE [g EXCEPT !.late = @ \/ ~OwnsRow(w, n),
                              !.succ = @ \/ c.plan = "succ",
                              !.ends[e] = Min(@ + 1, 2),
                              !.charges[e] = IF c.plan \in {"retry", "final"} THEN Min(@ + 1, 2) ELSE @]

\* extend_worker_leases: a held row this worker leases at that execution is answered as live ("matched"); it is
\* renewed unless another transaction holds it (SKIP LOCKED); the namespace's recovery pass is taken when due.
LiveOf(w, snap) == {n \in snap : OwnsRow(w, n)}
TakesPass == recDue = 0 /\ Mutation # "noRecovery"

\* reclaim_stuck_jobs: the "stuck" statement charges the attempt and re-arms or fails the job.
Stuck == row.st = "Executing" /\ row.lease < 0
ReclaimEffect(stuck) ==
    LET fc1 == Min(row.fc + 1, MaxAttempts)
    IN /\ row' = IF stuck
                 THEN [row EXCEPT !.st = IF fc1 >= MaxAttempts THEN "Failed" ELSE "Ready", !.fc = fc1,
                                  !.owner = None, !.lease = -1, !.due = 0]
                 ELSE row
       /\ g' = IF stuck /\ row.exec > 0
               THEN [g EXCEPT !.ends[row.exec] = Min(@ + 1, 2), !.charges[row.exec] = Min(@ + 1, 2)]
               ELSE g

-----------------------------------------------------------------------------
(* Claim: WorkerClaimer.RunAsync *)

PermitFree(w) == Cardinality({n \in Execs : ent[w][n].state \in {"Claimed", "Running"}}) < Permits

\* The loop asks whenever it has a free permit; a call that finds no due job changes nothing and is left out.
ClaimExec(w) ==
    /\ Awake(w) /\ dbUp /\ claim[w].ph = "idle" /\ PermitFree(w) /\ Claimable
    /\ row' = ClaimedRow(w)
    /\ claim' = [claim EXCEPT ![w] = [ph |-> "resp", age |-> 0, got |-> row.exec + 1,
                                       fc0 |-> IF Mutation = "staleCount" THEN 0 ELSE row.fc]]
    /\ UNCHANGED <<recDue, dbUp, up, frozen, ent, hb, cc, rp, z, budget, g>>

\* new InFlightJob(job, runway - claimTook): the deadline counts from the request's start.
ClaimRecv(w) ==
    /\ Awake(w) /\ claim[w].ph = "resp"
    /\ LET n == claim[w].got
           left == IF Mutation = "runwayFromAnswer" THEN RUNWAY ELSE RUNWAY - claim[w].age
       IN ent' = [ent EXCEPT ![w][n] = [state |-> "Claimed", dl |-> left, cancelled |-> (left = 0),
                                         fc0 |-> claim[w].fc0, plan |-> "none"]]
    /\ claim' = [claim EXCEPT ![w] = IdleClaim]
    /\ UNCHANGED <<row, recDue, dbUp, up, frozen, hb, cc, rp, z, budget, g>>

-----------------------------------------------------------------------------
(* Execute: WorkerExecutor.ExecuteAsync and HandlerInvocation.InvokeAsync *)

\* A claim whose token is already cancelled goes back unrun and uncharged.
Start(w, n) ==
    /\ Awake(w) /\ ent[w][n].state = "Claimed"
    /\ ~(Mutation = "noHandBack" /\ ent[w][n].cancelled)
    /\ ent' = [ent EXCEPT ![w][n] =
                 IF @.cancelled THEN Finalizing(@.fc0, "handback") ELSE [@ EXCEPT !.state = "Running"]]
    /\ UNCHANGED <<row, recDue, dbUp, up, frozen, claim, hb, cc, rp, z, budget, g>>

\* The handler returns or throws (a cancellation it observed is a thrown, retryable failure).
HandlerEnd(w, n) ==
    /\ Awake(w) /\ ent[w][n].state = "Running"
    /\ \E ok \in BOOLEAN :
         ent' = [ent EXCEPT ![w][n] =
                   Finalizing(@.fc0, IF ok THEN "succ"
                              ELSE IF @.fc0 + 1 >= MaxAttempts \/ Mutation = "finalEarly" THEN "final" ELSE "retry")]
    /\ UNCHANGED <<row, recDue, dbUp, up, frozen, claim, hb, cc, rp, z, budget, g>>

\* InFlightJob.OnDeadlineElapsed: the lease deadline cancels the attempt's token.
TimerFire(w, n) ==
    /\ Awake(w) /\ ent[w][n].state \in {"Claimed", "Running"} /\ ent[w][n].dl = 0 /\ ~ent[w][n].cancelled
    /\ ent' = [ent EXCEPT ![w][n].cancelled = TRUE]
    /\ UNCHANGED <<row, recDue, dbUp, up, frozen, claim, hb, cc, rp, z, budget, g>>

-----------------------------------------------------------------------------
(* Heartbeat: WorkerHeartbeat.TickAsync *)

\* Beats may come at any time, a superset of the paced loop; a beat that holds nothing and finds no pass due
\* changes nothing and is left out.  "hbskip" is a held row the renewal did not lock: another transaction had
\* it, or the entry was registered after the beat's snapshot.
HbExec(w) ==
    /\ Awake(w) /\ dbUp /\ hb[w].ph = "idle"
    /\ Entries(w) # {} \/ recDue = 0
    /\ LET live == LiveOf(w, Entries(w))
       IN \E renewed \in (IF "hbskip" \in Faults THEN {live, {}} ELSE {live}) :
            /\ row' = IF renewed # {} THEN [row EXCEPT !.lease = TTL] ELSE row
            /\ recDue' = IF TakesPass THEN TTL ELSE recDue
            /\ hb' = [hb EXCEPT ![w] = [ph |-> "resp", age |-> 0, snap |-> Entries(w), live |-> live,
                                         renewed |-> renewed, rec |-> TakesPass]]
    /\ UNCHANGED <<dbUp, up, frozen, ent, claim, cc, rp, z, budget, g>>

\* FeedLeases: a dropped execution is cancelled unless Finalizing; a renewed one moves its deadline, counted
\* from the request's start; a live, unrenewed one keeps its deadline.  A taken recovery pass starts.
HbRecv(w) ==
    /\ Awake(w) /\ hb[w].ph = "resp"
    /\ LET h == hb[w]
           left == IF Mutation = "runwayFromAnswer" THEN RUNWAY ELSE RUNWAY - h.age
       IN ent' = [ent EXCEPT ![w] = [n \in Execs |->
                    LET e == ent[w][n] IN
                    IF n \notin h.snap \/ e.state \in {"none", "Finalizing"} THEN e
                    ELSE IF n \notin h.live THEN [e EXCEPT !.cancelled = TRUE]
                    ELSE IF n \in h.renewed THEN [e EXCEPT !.dl = left, !.cancelled = (@ \/ left = 0)]
                    ELSE e]]
    /\ rp' = [rp EXCEPT ![w] = IF hb[w].rec /\ @.ph = "idle" THEN [ph |-> "todo", batch |-> FALSE] ELSE @]
    /\ hb' = [hb EXCEPT ![w] = IdleHb]
    /\ UNCHANGED <<row, recDue, dbUp, up, frozen, claim, cc, z, budget, g>>

-----------------------------------------------------------------------------
(* Completion: WorkerFinalizer *)

\* RepeatAsync: the write is sent, and sent again after every failure, until it is answered.
CompleteExec(w, n) ==
    /\ Awake(w) /\ dbUp /\ ent[w][n].state = "Finalizing" /\ cc[w][n] = "idle"
    /\ CompleteEffect(w, n, [plan |-> ent[w][n].plan, fc0 |-> ent[w][n].fc0])
    /\ cc' = [cc EXCEPT ![w][n] = "resp"]
    /\ UNCHANGED <<recDue, dbUp, up, frozen, ent, claim, hb, rp, z, budget>>

\* LandAsync, then registry.Remove: the entry goes whether the write landed or was refused.
CompleteRecv(w, n) ==
    /\ Awake(w) /\ cc[w][n] = "resp"
    /\ ent' = [ent EXCEPT ![w][n] = NoEnt]
    /\ cc' = [cc EXCEPT ![w][n] = "idle"]
    /\ UNCHANGED <<row, recDue, dbUp, up, frozen, claim, hb, rp, z, budget, g>>

-----------------------------------------------------------------------------
(* Recovery: RecoveryPass.RunAsync and reclaim_stuck_jobs *)

\* The batch is read without locks at v_now and judged again under the row's lock by the same call.  The two
\* reads agree unless the row changed in between, and then the call does nothing, as a pass run at that instant
\* would: so the call is one step here.
RecRun(w) ==
    /\ Awake(w) /\ dbUp /\ rp[w].ph = "todo" /\ Mutation # "reclaimNoRecheck"
    /\ ReclaimEffect(Stuck)
    /\ rp' = [rp EXCEPT ![w] = IdleRp]
    /\ UNCHANGED <<recDue, dbUp, up, frozen, ent, claim, hb, cc, z, budget>>

\* The mutation drops the second judgement, so the call is two steps there.
RecRead(w) ==
    /\ Awake(w) /\ dbUp /\ rp[w].ph = "todo" /\ Mutation = "reclaimNoRecheck"
    /\ rp' = [rp EXCEPT ![w] = [ph |-> "mid", batch |-> Stuck]]
    /\ UNCHANGED <<row, recDue, dbUp, up, frozen, ent, claim, hb, cc, z, budget, g>>

RecApply(w) ==
    /\ rp[w].ph = "mid"
    /\ ReclaimEffect(rp[w].batch)
    /\ rp' = [rp EXCEPT ![w] = IdleRp]
    /\ UNCHANGED <<recDue, dbUp, up, frozen, ent, claim, hb, cc, z, budget>>

\* A pass that fails waits out the interval its heartbeat already moved.
RecFail(w) ==
    /\ Awake(w) /\ ~dbUp /\ rp[w].ph = "todo"
    /\ rp' = [rp EXCEPT ![w] = IdleRp]
    /\ UNCHANGED <<row, recDue, dbUp, up, frozen, ent, claim, hb, cc, z, budget, g>>

-----------------------------------------------------------------------------
(* Faults *)

\* The process dies.  With "late", requests it had just sent can still run in the database: a claim, a beat
\* over its registry, and the completion of every attempt it was finalizing.
Crash(w) ==
    /\ "crash" \in Faults /\ CanFault /\ up[w] /\ w \notin Healthy
    /\ up' = [up EXCEPT ![w] = FALSE]
    /\ frozen' = [frozen EXCEPT ![w] = "no"]
    /\ ent' = [ent EXCEPT ![w] = [n \in Execs |-> NoEnt]]
    /\ z' = IF "late" \notin Faults THEN z
            ELSE [z EXCEPT ![w] = [claim |-> @.claim \/ (claim[w].ph = "idle" /\ PermitFree(w)),
                                   hb |-> @.hb \/ (hb[w].ph = "idle" /\ Entries(w) # {}),
                                   snap |-> IF hb[w].ph = "idle" THEN @.snap \cup Entries(w) ELSE @.snap,
                                   cc |-> [n \in Execs |->
                                             IF ent[w][n].state = "Finalizing" /\ cc[w][n] = "idle"
                                             THEN [plan |-> ent[w][n].plan, fc0 |-> ent[w][n].fc0] ELSE @.cc[n]]]]
    /\ claim' = [claim EXCEPT ![w] = IdleClaim]
    /\ hb' = [hb EXCEPT ![w] = IdleHb]
    /\ cc' = [cc EXCEPT ![w] = [n \in Execs |-> "idle"]]
    /\ rp' = [rp EXCEPT ![w] = IF @.ph = "mid" THEN @ ELSE IdleRp]
    /\ Spend
    /\ UNCHANGED <<row, recDue, dbUp, g>>

\* The process stops running for a while: "pause" keeps its monotonic clock going, "stop" does not.
Freeze(w) ==
    /\ CanFault /\ up[w] /\ frozen[w] = "no" /\ w \notin Healthy
    /\ \E k \in {"pause", "stop"} \cap Faults : frozen' = [frozen EXCEPT ![w] = k]
    /\ Spend
    /\ UNCHANGED <<row, recDue, dbUp, up, ent, claim, hb, cc, rp, z, g>>

Unfreeze(w) ==
    /\ up[w] /\ frozen[w] # "no"
    /\ frozen' = [frozen EXCEPT ![w] = "no"]
    /\ UNCHANGED <<row, recDue, dbUp, up, ent, claim, hb, cc, rp, z, budget, g>>

\* While the database is down no call runs, so no lease is renewed, nothing is claimed and nothing completes.
DbDown ==
    /\ "outage" \in Faults /\ CanFault /\ dbUp
    /\ dbUp' = FALSE
    /\ Spend
    /\ UNCHANGED <<row, recDue, up, frozen, ent, claim, hb, cc, rp, z, g>>

DbBack ==
    /\ ~dbUp
    /\ dbUp' = TRUE
    /\ UNCHANGED <<row, recDue, up, frozen, ent, claim, hb, cc, rp, z, budget, g>>

\* The answer of a call that ran does not come back: free while the database is down, a fault event otherwise.
AnswerLost == ~dbUp \/ (CanFault /\ "lose" \in Faults)
Charge == IF dbUp THEN Spend ELSE UNCHANGED budget

\* "claim iteration failed": nothing is registered, though the row is claimed.
ClaimFail(w) ==
    /\ Awake(w) /\ claim[w].ph = "resp" /\ AnswerLost
    /\ claim' = [claim EXCEPT ![w] = IdleClaim]
    /\ Charge
    /\ UNCHANGED <<row, recDue, dbUp, up, frozen, ent, hb, cc, rp, z, g>>

\* "heartbeat tick failed": no deadline moves and no pass starts, though leases were renewed and the pass taken.
HbFail(w) ==
    /\ Awake(w) /\ hb[w].ph = "resp" /\ AnswerLost
    /\ hb' = [hb EXCEPT ![w] = IdleHb]
    /\ Charge
    /\ UNCHANGED <<row, recDue, dbUp, up, frozen, ent, claim, cc, rp, z, g>>

\* The completion write failed after it ran; CompleteExec sends it again.
CompleteFail(w, n) ==
    /\ Awake(w) /\ cc[w][n] = "resp" /\ AnswerLost
    /\ cc' = [cc EXCEPT ![w][n] = "idle"]
    /\ Charge
    /\ UNCHANGED <<row, recDue, dbUp, up, frozen, ent, claim, hb, rp, z, g>>

\* "late": the worker gives up on a request that the database has not run yet, and runs later.
LateOk(w) == Awake(w) /\ "late" \in Faults /\ CanFault

ClaimLate(w) ==
    /\ LateOk(w) /\ claim[w].ph = "idle" /\ PermitFree(w) /\ ~z[w].claim
    /\ z' = [z EXCEPT ![w].claim = TRUE]
    /\ Spend
    /\ UNCHANGED <<row, recDue, dbUp, up, frozen, ent, claim, hb, cc, rp, g>>

HbLate(w) ==
    /\ LateOk(w) /\ hb[w].ph = "idle" /\ Entries(w) # {} /\ ~z[w].hb
    /\ z' = [z EXCEPT ![w].hb = TRUE, ![w].snap = Entries(w)]
    /\ Spend
    /\ UNCHANGED <<row, recDue, dbUp, up, frozen, ent, claim, hb, cc, rp, g>>

CompleteLate(w, n) ==
    /\ LateOk(w) /\ ent[w][n].state = "Finalizing" /\ cc[w][n] = "idle" /\ z[w].cc[n].plan = "none"
    /\ z' = [z EXCEPT ![w].cc[n] = [plan |-> ent[w][n].plan, fc0 |-> ent[w][n].fc0]]
    /\ Spend
    /\ UNCHANGED <<row, recDue, dbUp, up, frozen, ent, claim, hb, cc, rp, g>>

\* A request nobody waits for runs.
ZClaimExec(w) ==
    /\ dbUp /\ z[w].claim
    /\ row' = IF Claimable THEN ClaimedRow(w) ELSE row
    /\ z' = [z EXCEPT ![w].claim = FALSE]
    /\ UNCHANGED <<recDue, dbUp, up, frozen, ent, claim, hb, cc, rp, budget, g>>

ZHbExec(w) ==
    /\ dbUp /\ z[w].hb
    /\ row' = IF LiveOf(w, z[w].snap) # {} THEN [row EXCEPT !.lease = TTL] ELSE row
    /\ recDue' = IF TakesPass THEN TTL ELSE recDue
    /\ z' = [z EXCEPT ![w].hb = FALSE, ![w].snap = {}]
    /\ UNCHANGED <<dbUp, up, frozen, ent, claim, hb, cc, rp, budget, g>>

ZCompleteExec(w, n) ==
    /\ dbUp /\ z[w].cc[n].plan # "none"
    /\ CompleteEffect(w, n, z[w].cc[n])
    /\ z' = [z EXCEPT ![w].cc[n] = NoPlan]
    /\ UNCHANGED <<recDue, dbUp, up, frozen, ent, claim, hb, cc, rp, budget>>

-----------------------------------------------------------------------------
WorkerStep(w) ==
    \/ ClaimExec(w) \/ ClaimRecv(w)
    \/ HbExec(w) \/ HbRecv(w)
    \/ RecRun(w) \/ RecRead(w) \/ RecApply(w) \/ RecFail(w)
    \/ \E n \in Execs :
         \/ Start(w, n) \/ HandlerEnd(w, n) \/ TimerFire(w, n)
         \/ CompleteExec(w, n) \/ CompleteRecv(w, n)

FaultStep(w) ==
    \/ Crash(w) \/ Freeze(w) \/ Unfreeze(w)
    \/ ClaimFail(w) \/ HbFail(w) \/ ClaimLate(w) \/ HbLate(w) \/ ZClaimExec(w) \/ ZHbExec(w)
    \/ \E n \in Execs : CompleteFail(w, n) \/ CompleteLate(w, n) \/ ZCompleteExec(w, n)

Next ==
    \/ Tick \/ DbDown \/ DbBack
    \/ \E w \in Workers : WorkerStep(w) \/ FaultStep(w)

Spec == Init /\ [][Next]_vars

\* Every step that is not a fault is taken if it stays possible: processes run, calls return, the clock moves,
\* an outage ends, a frozen process wakes.
Fairness ==
    /\ WF_vars(Tick)
    /\ WF_vars(DbBack)
    /\ \A w \in Workers :
         /\ WF_vars(ClaimExec(w)) /\ WF_vars(ClaimRecv(w))
         /\ WF_vars(HbExec(w)) /\ WF_vars(HbRecv(w))
         /\ WF_vars(RecRun(w)) /\ WF_vars(RecFail(w))
         /\ WF_vars(Unfreeze(w))
         /\ \A n \in Execs :
              /\ WF_vars(Start(w, n)) /\ WF_vars(HandlerEnd(w, n)) /\ WF_vars(TimerFire(w, n))
              /\ WF_vars(CompleteExec(w, n)) /\ WF_vars(CompleteRecv(w, n))

FairSpec == Spec /\ Fairness

-----------------------------------------------------------------------------
(* Properties *)

TypeOK ==
    /\ row.st \in {"Ready", "Executing", "Succeeded", "Failed"}
    /\ row.exec \in 0..MaxExec
    /\ row.owner \in Workers \cup {None}
    /\ row.lease \in -1..TTL
    /\ row.fc \in 0..MaxAttempts
    /\ row.due \in 0..BACKOFF
    /\ recDue \in 0..TTL
    /\ \A w \in Workers, n \in Execs :
         /\ ent[w][n].state \in {"none", "Claimed", "Running", "Finalizing"}
         /\ ent[w][n].dl \in 0..RUNWAY

\* Fence: a completion applied only while the row was Executing under that execution and that worker.
Fence == ~g.late

\* An execution leaves Executing at most once: by its completion or by a reclaim, never both, never twice.
EndOnce == \A n \in Execs : g.ends[n] <= 1

\* A job that reached Succeeded stays Succeeded.
SucceededStays == g.succ => row.st = "Succeeded"

\* One attempt is charged at most one failure, and the row's count is the number of charged attempts, up to
\* MaxAttempts.  A success clears the count, so a Succeeded row is left out.
ChargeOnce == \A n \in Execs : g.charges[n] <= 1
Charged == Cardinality({n \in Execs : g.charges[n] >= 1})
CountExact == row.st # "Succeeded" => row.fc = Min(Charged, MaxAttempts)
FailedMeansSpent == row.st = "Failed" => row.fc >= MaxAttempts

\* An attempt whose token is not cancelled, on a running process, holds the row, and its lease outlasts
\* its own deadline by the unwind margin (TTL - RUNWAY).
RunwayMargin ==
    \A w \in Workers, n \in Execs :
        (Awake(w) /\ ent[w][n].state \in {"Claimed", "Running"} /\ ~ent[w][n].cancelled)
            => (OwnsRow(w, n) /\ row.lease >= ent[w][n].dl + (TTL - RUNWAY))

\* No two attempts of the job have handler code in flight at once, on any process that exists.
Running == {p \in Workers \X Execs : up[p[1]] /\ ent[p[1]][p[2]].state = "Running"}
NoOverlap == Cardinality(Running) <= 1

\* A handler in flight belongs to the execution the row names.
RunningOwns == \A p \in Running : OwnsRow(p[1], p[2])

\* Liveness, under Fairness and a finite fault budget.
ReadyIsClaimed == (row.st = "Ready" /\ row.exec < MaxExec) ~> (row.st # "Ready")
DeadIsReclaimed ==
    \A w \in Workers : (row.st = "Executing" /\ row.owner = w /\ ~up[w]) ~> ~(row.st = "Executing" /\ row.owner = w)
\* A row left Executing with no entry and no answer standing for it (a claim whose answer was lost) is reclaimed.
Unheld(n) ==
    /\ row.st = "Executing" /\ row.exec = n
    /\ \A w \in Workers : row.owner = w => (up[w] /\ ent[w][n].state = "none" /\ claim[w].got # n)
UnheldIsReclaimed == \A n \in Execs : Unheld(n) ~> ~(row.st = "Executing" /\ row.exec = n)

Symmetry == Permutations(Workers)
=============================================================================
