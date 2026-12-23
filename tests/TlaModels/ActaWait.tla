------------------------------- MODULE ActaWait -------------------------------
(***************************************************************************)
(* One job whose handler waits for a signal (or a child's latch) with or   *)
(* without a deadline, or sleeps; an outside caller that raises the        *)
(* signal; claims, reclaims and the attempt's own completion as Suspended. *)
(*                                                                         *)
(* Each action is one database transaction at the instant it holds its     *)
(* locks, or one step of an attempt between two calls.  Every party locks  *)
(* the job's jobs_state row before the checkpoint's row, wait_job_signal   *)
(* FOR SHARE and the rest FOR UPDATE, so two transactions on one job run   *)
(* one after the other; two waits, which share the job's row, take their   *)
(* turns at the checkpoint's.  What can be stale is what a transaction     *)
(* fixed BEFORE it had the row:                                            *)
(*   - now(), the transaction's start (raise_job_signal, wait_job_signal,  *)
(*     arm_or_consume_job_sleep_timer);                                    *)
(*   - the snapshot of the statement that takes the lock, which PostgreSQL *)
(*     reads every row it does not lock from (the completion's eligible    *)
(*     statement, the reclaim's stuck statement).                          *)
(* A raise, a completion as Suspended and a reclaim are two actions for    *)
(* that, a Begin and the one that applies it.  A wait or a sleep is one    *)
(* action, whose now() the fault "stale" makes a tick old.                 *)
(*                                                                         *)
(* Time is the database clock, an integer 0..MaxNow.  NULL is -1.          *)
(* An attempt is named by its execution number; which worker runs it does  *)
(* not matter here (ActaLease covers owners and leases).  A lease that     *)
(* ran out is the flag "lapsed".                                           *)
(*                                                                         *)
(* Source of each action: README.md, "ActaWait action map".                *)
(***************************************************************************)
EXTENDS Integers, FiniteSets, TLC

CONSTANTS
    Program,      \* what the handler does: "signal" (wait for a signal or child latch) or "sleep"
    Kind,         \* "signal" or "child": which rules the raise follows
    Bound,        \* the bound the wait call carries: "none", "length" or "instant"
    Timeout,      \* the length in ticks, or the instant; for a sleep, the delay
    Raises,       \* how many raise calls the outside caller makes
    MaxExec,      \* model bound: no claim past this execution number
    MaxNow,       \* model bound: the clock stops here
    Faults,       \* subset of {"crash", "lose", "lapse", "stale"}
    FaultBudget,  \* fault events allowed in one behaviour
    Mutation      \* "none", or a deliberate break (README.md, "Mutations")

VARIABLES
    now,     \* the database clock
    row,     \* jobs_state: st, exec (execution_number), next (next_run_at_utc)
    lapsed,  \* the current execution's lease has run out
    cp,      \* the awaited checkpoint (or the sleep's timer): st, due, exec
    att,     \* att[n]: the attempt of execution n
    rec,     \* the reclaim call in flight
    rz,      \* rz[i]: the i-th raise call
    budget,  \* fault events left
    g        \* history (ghost) variables, read only by the properties

vars == <<now, row, lapsed, cp, att, rec, rz, budget, g>>

NULL == -1
Execs == 1..MaxExec
RaiseIds == 1..Raises
NoCp == [st |-> "None", due |-> NULL, exec |-> 0]
NoAtt == [pc |-> "none", snap |-> NoCp, due |-> NULL]

Terminal == {"Succeeded", "Failed"}
CanFault == budget > 0

\* The fence of every handler write: the row is Executing under this execution.
Owns(n) == row.st = "Executing" /\ row.exec = n

Init ==
    /\ now = 0
    /\ row = [st |-> "Ready", exec |-> 0, next |-> 0]
    /\ lapsed = FALSE
    /\ cp = NoCp
    /\ att = [n \in Execs |-> NoAtt]
    /\ rec = [ph |-> "idle", snap |-> NoCp]
    /\ rz = [i \in RaiseIds |-> [ph |-> "todo", vnow |-> 0]]
    /\ budget = FaultBudget
    /\ g = [late |-> FALSE, outs |-> {}, accepted |-> FALSE]

Tick ==
    /\ now < MaxNow /\ rec.ph = "idle"
    /\ now' = now + 1
    /\ UNCHANGED <<row, lapsed, cp, att, rec, rz, budget, g>>

-----------------------------------------------------------------------------
(* claim_jobs: a Ready or Suspended row whose next run is due becomes Executing under the next number.  The   *)
(* next run is left as it was.  With "lose" the answer does not reach the worker and no attempt starts.       *)
Claim ==
    /\ row.st \in (IF Mutation = "claimSkipsSuspended" THEN {"Ready"} ELSE {"Ready", "Suspended"})
    /\ row.next # NULL /\ row.next <= now /\ row.exec < MaxExec
    /\ row' = [row EXCEPT !.st = "Executing", !.exec = @ + 1]
    /\ lapsed' = FALSE
    /\ \/ /\ att' = [att EXCEPT ![row.exec + 1] = [NoAtt EXCEPT !.pc = "run"]]
          /\ UNCHANGED budget
       \/ /\ "lose" \in Faults /\ CanFault
          /\ budget' = budget - 1
          /\ UNCHANGED att
    /\ UNCHANGED <<now, cp, rec, rz, g>>

-----------------------------------------------------------------------------
(* The attempt's wait: one wait_job_signal transaction.  v is now() as the transaction read it, its start;    *)
(* with "stale" it is a tick old (the call waited for a lock).                                                 *)
Starts == {now} \cup (IF "stale" \in Faults /\ now > 0 THEN {now - 1} ELSE {})

ArmDue(v) == CASE Bound = "none" -> NULL [] Bound = "length" -> v + Timeout [] OTHER -> Timeout
ArmSt(v) == IF ArmDue(v) # NULL /\ ArmDue(v) <= v THEN "Expired" ELSE "Pending"

\* What the call leaves in the checkpoint, and what it answers.
WaitResult(n, v) ==
    CASE cp.st = "None" ->
           [cp |-> [st |-> ArmSt(v), due |-> ArmDue(v), exec |-> n],
            out |-> IF ArmSt(v) = "Expired" THEN "timeout" ELSE "suspend"]
      [] cp.st = "Set" -> [cp |-> cp, out |-> "set"]
      [] cp.st = "Expired" -> [cp |-> cp, out |-> "timeout"]
      [] cp.st = "Pending" /\ cp.due # NULL /\ cp.due <= v ->
           [cp |-> [cp EXCEPT !.st = "Expired", !.exec = n], out |-> "timeout"]
      [] cp.st = "Pending" /\ cp.due = NULL /\ ArmDue(v) # NULL ->
           [cp |-> [st |-> ArmSt(v), due |-> ArmDue(v), exec |-> n],
            out |-> IF ArmSt(v) = "Expired" THEN "timeout" ELSE "suspend"]
      [] OTHER -> [cp |-> cp, out |-> "suspend"]

\* The answer reaches the handler, or with "lose" it does not and the attempt fails on the error.
Answer(n, pc, due, out) ==
    \/ /\ att' = [att EXCEPT ![n] = [pc |-> pc, snap |-> NoCp, due |-> due]]
       /\ g' = [g EXCEPT !.late = @ \/ ~Owns(n), !.outs = IF out \in {"set", "timeout"} THEN @ \cup {out} ELSE @]
       /\ UNCHANGED budget
    \/ /\ "lose" \in Faults /\ CanFault
       /\ att' = [att EXCEPT ![n] = [NoAtt EXCEPT !.pc = "fail"]]
       /\ g' = [g EXCEPT !.late = @ \/ ~Owns(n)]
       /\ budget' = budget - 1

Fenced(n) ==
    /\ att' = [att EXCEPT ![n] = NoAtt]
    /\ UNCHANGED <<row, cp, budget, g>>

WaitCall(n) ==
    /\ Program = "signal" /\ att[n].pc = "run"
    /\ IF ~Owns(n) /\ Mutation # "noWaitFence"
       THEN Fenced(n)
       ELSE \E v \in Starts :
              LET r == WaitResult(n, v) IN
              /\ cp' = r.cp
              /\ row' = row
              /\ Answer(n, IF r.out = "suspend" THEN "suspend" ELSE "finish", NULL, r.out)
    /\ UNCHANGED <<now, lapsed, rec, rz>>

(* The attempt's sleep: one arm_or_consume_job_sleep_timer transaction, the job's row locked FOR UPDATE.     *)
SleepCall(n) ==
    /\ Program = "sleep" /\ att[n].pc = "run"
    /\ IF ~Owns(n) /\ Mutation # "noWaitFence"
       THEN Fenced(n)
       ELSE \E v \in Starts :
              CASE cp.st = "Pending" /\ cp.due > v ->
                     /\ cp' = cp /\ row' = row
                     /\ Answer(n, "sleeps", cp.due, "suspend")
                [] cp.st = "Pending" /\ cp.due <= v ->
                     /\ cp' = [cp EXCEPT !.st = "Consumed", !.exec = n]
                     /\ row' = IF row.st = "Executing" THEN [row EXCEPT !.next = NULL] ELSE row
                     /\ Answer(n, "finish", NULL, "continue")
                [] cp.st = "Consumed" ->
                     /\ cp' = cp /\ row' = row
                     /\ Answer(n, "finish", NULL, "continue")
                [] OTHER ->
                     /\ cp' = [st |-> "Pending", due |-> v + Timeout, exec |-> n]
                     /\ row' = row
                     /\ Answer(n, "sleeps", v + Timeout, "suspend")
    /\ UNCHANGED <<now, lapsed, rec, rz>>

-----------------------------------------------------------------------------
(* complete_executions.  A completion applies only to the row it claimed: Executing, under its number.        *)

\* The statement that will lock the row and the awaited checkpoint starts, and takes its snapshot.
CompBegin(n) ==
    /\ att[n].pc = "suspend"
    /\ att' = [att EXCEPT ![n] = [pc |-> "landing", snap |-> cp, due |-> NULL]]
    /\ UNCHANGED <<now, row, lapsed, cp, rec, rz, budget, g>>

\* It has both locks.  The awaited checkpoint is read as locked, so as committed now; a wait with no checkpoint,
\* or one already Set, lands Ready, any other Suspended on the checkpoint's due.
CompSuspend(n) ==
    /\ att[n].pc = "landing"
    /\ LET s == IF Mutation = "noCheckpointLock" THEN att[n].snap ELSE cp
           next == IF Mutation = "suspendDropsDue" THEN NULL ELSE s.due
       IN row' = IF ~Owns(n) THEN row
                 ELSE IF s.st \in {"Set", "None"} THEN [row EXCEPT !.st = "Ready", !.next = now]
                 ELSE [row EXCEPT !.st = "Suspended", !.next = next]
    /\ att' = [att EXCEPT ![n] = NoAtt]
    /\ UNCHANGED <<now, lapsed, cp, rec, rz, budget, g>>

\* A sleep lands Ready on the timer's due, which the call answered.
CompSleep(n) ==
    /\ att[n].pc = "sleeps"
    /\ row' = IF ~Owns(n) THEN row
              ELSE IF Mutation = "sleepDropsDue" THEN [row EXCEPT !.st = "Suspended", !.next = NULL]
              ELSE [row EXCEPT !.st = "Ready", !.next = att[n].due]
    /\ att' = [att EXCEPT ![n] = NoAtt]
    /\ UNCHANGED <<now, lapsed, cp, rec, rz, budget, g>>

\* The handler went on past the wait and returned.
CompFinish(n) ==
    /\ att[n].pc = "finish"
    /\ row' = IF Owns(n) THEN [row EXCEPT !.st = "Succeeded", !.next = NULL] ELSE row
    /\ att' = [att EXCEPT ![n] = NoAtt]
    /\ UNCHANGED <<now, lapsed, cp, rec, rz, budget, g>>

\* The attempt failed and is retried.
CompFail(n) ==
    /\ att[n].pc = "fail"
    /\ row' = IF Owns(n) THEN [row EXCEPT !.st = "Ready", !.next = now] ELSE row
    /\ att' = [att EXCEPT ![n] = NoAtt]
    /\ UNCHANGED <<now, lapsed, cp, rec, rz, budget, g>>

\* The worker dies: the attempt writes nothing more.
Crash(n) ==
    /\ "crash" \in Faults /\ CanFault /\ att[n].pc # "none"
    /\ att' = [att EXCEPT ![n] = NoAtt]
    /\ budget' = budget - 1
    /\ UNCHANGED <<now, row, lapsed, cp, rec, rz, g>>

-----------------------------------------------------------------------------
(* The lease runs out, and reclaim_stuck_jobs takes the row back.                                             *)
Lapse ==
    /\ "lapse" \in Faults /\ CanFault /\ row.st = "Executing" /\ ~lapsed
    /\ lapsed' = TRUE
    /\ budget' = budget - 1
    /\ UNCHANGED <<now, row, cp, att, rec, rz, g>>

\* The "stuck" statement starts: its snapshot is where it reads the checkpoint from, which it does not lock.
RecBegin ==
    /\ rec.ph = "idle" /\ row.st = "Executing" /\ lapsed
    /\ rec' = [ph |-> "mid", snap |-> cp]
    /\ UNCHANGED <<now, row, lapsed, cp, att, rz, budget, g>>

\* It locks the row and judges it again.  An attempt that expired its own wait is not charged when the snapshot
\* shows the expiry, under this execution and on the row's deadline: the job goes back to Suspended on the
\* same, past, deadline.  Any other goes back Ready now.
RecApply ==
    /\ rec.ph = "mid"
    /\ LET s == rec.snap
           resolved == /\ Program = "signal" /\ s.st = "Expired"
                       /\ s.due # NULL /\ s.due = row.next /\ s.exec = row.exec
       IN IF row.st = "Executing" /\ lapsed
          THEN /\ row' = IF resolved THEN [row EXCEPT !.st = "Suspended"]
                         ELSE [row EXCEPT !.st = "Ready", !.next = IF Mutation = "reclaimKeepsNext" THEN @ ELSE now]
               /\ lapsed' = FALSE
          ELSE UNCHANGED <<row, lapsed>>
    /\ rec' = [ph |-> "idle", snap |-> NoCp]
    /\ UNCHANGED <<now, cp, att, rz, budget, g>>

-----------------------------------------------------------------------------
(* raise_job_signal.  now() is read when the transaction starts; the job's row is locked FOR UPDATE after.    *)
RaiseBegin(i) ==
    /\ Program = "signal" /\ rz[i].ph = "todo"
    /\ rz' = [rz EXCEPT ![i] = [ph |-> "begun", vnow |-> now]]
    /\ UNCHANGED <<now, row, lapsed, cp, att, rec, budget, g>>

\* A signal: the first raise wins, a raise at or past the deadline is refused, a finished job takes none.
\* A child's latch: it is written again when a restarted child lands again, and never over an Expired one.
Refused(i) ==
    IF Kind = "signal"
    THEN \/ row.st \in Terminal
         \/ cp.st \in {"Set", "Expired"} /\ Mutation # "raiseOverExpired"
         \/ cp.st = "Pending" /\ cp.due # NULL /\ cp.due <= rz[i].vnow
    ELSE cp.st = "Expired"

RaiseApply(i) ==
    /\ rz[i].ph = "begun"
    /\ IF Refused(i)
       THEN UNCHANGED <<row, cp, g>>
       ELSE /\ cp' = [cp EXCEPT !.st = "Set", !.exec = 0]
            /\ row' = IF row.st = "Suspended" /\ cp.st = "Pending" /\ Mutation # "raiseNoWake"
                      THEN [row EXCEPT !.st = "Ready", !.next = rz[i].vnow] ELSE row
            /\ g' = [g EXCEPT !.accepted = TRUE]
    /\ rz' = [rz EXCEPT ![i].ph = "done"]
    /\ UNCHANGED <<now, lapsed, att, rec, budget>>

-----------------------------------------------------------------------------
Next ==
    \/ Tick \/ Claim \/ Lapse \/ RecBegin \/ RecApply
    \/ \E n \in Execs : WaitCall(n) \/ SleepCall(n) \/ CompBegin(n) \/ CompSuspend(n) \/ CompSleep(n)
                        \/ CompFinish(n) \/ CompFail(n) \/ Crash(n)
    \/ \E i \in RaiseIds : RaiseBegin(i) \/ RaiseApply(i)

Spec == Init /\ [][Next]_vars

\* Every step that is not a fault is taken if it stays possible, apart from the start of a raise, which is the
\* outside caller's to make or not.  An attempt that died, or never started, is
\* reclaimed only when its lease lapses, which costs a fault event; FreeLapse lets the liveness runs give
\* such a row its lapse for free.
Orphan == row.st = "Executing" /\ att[row.exec].pc = "none" /\ ~lapsed
FreeLapse ==
    /\ Orphan
    /\ lapsed' = TRUE
    /\ UNCHANGED <<now, row, cp, att, rec, rz, budget, g>>

FairNext == Next \/ FreeLapse
Fairness ==
    /\ WF_vars(Tick) /\ WF_vars(Claim) /\ WF_vars(RecBegin) /\ WF_vars(RecApply) /\ WF_vars(FreeLapse)
    /\ \A n \in Execs :
         /\ WF_vars(WaitCall(n)) /\ WF_vars(SleepCall(n)) /\ WF_vars(CompBegin(n)) /\ WF_vars(CompSuspend(n))
         /\ WF_vars(CompSleep(n)) /\ WF_vars(CompFinish(n)) /\ WF_vars(CompFail(n))
    /\ \A i \in RaiseIds : WF_vars(RaiseApply(i))
FairSpec == Init /\ [][FairNext]_vars /\ Fairness

-----------------------------------------------------------------------------
(* Properties *)

TypeOK ==
    /\ now \in 0..MaxNow
    /\ row.st \in {"Ready", "Executing", "Suspended", "Succeeded", "Failed"}
    /\ row.exec \in 0..MaxExec
    /\ cp.st \in {"None", "Pending", "Set", "Expired", "Consumed"}

\* Fence: a wait or a sleep call got past the fence only for the execution that held the row.
Fence == ~g.late

\* No lost wake-up, as a state: a Suspended job can still be released.  Its checkpoint is Pending and the row's
\* next run is the checkpoint's deadline, so a raise before the deadline or the claim at it releases the job; or
\* its checkpoint is Expired and the job is due now.
NoLostWake ==
    row.st = "Suspended" =>
        \/ cp.st = "Pending" /\ row.next = cp.due
        \/ cp.st = "Expired" /\ row.next # NULL /\ row.next <= now

\* A Ready job has a next run (ck_jobs_state_ready_due), so a claim can find it.
ReadyHasDue == row.st = "Ready" => row.next # NULL

\* A sleep that is still pending while no attempt holds the job leaves it Ready, due no later than the sleep
\* or already due.  CompFail retries a failed attempt at once; the engine's retry backoff is not modelled.
SleepWakes ==
    (Program = "sleep" /\ cp.st = "Pending" /\ row.st # "Executing")
        => (row.st = "Ready" /\ row.next # NULL /\ (row.next <= cp.due \/ row.next <= now))

\* One wait resolves one way for every attempt: never Set for one and TimedOut for another.
OneOutcome == ~({"set", "timeout"} \subseteq g.outs)

\* Liveness: a raise that was applied reaches a handler, unless the job ended or the model's bound stopped it.
Stopped == row.st \in Terminal \/ (row.exec = MaxExec /\ row.st # "Executing")
RaiseIsSeen == g.accepted ~> ("set" \in g.outs \/ Stopped)

\* Liveness: a deadline that passed resolves the wait, by a raise that won or by the timeout.
DeadlineFires ==
    (Program = "signal" /\ cp.st = "Pending" /\ cp.due # NULL /\ cp.due <= now) ~> (cp.st # "Pending" \/ Stopped)

\* Liveness: a sleep that came due is consumed.
SleepEnds == (Program = "sleep" /\ cp.st = "Pending" /\ cp.due <= now) ~> (cp.st # "Pending" \/ Stopped)
=============================================================================
