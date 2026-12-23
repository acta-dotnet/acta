------------------------------- MODULE ActaStep -------------------------------
(***************************************************************************)
(* One job whose handler runs one named step, across attempts: the step's  *)
(* start (start_job_step), its body, and its record (record_job_step),     *)
(* against reclaim, a later attempt's replay, lost answers and requests    *)
(* the database runs late.                                                 *)
(*                                                                         *)
(* Each database call is one transaction.  A step call share-locks the     *)
(* job's jobs_state row (the execution fence) to its commit, and a claim   *)
(* or a reclaim needs that row exclusively, so a step call and a change of *)
(* the row's execution never overlap: each call is one atomic step here.   *)
(* What is not atomic is the handler: the body runs between two calls, and *)
(* an answer can be lost after its call committed.                         *)
(*                                                                         *)
(* An attempt is named by its execution number.  A lease that ran out is   *)
(* the flag "lapsed"; ActaLease covers leases and owners.                  *)
(*                                                                         *)
(* Source of each action: README.md, "ActaStep action map".                *)
(***************************************************************************)
EXTENDS Integers, FiniteSets, TLC

CONSTANTS
    Mode,         \* the step call: "ordinary", "recordStart" or "atMostOnce"
    CallRetries,  \* how often the HANDLER catches a failed step call and calls the step again in the same attempt
    MaxExec,      \* model bound: no claim past this execution number
    Faults,       \* subset of {"crash", "lose", "lapse", "late", "throw"}
    FaultBudget,  \* fault events allowed in one behaviour
    Mutation      \* "none", or a deliberate break (README.md, "Mutations")

VARIABLES
    row,     \* jobs_state: st, exec (execution_number)
    lapsed,  \* the current execution's lease has run out
    step,    \* the steps row of the name: st, ver (version)
    att,     \* att[n]: the attempt of execution n
    zq,      \* requests whose worker gave up on them, which the database may still run
    budget,  \* fault events left
    g        \* history (ghost) variables, read only by the properties

vars == <<row, lapsed, step, att, zq, budget, g>>

Execs == 1..MaxExec
NoStep == [st |-> "None", ver |-> 0]
NoAtt == [pc |-> "none", stored |-> FALSE, ver |-> -1, tries |-> 0, sawSucc |-> FALSE, wrote |-> FALSE]
\* pc: none, begin (before the first step call), call, body, record, recordFail, finish, fail, failFinal
\* stored: the name is in _storedSteps; ver: the version start_job_step answered, -1 when no start was asked
\* sawSucc (ghost): the step was recorded when this execution was claimed; wrote (ghost): this attempt's record landed

CanFault == budget > 0
Owns(n) == row.st = "Executing" /\ row.exec = n
Fenced(n) == ~Owns(n) /\ Mutation # "noStepFence"

Init ==
    /\ row = [st |-> "Ready", exec |-> 0]
    /\ lapsed = FALSE
    /\ step = NoStep
    /\ att = [n \in Execs |-> NoAtt]
    /\ zq = {}
    /\ budget = FaultBudget
    /\ g = [bodies |-> 0, rerun |-> FALSE, late |-> FALSE, unstable |-> FALSE]

-----------------------------------------------------------------------------
(* The database's side of the two step calls: the new steps row, and the answer.                              *)

\* start_job_step.  An absent row is inserted Pending and the body is invoked.  A Pending row entered again is
\* interrupted under at-most-once and invoked again otherwise.
StartResult ==
    CASE step.st = "None" -> [step |-> [st |-> "Pending", ver |-> 0], out |-> "invoke", ver |-> 0]
      [] step.st = "Succeeded" -> [step |-> step, out |-> "replay", ver |-> step.ver]
      [] step.st = "Failed" -> [step |-> step, out |-> "failed", ver |-> step.ver]
      [] step.st = "Interrupted" -> [step |-> step, out |-> "interrupted", ver |-> step.ver]
      [] step.st = "Pending" /\ Mode = "atMostOnce" /\ Mutation # "noInterrupt" ->
           [step |-> [st |-> "Interrupted", ver |-> step.ver + 1], out |-> "interrupted", ver |-> step.ver + 1]
      [] OTHER -> [step |-> step, out |-> "invoke", ver |-> step.ver]

\* record_job_step.  With no version (no start was asked) the success is inserted only while no row holds the
\* name; with one, the row is updated only at that version.
RecordResult(ver, ok) ==
    IF ver = -1
    THEN IF step.st = "None" THEN [step |-> [st |-> "Succeeded", ver |-> 0], out |-> "written"]
         ELSE [step |-> step, out |-> "stale"]
    ELSE IF step.st # "None" /\ (step.ver = ver \/ Mutation = "noVersionCheck")
         THEN [step |-> [st |-> IF ok THEN "Succeeded" ELSE "Failed", ver |-> step.ver + 1], out |-> "written"]
         ELSE [step |-> step, out |-> "stale"]

\* History: a write that reached the row from an execution that did not hold it, and a settled row that changed.
Note(n, new) ==
    [g EXCEPT !.late = @ \/ (new # step /\ ~Owns(n)),
              !.unstable = @ \/ (new # step /\ step.st \in {"Succeeded", "Interrupted"})]

-----------------------------------------------------------------------------
(* claim_jobs and reclaim_stuck_jobs, as far as a step sees them.                                             *)
Claim ==
    /\ row.st = "Ready" /\ row.exec < MaxExec
    /\ row' = [st |-> "Executing", exec |-> row.exec + 1]
    /\ lapsed' = FALSE
    /\ att' = [att EXCEPT ![row.exec + 1] = [NoAtt EXCEPT !.pc = "begin", !.sawSucc = (step.st = "Succeeded")]]
    /\ UNCHANGED <<step, zq, budget, g>>

Lapse ==
    /\ "lapse" \in Faults /\ CanFault /\ row.st = "Executing" /\ ~lapsed
    /\ lapsed' = TRUE
    /\ budget' = budget - 1
    /\ UNCHANGED <<row, step, att, zq, g>>

Reclaim ==
    /\ row.st = "Executing" /\ lapsed
    /\ row' = [row EXCEPT !.st = "Ready"]
    /\ lapsed' = FALSE
    /\ UNCHANGED <<step, att, zq, budget, g>>

-----------------------------------------------------------------------------
(* The handler.                                                                                               *)

\* A step call failed with an error that says nothing about its outcome.  The handler lets it fail the attempt,
\* or catches it and calls the step again.
CallFailed(n) ==
    \/ att' = [att EXCEPT ![n].pc = "fail"]
    \/ /\ att[n].tries < CallRetries
       /\ att' = [att EXCEPT ![n].pc = "call", ![n].tries = @ + 1]

\* TryGetPreloadedStepAsync: an execution after the first reads the job's step rows once, under the fence in
\* the query's WHERE.  A recorded step answers from that read; any other row is left to start_job_step.
Preload(n) ==
    /\ att[n].pc = "begin"
    /\ IF n = 1 \/ Mutation = "noPreload" THEN att' = [att EXCEPT ![n].pc = "call"]
       ELSE IF ~Owns(n) THEN att' = [att EXCEPT ![n] = NoAtt]
       ELSE IF step.st = "Succeeded" THEN att' = [att EXCEPT ![n].pc = "finish"]
       ELSE att' = [att EXCEPT ![n].pc = "call", ![n].stored = (step.st # "None")]
    /\ UNCHANGED <<row, lapsed, step, zq, budget, g>>

AsksStart(n) == Mode \in {"atMostOnce", "recordStart"} \/ att[n].stored

\* RunStepImplAsync with no start to ask: the body runs at once.
SkipStart(n) ==
    /\ att[n].pc = "call" /\ ~AsksStart(n)
    /\ att' = [att EXCEPT ![n].pc = "body", ![n].ver = -1]
    /\ g' = [g EXCEPT !.bodies = IF @ < 2 THEN @ + 1 ELSE @, !.rerun = @ \/ att[n].sawSucc \/ att[n].wrote]
    /\ UNCHANGED <<row, lapsed, step, zq, budget>>

\* start_job_step, then RememberStored and the switch on its answer.
StartCall(n) ==
    /\ att[n].pc = "call" /\ AsksStart(n)
    /\ IF Fenced(n)
       THEN /\ att' = [att EXCEPT ![n] = NoAtt]
            /\ UNCHANGED <<step, zq, budget, g>>
       ELSE LET r == StartResult IN
            \/ \* the answer arrives; a Failed row is thrown as StepFailedException, which RecordCall says more of
               /\ step' = r.step
               /\ att' = [att EXCEPT ![n].stored = TRUE, ![n].ver = r.ver,
                                     ![n].pc = CASE r.out = "invoke" -> "body"
                                                 [] r.out = "replay" -> "finish"
                                                 [] r.out = "failed" -> "fail"
                                                 [] OTHER -> "failFinal"]
               /\ g' = [Note(n, r.step) EXCEPT
                          !.bodies = IF r.out = "invoke" /\ @ < 2 THEN @ + 1 ELSE @,
                          !.rerun = @ \/ (r.out = "invoke" /\ (att[n].sawSucc \/ att[n].wrote))]
               /\ UNCHANGED <<zq, budget>>
            \/ \* the call ran and its answer is lost
               /\ "lose" \in Faults /\ CanFault
               /\ step' = r.step
               /\ g' = Note(n, r.step)
               /\ CallFailed(n)
               /\ budget' = budget - 1
               /\ UNCHANGED zq
            \/ \* the handler gives up on the call, which runs later
               /\ "late" \in Faults /\ CanFault
               /\ zq' = zq \cup {[kind |-> "start", n |-> n, ver |-> -1, ok |-> TRUE]}
               /\ CallFailed(n)
               /\ budget' = budget - 1
               /\ UNCHANGED <<step, g>>
    /\ UNCHANGED <<row, lapsed>>

\* The body returns, or throws.  An ordinary body's failure fails the attempt; an at-most-once body's failure
\* is recorded first.
Body(n) ==
    /\ att[n].pc = "body"
    /\ \/ att' = [att EXCEPT ![n].pc = "record"]
       \/ /\ "throw" \in Faults
          /\ att' = [att EXCEPT ![n].pc = IF Mode = "atMostOnce" THEN "recordFail" ELSE "fail"]
    /\ UNCHANGED <<row, lapsed, step, zq, budget, g>>

\* record_job_step with the body's success (pc "record") or an at-most-once body's failure (pc "recordFail").
\* InvokeStepAsync calls RememberStored for a step with no start before its record is sent, so a record that
\* fails leaves the name remembered; the mutation rememberAfterAnswer calls it only once a record has answered
\* that it wrote.
RecordCall(n) ==
    /\ att[n].pc \in {"record", "recordFail"}
    /\ LET ok == att[n].pc = "record"
           remembered == [att EXCEPT ![n].stored = @ \/ Mutation # "rememberAfterAnswer"]
       IN IF Fenced(n)
          THEN /\ att' = [att EXCEPT ![n] = NoAtt]
               /\ UNCHANGED <<step, zq, budget, g>>
          ELSE LET r == RecordResult(att[n].ver, ok) IN
               \/ \* the answer arrives and the record was written: the success ends the call, a recorded failure
                  \* is thrown as StepFailedException.  The engine fails the job for good on that exception unless
                  \* the handler catches it and fails another way; here the attempt always fails and is retried,
                  \* which is the wider of the two: the attempts that follow meet the Failed row.  A handler
                  \* that catches it and returns is not modelled.
                  /\ r.out = "written"
                  /\ step' = r.step
                  /\ att' = [att EXCEPT ![n].stored = TRUE, ![n].wrote = @ \/ ok, ![n].pc = IF ok THEN "finish" ELSE "fail"]
                  /\ g' = Note(n, r.step)
                  /\ UNCHANGED <<zq, budget>>
               \/ \* the answer arrives and nothing was written: StepOwnershipLostException
                  /\ r.out = "stale"
                  /\ IF Mutation = "staleIsSuccess" /\ ok THEN att' = [att EXCEPT ![n].pc = "finish"]
                     ELSE \/ att' = [remembered EXCEPT ![n].pc = "fail"]
                          \/ /\ att[n].tries < CallRetries
                             /\ att' = [remembered EXCEPT ![n].pc = "call", ![n].tries = @ + 1]
                  /\ UNCHANGED <<step, zq, budget, g>>
               \/ \* the record ran and its answer is lost
                  /\ "lose" \in Faults /\ CanFault
                  /\ step' = r.step
                  /\ g' = Note(n, r.step)
                  /\ \/ att' = [remembered EXCEPT ![n].pc = "fail", ![n].wrote = @ \/ (ok /\ r.out = "written")]
                     \/ /\ att[n].tries < CallRetries
                        /\ att' = [remembered EXCEPT ![n].pc = "call", ![n].tries = @ + 1,
                                                     ![n].wrote = @ \/ (ok /\ r.out = "written")]
                  /\ budget' = budget - 1
                  /\ UNCHANGED zq
               \/ \* the handler gives up on the record, which runs later
                  /\ "late" \in Faults /\ CanFault
                  /\ zq' = zq \cup {[kind |-> "record", n |-> n, ver |-> att[n].ver, ok |-> ok]}
                  /\ \/ att' = [remembered EXCEPT ![n].pc = "fail"]
                     \/ /\ att[n].tries < CallRetries
                        /\ att' = [remembered EXCEPT ![n].pc = "call", ![n].tries = @ + 1]
                  /\ budget' = budget - 1
                  /\ UNCHANGED <<step, g>>
    /\ UNCHANGED <<row, lapsed>>

\* A request nobody waits for runs: the same transaction, the same fence.
LateExec(q) ==
    /\ q \in zq
    /\ zq' = zq \ {q}
    /\ IF Fenced(q.n) THEN UNCHANGED <<step, g, att>>
       ELSE LET new == IF q.kind = "start" THEN StartResult.step ELSE RecordResult(q.ver, q.ok).step IN
            /\ step' = new
            /\ g' = Note(q.n, new)
            /\ att' = [att EXCEPT ![q.n].wrote = @ \/ (q.kind = "record" /\ q.ok /\ new # step /\ att[q.n].pc # "none")]
    /\ UNCHANGED <<row, lapsed, budget>>

\* complete_executions: the handler returned, the attempt failed and is retried, or it failed for good.
Complete(n) ==
    /\ att[n].pc \in {"finish", "fail", "failFinal"}
    /\ row' = IF ~Owns(n) THEN row
              ELSE [row EXCEPT !.st = CASE att[n].pc = "finish" -> "Succeeded"
                                        [] att[n].pc = "fail" -> "Ready"
                                        [] OTHER -> "Failed"]
    /\ lapsed' = IF Owns(n) THEN FALSE ELSE lapsed
    /\ att' = [att EXCEPT ![n] = NoAtt]
    /\ UNCHANGED <<step, zq, budget, g>>

Crash(n) ==
    /\ "crash" \in Faults /\ CanFault /\ att[n].pc # "none"
    /\ att' = [att EXCEPT ![n] = NoAtt]
    /\ budget' = budget - 1
    /\ UNCHANGED <<row, lapsed, step, zq, g>>

Next ==
    \/ Claim \/ Lapse \/ Reclaim
    \/ \E n \in Execs : Preload(n) \/ SkipStart(n) \/ StartCall(n) \/ Body(n) \/ RecordCall(n) \/ Complete(n) \/ Crash(n)
    \/ \E q \in zq : LateExec(q)

Spec == Init /\ [][Next]_vars

-----------------------------------------------------------------------------
(* Properties *)

TypeOK ==
    /\ row.st \in {"Ready", "Executing", "Succeeded", "Failed"}
    /\ row.exec \in 0..MaxExec
    /\ step.st \in {"None", "Pending", "Succeeded", "Failed", "Interrupted"}
    /\ g.bodies \in 0..2

\* Fence: a step call changed the step's row only for the execution that held the job.
Fence == ~g.late

\* An at-most-once step's body starts at most once across all attempts.
AtMostOnce == Mode = "atMostOnce" => g.bodies <= 1

\* A recorded step never runs again: no body starts in an execution claimed after the step was recorded,
\* nor in the attempt that recorded it.  (A superseded attempt still running beside a newer one is the
\* overlap ActaLease reports, not this.)
RecordedNeverReruns == ~g.rerun

\* A step that is Succeeded or Interrupted keeps its row.
SettledStays == ~g.unstable

\* A job that Succeeded recorded its step.
SucceededMeansRecorded == row.st = "Succeeded" => step.st = "Succeeded"
=============================================================================
