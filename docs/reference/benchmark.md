# Acta 1.0.0-rc.16: benchmark and release validation

The 1.0.0-rc.16 release evidence, measured by the project on its own machine: an Acta Verify release run on `697889a3e` on PostgreSQL, SQL Server, and SQLite, and a rerun of the whole suite on SQL Server on `3e3508502`. Every correctness, fault, and chaos scenario passed, every trial's ledger passed the ledger checks, and every performance floor held.

- The first run stopped short on SQL Server. Two of Verify's ledger checks compared text in two collations, which SQL Server refuses, so every SQL Server case was left incomplete and none failed. The fix, `3e3508502`, changes only Verify and its test, and SQL Server was run again whole on that commit, 3 h 7 min alone on the machine. Its results stand for SQL Server on this page.
- `697889a3e` is the release branch before its commits were squashed, and its tree is the tree of `605d5aeae`. Changed after the runs: the dashboard's layout in wider fonts than Windows has (the Overview's time column and a phone's lineage line) and its tests, CI configuration, Verify's publish, which takes a database's whole rerun as its results, and documentation. The engine, the schema, and the providers are the ones measured, and the full gates passed on the tagged tree.
- PostgreSQL's four workers held 15,000/s offered in all three 30 s passes and in the 120 s confirmation, completing 15,049 jobs a second with p99 1.1 s. One worker, woken in process, completed 7,500 a second with p99 52 ms. SQL Server held 5,000/s on four workers (4,991 a second, p99 936 ms) and on one (5,003, p99 877 ms). SQLite held 250 a second on one worker with p99 113 ms.
- Both PostgreSQL sixteen-worker ladders held every written rate up to 15,000/s: 15,314 jobs a second on two namespaces with p99 714 ms, and 15,213 on one with p99 882 ms.
- The crash-recovery chaos runs finished a million jobs each on PostgreSQL and SQL Server while a worker was killed every five seconds, with 84 and 82 busy kills reclaimed, and ten thousand on SQLite with 50.
- This is measurement version 3, as in rc.15, and `acta-verify compare` sets each run beside rc.15's, all on .NET 10.0.15. All 227 scenario runs they share passed both times, and the three scenarios new in rc.16 ran only here. Of the 94 measured cells, 28 read faster, 47 the same, and 19 slower, each from one run per release, and the tool's verdict word for that is "regression".
- Sixteen of the nineteen are p99s at rates both runs held, each inside its floor. One of them was run again: PostgreSQL's hot lane, p99 373 ms at 120/s against rc.15's 90 ms, which alone on fresh containers held 120/s on rc.15 (p99 67 ms) and 180/s on rc.16 (p99 28 ms). Three are rates: PostgreSQL's four-worker drain, 38,071 a second against 43,330; SQLite's one-worker drain, 5,955 against 7,085; and SQL Server's hot lane, which held 150/s against 200/s.
- The three were run on both releases in turn, twice each. PostgreSQL's four-worker drain read 35,686 and 46,727 a second on rc.15 and 42,055 and 44,983 on rc.16. SQLite's one-worker drain read 6,089 and 7,311 on rc.15 and 7,501 and 7,513 on rc.16. SQL Server's hot lane held 200/s on rc.15 and missed it on rc.16 in the first pair (183 a second), and the other way round in the second (193 on rc.15, 200 held on rc.16). No gap held up.

# Acta Verify: PASS after reruns

The release suite on PostgreSQL, SQL Server, SQLite, commit `697889a3e`, started 2026-12-05 21:08 UTC, 6 h 18 min, on Intel(R) Core(TM) i9-14900K. SQL Server's results are from its rerun, started 2026-12-06 07:05 UTC, on commit `3e3508502`, which changes only Verify and the tests.

| | PostgreSQL | SQL Server | SQLite |
|---|---|---|---|
| Correctness | pass | pass | pass |
| Crash-recovery chaos | pass, 1,000,000 jobs, 84 busy kills reclaimed | pass, 1,000,000 jobs, 82 busy kills reclaimed | pass, 10,000 jobs, 50 busy kills reclaimed |
| Ledger checks | pass, 166 trials checked | pass, 155 trials checked | pass, 133 trials checked |
| Performance floors | held | held | held |
| Drain | 82,687 jobs/s | 46,717 jobs/s | 6,566 jobs/s |
| Throughput | 15,049 jobs/s | 4,991 jobs/s | 250 jobs/s |
| Throughput, one worker | 7,500 jobs/s | 5,003 jobs/s | not written |

> **15,049 fully executed, durably completed jobs per second** on PostgreSQL: 4 workers polling for work, one job per enqueue call, held 3 × 30 s and 120 s at 15,000/s offered, p99 1.1 s, Intel(R) Core(TM) i9-14900K.

> **4,991 fully executed, durably completed jobs per second** on SQL Server: 4 workers polling for work, one job per enqueue call, held 3 × 30 s and 120 s at 5,000/s offered, p99 936 ms, Intel(R) Core(TM) i9-14900K.

> **250 fully executed, durably completed jobs per second** on SQLite: 1 worker, woken in process, one job per enqueue call, held 3 × 30 s and 120 s at 250/s offered, p99 113 ms, Intel(R) Core(TM) i9-14900K.

> **7,500 fully executed, durably completed jobs per second** on PostgreSQL: 1 worker, woken in process, one job per enqueue call, held 3 × 30 s and 120 s at 7,500/s offered, p99 52 ms, Intel(R) Core(TM) i9-14900K.

> **5,003 fully executed, durably completed jobs per second** on SQL Server: 1 worker, woken in process, one job per enqueue call, held 3 × 30 s and 120 s at 5,000/s offered, p99 877 ms, Intel(R) Core(TM) i9-14900K.

## Rates to raise

These written rates ask less than the database ran; they decide nothing in this run.

- **Enqueue in batches of 100** on PostgreSQL: the floor of 10,000/s also held at 40,000/s.
- **Enqueue in batches of 1,000** on PostgreSQL: the floor of 20,000/s also held at 80,000/s.
- **Throughput, sixteen workers** on PostgreSQL: every written rate held, up to 15,000/s, so the ladder found no ceiling.
- **Throughput, sixteen workers on one namespace** on PostgreSQL: every written rate held, up to 15,000/s, so the ladder found no ceiling.
- **Transient failure and retry** on SQLite: the floor of 160/s also held at 640/s.
- **Fixed CPU work** on SQLite: the floor of 160/s also held at 640/s.
- **Payloads of 4 KB** on SQLite: the floor of 120/s also held at 480/s.
- **Payloads of 256 B, 4 KB and 64 KB mixed** on SQLite: the floor of 160/s also held at 640/s.
- **Payloads of 64 KB** on SQLite: the floor of 40/s also held at 160/s.
- **A thousand lanes** on SQL Server: the floor of 1,000/s also held at 4,000/s.
- **Operator queries during processing** on SQLite: the floor of 120/s also held at 480/s.
- **Parked work alongside** on SQL Server: the floor of 500/s also held at 2,000/s.
- **Parked work alongside** on SQLite: the floor of 160/s also held at 640/s.
- **Future high-priority work alongside** on SQL Server: the floor of 320/s also held at 1,280/s.
- **Ten children and a join** on SQLite: the floor of 8/s also held at 32/s.
- **One hot concurrency key** on PostgreSQL: the floor of 1/s also held at 4/s.
- **One hot concurrency key** on SQL Server: the floor of 1/s also held at 4/s.
- **One hot concurrency key** on SQLite: the floor of 4/s also held at 16/s.

## Performance

Each scenario's first written rate is its floor, which this suite requires to hold.

### Drain

How fast do eight workers over two namespaces run and durably complete a backlog enqueued before they start?

Setup: workers: 8 on PostgreSQL, 8 on SQL Server, 1 on SQLite; namespaces: 2 on PostgreSQL, 2 on SQL Server, 1 on SQLite; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Pass | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1 | 1,000,000 | 82,687 jobs/s | 13.4 s | 0.0949 / 0.316 ms | held |
| PostgreSQL | 2 | 1,000,000 | 55,242 jobs/s | 17.8 s | 2.82 / 11.4 ms | held |
| PostgreSQL | 3 | 1,000,000 | 86,496 jobs/s | 12.1 s | 0.0603 / 0.171 ms | held |
| SQL Server | 1 | 1,000,000 | 37,104 jobs/s | 29.9 s | 0.925 / 0.168 ms | held |
| SQL Server | 2 | 1,000,000 | 46,717 jobs/s | 22.6 s | 2.65 / 0.54 ms | held |
| SQL Server | 3 | 1,000,000 | 47,578 jobs/s | 22.3 s | 0.302 / 1.9 ms | held |
| SQLite | 1 | 100,000 | 6,460 jobs/s | 15.8 s | 0.0465 / 0.542 ms | held |
| SQLite | 2 | 100,000 | 6,566 jobs/s | 15.6 s | 0.0423 / 0.0637 ms | held |
| SQLite | 3 | 100,000 | 6,581 jobs/s | 15.7 s | 0.0406 / 0.0604 ms | held |

### Sustained throughput

How many jobs per second, one per enqueue call, does Acta enqueue, run and durably complete with a flat backlog and p99 under 2 s?

Setup: workers: 4 on PostgreSQL, 4 on SQL Server, 1 on SQLite; namespaces: 2 on PostgreSQL, 2 on SQL Server, 1 on SQLite; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling on PostgreSQL, by polling on SQL Server, in process on SQLite; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 10,000 | 1 | 9,995 | 1.0 s | 0.0509 / 0.0531 ms | held |
| PostgreSQL | 10,000 | 2 | 10,103 | 1.0 s | 0.0499 / 0.0547 ms | held |
| PostgreSQL | 10,000 | 3 | 9,710 | 1.0 s | 0.0479 / 0.0549 ms | held |
| PostgreSQL | 12,500 | 1 | 12,310 | 1.0 s | 0.135 / 0.988 ms | held |
| PostgreSQL | 12,500 | 2 | 12,446 | 1.0 s | 0.429 / 3.31 ms | held |
| PostgreSQL | 12,500 | 3 | 12,230 | 1.0 s | 0.0395 / 0.0511 ms | held |
| PostgreSQL | 15,000 | 1 | 14,741 | 1.0 s | 0.0402 / 0.0424 ms | held |
| PostgreSQL | 15,000 | 2 | 15,126 | 1.0 s | 0.134 / 1.54 ms | held |
| PostgreSQL | 15,000 | 3 | 14,985 | 999 ms | 0.967 / 17.6 ms | held |
| PostgreSQL | 17,500 | 1 | 17,391 | 1.4 s | 0.0553 / 0.0681 ms | held |
| PostgreSQL | 17,500 | 2 | 16,156 | 3.8 s | 0.0619 / 0.0681 ms | missed: backlog grew 1,245 jobs/s, 175 allowed |
| PostgreSQL | 17,500 | 3 | 17,056 | 2.0 s | 0.065 / 0.0678 ms | missed: backlog grew 501 jobs/s, 175 allowed |
| PostgreSQL | 20,000 | 1 | 16,819 | 8.4 s | 0.0597 / 0.0678 ms | missed: backlog grew 3,394 jobs/s, 200 allowed |
| PostgreSQL | 25,000 | | | | | not run by rule |
| PostgreSQL | 30,000 | | | | | not run by rule |
| PostgreSQL | 15,000 | confirm, 120 s | 15,049 | 1.1 s | 0.265 / 0.42 ms | held |
| SQL Server | 5,000 | 1 | 5,084 | 946 ms | 0.032 / 0.108 ms | held |
| SQL Server | 5,000 | 2 | 4,997 | 916 ms | 0.267 / 11.2 ms | held |
| SQL Server | 5,000 | 3 | 4,860 | 916 ms | 0.337 / 13.2 ms | held |
| SQL Server | 7,500 | 1 | 6,261 | 7.1 s | 0.103 / 0.955 ms | missed: backlog grew 1,221 jobs/s, 75 allowed |
| SQL Server | 7,500 | 2 | 6,554 | 5.6 s | 0.237 / 0.771 ms | missed: backlog grew 955 jobs/s, 75 allowed |
| SQL Server | 7,500 | 3 | 6,918 | 3.6 s | 0.0691 / 0.939 ms | missed: backlog grew 543 jobs/s, 75 allowed |
| SQL Server | 10,000 | | | | | not run by rule |
| SQL Server | 12,500 | | | | | not run by rule |
| SQL Server | 15,000 | | | | | not run by rule |
| SQL Server | 5,000 | confirm, 120 s | 4,991 | 936 ms | 0.323 / 1.41 ms | held |
| SQLite | 250 | 1 | 250 | 101 ms | 0.0296 / 0.0306 ms | held |
| SQLite | 250 | 2 | 250 | 106 ms | 0.0303 / 0.031 ms | held |
| SQLite | 250 | 3 | 250 | 103 ms | 0.0304 / 0.0312 ms | held |
| SQLite | 500 | 1 | 449 | 6.6 s | 0.0269 / 0.0311 ms | missed: backlog grew 65.3 jobs/s, 5 allowed |
| SQLite | 500 | 2 | 464 | 5.5 s | 0.0258 / 0.0298 ms | missed: backlog grew 23.6 jobs/s, 5 allowed |
| SQLite | 500 | 3 | 407 | 11.2 s | 0.0286 / 0.032 ms | missed: backlog grew 121 jobs/s, 5 allowed |
| SQLite | 1,000 | | | | | not run by rule |
| SQLite | 2,000 | | | | | not run by rule |
| SQLite | 250 | confirm, 120 s | 250 | 113 ms | 0.0304 / 0.0313 ms | held |

Highest rate held in every pass: PostgreSQL 15,000/s; SQL Server 5,000/s; SQLite 250/s.

### Sustained throughput, woken through Redis

With Redis carrying each enqueue's wake to the worker processes, how many jobs per second, one per enqueue call, does Acta enqueue, run and durably complete with a flat backlog and p99 under 2 s?

Setup: workers: 4 on PostgreSQL, 4 on SQL Server, 1 on SQLite; namespaces: 2 on PostgreSQL, 2 on SQL Server, 1 on SQLite; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: through Redis on PostgreSQL, through Redis on SQL Server, in process on SQLite; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 10,000 | 1 | 10,003 | 101 ms | 0.0452 / 0.0509 ms | held |
| PostgreSQL | 12,500 | 1 | 12,497 | 135 ms | 0.0477 / 0.192 ms | held |
| PostgreSQL | 15,000 | 1 | 15,024 | 97 ms | 0.0505 / 0.0649 ms | held |
| PostgreSQL | 17,500 | 1 | 17,062 | 1.3 s | 0.064 / 0.0672 ms | missed: backlog grew 408 jobs/s, 175 allowed |
| PostgreSQL | 20,000 | | | | | not run by rule |
| PostgreSQL | 25,000 | | | | | not run by rule |
| PostgreSQL | 30,000 | | | | | not run by rule |
| SQL Server | 5,000 | 1 | 5,001 | 152 ms | 0.153 / 2.5 ms | held |
| SQL Server | 7,500 | 1 | 6,419 | 6.4 s | 0.057 / 0.454 ms | missed: backlog grew 1,075 jobs/s, 75 allowed |
| SQL Server | 10,000 | | | | | not run by rule |
| SQL Server | 12,500 | | | | | not run by rule |
| SQL Server | 15,000 | | | | | not run by rule |
| SQLite | | | | | | SQLite runs its one worker in the controller's process, where an enqueue wakes it without a transport. |

Highest rate held in every pass: PostgreSQL 15,000/s; SQL Server 5,000/s.

### Sustained throughput, one worker

How many jobs per second does one worker of default executors, in the process that enqueues, run and durably complete, one job per enqueue call, with a flat backlog and p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 1 | 5,001 | 52 ms | 0.034 / 0.044 ms | held |
| PostgreSQL | 5,000 | 2 | 5,001 | 55 ms | 0.0355 / 0.0381 ms | held |
| PostgreSQL | 5,000 | 3 | 5,003 | 77 ms | 0.0337 / 0.0352 ms | held |
| PostgreSQL | 7,500 | 1 | 7,501 | 429 ms | 0.0338 / 0.036 ms | held |
| PostgreSQL | 7,500 | 2 | 7,505 | 50 ms | 0.0412 / 0.0424 ms | held |
| PostgreSQL | 7,500 | 3 | 7,501 | 42 ms | 0.0383 / 0.117 ms | held |
| PostgreSQL | 10,000 | 1 | 9,694 | 936 ms | 0.0498 / 0.171 ms | missed: backlog grew 299 jobs/s, 100 allowed |
| PostgreSQL | 10,000 | 2 | 10,146 | 242 ms | 0.0364 / 0.046 ms | held |
| PostgreSQL | 10,000 | 3 | 9,054 | 2.9 s | 0.106 / 1.23 ms | missed: backlog grew 886 jobs/s, 100 allowed |
| PostgreSQL | 12,500 | 2 | 7,876 | 13.4 s | 0.0454 / 0.0521 ms | missed: backlog grew 4,815 jobs/s, 125 allowed |
| PostgreSQL | 15,000 | | | | | not run by rule |
| PostgreSQL | 7,500 | confirm, 120 s | 7,500 | 52 ms | 0.0884 / 0.0619 ms | held |
| SQL Server | 2,500 | 1 | 2,500 | 88 ms | 0.0823 / 3.42 ms | held |
| SQL Server | 2,500 | 2 | 2,502 | 99 ms | 0.108 / 1.44 ms | held |
| SQL Server | 2,500 | 3 | 2,503 | 91 ms | 0.115 / 3.83 ms | held |
| SQL Server | 5,000 | 1 | 5,005 | 303 ms | 0.0579 / 0.237 ms | held |
| SQL Server | 5,000 | 2 | 5,001 | 489 ms | 0.0442 / 0.274 ms | held |
| SQL Server | 5,000 | 3 | 4,998 | 239 ms | 0.0704 / 0.427 ms | held |
| SQL Server | 7,500 | 1 | 5,993 | 10.0 s | 0.145 / 0.729 ms | missed: backlog grew 1,476 jobs/s, 75 allowed |
| SQL Server | 7,500 | 2 | 5,990 | 10.1 s | 0.179 / 0.829 ms | missed: backlog grew 1,403 jobs/s, 75 allowed |
| SQL Server | 7,500 | 3 | 6,180 | 9.2 s | 0.25 / 0.754 ms | missed: backlog grew 1,235 jobs/s, 75 allowed |
| SQL Server | 10,000 | | | | | not run by rule |
| SQL Server | 5,000 | confirm, 120 s | 5,003 | 877 ms | 0.214 / 1.39 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Highest rate held in every pass: PostgreSQL 7,500/s; SQL Server 5,000/s.

### Enqueue, one job per call

How fast are single-job enqueue calls acknowledged, each in its own transaction, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 10,000 | 1 | 0 | 159 ms | 0.0609 / 0.0482 ms | held |
| SQL Server | 5,000 | 1 | 0 | 31 ms | 0.0871 / 0.0853 ms | held |
| SQLite | 200 | 1 | 0 | 23 ms | 0.0459 / 1.26 ms | held |

Highest rate held in every pass: PostgreSQL 10,000/s, every written rate, so the ceiling is above the ladder; SQL Server 5,000/s, every written rate, so the ceiling is above the ladder; SQLite 200/s, every written rate, so the ceiling is above the ladder.

### Enqueue in batches of 100

How fast are batches of 100 jobs acknowledged, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 100; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 10,000 | 1 | 0 | 25 ms | 0.271 / 0.0484 ms | held |
| SQL Server | 5,000 | 1 | 0 | 48 ms | 0.916 / 0.0472 ms | held |
| SQLite | 5,000 | 1 | 0 | 30 ms | 0.0328 / 0.0427 ms | held |

Highest rate held in every pass: PostgreSQL 10,000/s, every written rate, so the ceiling is above the ladder; SQL Server 5,000/s, every written rate, so the ceiling is above the ladder; SQLite 5,000/s, every written rate, so the ceiling is above the ladder.

### Enqueue in batches of 1,000

How fast are batches of 1,000 jobs acknowledged, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1,000; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 20,000 | 1 | 0 | 54 ms | 0.0465 / 0.195 ms | held |
| SQL Server | 10,000 | 1 | 0 | 208 ms | 0.353 / 0.0432 ms | held |
| SQLite | 10,000 | 1 | 0 | 81 ms | 0.0591 / 0.133 ms | held |

Highest rate held in every pass: PostgreSQL 20,000/s, every written rate, so the ceiling is above the ladder; SQL Server 10,000/s, every written rate, so the ceiling is above the ladder; SQLite 10,000/s, every written rate, so the ceiling is above the ladder.

### Drain, one worker

How fast does one worker run and durably complete a backlog enqueued before it starts?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Pass | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1 | 200,000 | 18,363 jobs/s | 11.2 s | 0.0497 / 0.0886 ms | held |
| SQL Server | 1 | 200,000 | 13,521 jobs/s | 15 s | 0.0397 / 0.29 ms | held |
| SQLite | 1 | 50,000 | 6,284 jobs/s | 8.04 s | 0.0587 / 0.165 ms | held |

### Drain, four workers

How fast do four workers over two namespaces drain a backlog enqueued before they start?

Setup: workers: 4; namespaces: 2; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Pass | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1 | 200,000 | 43,256 jobs/s | 4.69 s | 1.75 / 3.45 ms | held |
| SQL Server | 1 | 200,000 | 37,485 jobs/s | 5.3 s | 0.0585 / 0.233 ms | held |
| SQLite | | | | | | The scenario writes no cohort for sqlite. |

### Drain, sixteen workers

How fast do sixteen workers over two namespaces drain a backlog enqueued before they start?

Setup: workers: 16; namespaces: 2; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Pass | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1 | 1,000,000 | 73,311 jobs/s | 14.6 s | 10 / 40.5 ms | held |
| SQL Server | 1 | 1,000,000 | 45,035 jobs/s | 23.8 s | 3.09 / 0.621 ms | held |
| SQLite | | | | | | The scenario writes no cohort for sqlite. |

### Throughput, sixteen workers

Do sixteen worker processes over two namespaces hold a high offered rate with p99 under 2 s?

Setup: workers: 16; namespaces: 2; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 12,500 | 1 | 12,578 | 916 ms | 0.0385 / 0.0431 ms | held |
| PostgreSQL | 15,000 | 1 | 15,314 | 714 ms | 0.0942 / 0.812 ms | held |
| SQL Server | 4,000 | 1 | 4,003 | 726 ms | 0.862 / 10.3 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Highest rate held in every pass: PostgreSQL 15,000/s, every written rate, so the ceiling is above the ladder; SQL Server 4,000/s, every written rate, so the ceiling is above the ladder.

### Throughput, sixteen workers, woken through Redis

With Redis carrying each enqueue's wake, do sixteen worker processes over two namespaces hold a high offered rate with p99 under 2 s?

Setup: workers: 16; namespaces: 2; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: through Redis; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 12,500 | 1 | 12,920 | 1.1 s | 0.276 / 4.49 ms | held |
| SQL Server | 4,000 | 1 | 4,056 | 627 ms | 0.177 / 1.25 ms | held |
| SQLite | | | | | | SQLite is one process's database; sixteen worker processes are not a SQLite topology. |

Highest rate held in every pass: PostgreSQL 12,500/s, every written rate, so the ceiling is above the ladder; SQL Server 4,000/s, every written rate, so the ceiling is above the ladder.

### Throughput, sixteen workers on one namespace

Do sixteen worker processes sharing one namespace hold a high offered rate with p99 under 2 s?

Setup: workers: 16; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 12,500 | 1 | 12,439 | 754 ms | 0.0428 / 0.065 ms | held |
| PostgreSQL | 15,000 | 1 | 15,213 | 882 ms | 0.0419 / 0.0489 ms | held |
| SQL Server | 4,000 | 1 | 4,000 | 451 ms | 0.0319 / 0.105 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Highest rate held in every pass: PostgreSQL 15,000/s, every written rate, so the ceiling is above the ladder; SQL Server 4,000/s, every written rate, so the ceiling is above the ladder.

### Throughput, 32 executors

Does one worker with 32 executors hold the stream its default configuration holds?

Setup: workers: 1; namespaces: 1; executors per worker: 32; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 1 | 5,001 | 393 ms | 0.0348 / 0.0382 ms | held |
| SQL Server | 2,500 | 1 | 2,502 | 88 ms | 0.0888 / 1.33 ms | held |
| SQLite | 160 | 1 | 160 | 96 ms | 0.0346 / 0.341 ms | held |

Highest rate held in every pass: PostgreSQL 5,000/s, every written rate, so the ceiling is above the ladder; SQL Server 2,500/s, every written rate, so the ceiling is above the ladder; SQLite 160/s, every written rate, so the ceiling is above the ladder.

### Three persisted steps

Do jobs that commit three checkpoints each hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1,000 | 1 | 999 | 107 ms | 0.025 / 0.0281 ms | held |
| SQL Server | 1,000 | 1 | 1,001 | 107 ms | 0.0297 / 0.228 ms | held |
| SQLite | 40 | 1 | 40 | 50 ms | 0.0341 / 0.0518 ms | held |

Highest rate held in every pass: PostgreSQL 1,000/s, every written rate, so the ceiling is above the ladder; SQL Server 1,000/s, every written rate, so the ceiling is above the ladder; SQLite 40/s, every written rate, so the ceiling is above the ladder.

### Transient failure and retry

With one job in four failing twice before it succeeds, does the stream hold its rate with p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 1 | 5,001 | 2.1 s | 0.0359 / 0.0477 ms | held |
| SQL Server | 2,500 | 1 | 2,503 | 2.2 s | 0.0728 / 0.428 ms | held |
| SQLite | 160 | 1 | 160 | 2.3 s | 0.0343 / 0.0477 ms | held |

Highest rate held in every pass: PostgreSQL 5,000/s, every written rate, so the ceiling is above the ladder; SQL Server 2,500/s, every written rate, so the ceiling is above the ladder; SQLite 160/s, every written rate, so the ceiling is above the ladder.

### Fixed CPU work

Do jobs that each hash for a fixed number of rounds hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 1 | 4,003 | 66 ms | 0.0373 / 0.0416 ms | held |
| SQL Server | 2,500 | 1 | 2,500 | 102 ms | 0.232 / 4.05 ms | held |
| SQLite | 160 | 1 | 160 | 83 ms | 0.0326 / 0.0579 ms | held |

Highest rate held in every pass: PostgreSQL 4,000/s, every written rate, so the ceiling is above the ladder; SQL Server 2,500/s, every written rate, so the ceiling is above the ladder; SQLite 160/s, every written rate, so the ceiling is above the ladder.

### Payloads of 256 B

Do jobs carrying a 256-byte payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 1 | 4,003 | 107 ms | 0.0823 / 0.775 ms | held |
| SQL Server | 2,500 | 1 | 2,500 | 85 ms | 0.0415 / 0.836 ms | held |
| SQLite | 120 | 1 | 120 | 81 ms | 0.0359 / 0.0437 ms | held |

Highest rate held in every pass: PostgreSQL 4,000/s, every written rate, so the ceiling is above the ladder; SQL Server 2,500/s, every written rate, so the ceiling is above the ladder; SQLite 120/s, every written rate, so the ceiling is above the ladder.

### Payloads of 4 KB

Do jobs carrying a 4 KB payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 1 | 5,001 | 56 ms | 0.0444 / 0.0498 ms | held |
| SQL Server | 2,500 | 1 | 2,501 | 93 ms | 0.462 / 12.6 ms | held |
| SQLite | 120 | 1 | 120 | 85 ms | 0.0368 / 0.0524 ms | held |

Highest rate held in every pass: PostgreSQL 5,000/s, every written rate, so the ceiling is above the ladder; SQL Server 2,500/s, every written rate, so the ceiling is above the ladder; SQLite 120/s, every written rate, so the ceiling is above the ladder.

### Payloads of 256 B, 4 KB and 64 KB mixed

Do jobs carrying payloads of three sizes in turn hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 2,500 | 1 | 2,499 | 77 ms | 0.0449 / 0.0569 ms | held |
| SQL Server | 1,000 | 1 | 1,001 | 126 ms | 4.71 / 25.6 ms | held |
| SQLite | 160 | 1 | 160 | 81 ms | 0.0327 / 0.0504 ms | held |

Highest rate held in every pass: PostgreSQL 2,500/s, every written rate, so the ceiling is above the ladder; SQL Server 1,000/s, every written rate, so the ceiling is above the ladder; SQLite 160/s, every written rate, so the ceiling is above the ladder.

### Payloads of 64 KB

Do jobs carrying a 64 KB payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1,000 | 1 | 1,002 | 93 ms | 0.0485 / 0.0639 ms | held |
| SQL Server | 500 | 1 | 500 | 92 ms | 0.62 / 7.17 ms | held |
| SQLite | 40 | 1 | 40 | 38 ms | 0.0438 / 0.0635 ms | held |

Highest rate held in every pass: PostgreSQL 1,000/s, every written rate, so the ceiling is above the ladder; SQL Server 500/s, every written rate, so the ceiling is above the ladder; SQLite 40/s, every written rate, so the ceiling is above the ladder.

### A thousand lanes

Spread over a thousand ordered lanes, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 1 | 4,003 | 58 ms | 0.0385 / 0.0407 ms | held |
| SQL Server | 1,000 | 1 | 999 | 109 ms | 7.29 / 47 ms | held |
| SQLite | 120 | 1 | 120 | 87 ms | 0.0376 / 0.0897 ms | held |

Highest rate held in every pass: PostgreSQL 4,000/s, every written rate, so the ceiling is above the ladder; SQL Server 1,000/s, every written rate, so the ceiling is above the ladder; SQLite 120/s, every written rate, so the ceiling is above the ladder.

### Operator queries during processing

While the stream runs, do the operator list queries answer quickly, and does the stream keep its rate?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 1 | 4,997 | 55 ms | 0.0377 / 0.0383 ms | held |
| SQL Server | 2,500 | 1 | 2,500 | 90 ms | 0.0959 / 1.2 ms | held |
| SQLite | 120 | 1 | 120 | 90 ms | 0.037 / 0.0541 ms | held |

Highest rate held in every pass: PostgreSQL 5,000/s, every written rate, so the ceiling is above the ladder; SQL Server 2,500/s, every written rate, so the ceiling is above the ladder; SQLite 120/s, every written rate, so the ceiling is above the ladder.

### Parked work alongside

With a large population of jobs parked on signals, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 1 | 4,999 | 135 ms | 0.0767 / 0.557 ms | held |
| SQL Server | 500 | 1 | 499 | 108 ms | 0.225 / 0.888 ms | held |
| SQLite | 160 | 1 | 160 | 80 ms | 0.0341 / 0.0464 ms | held |

Highest rate held in every pass: PostgreSQL 5,000/s, every written rate, so the ceiling is above the ladder; SQL Server 500/s, every written rate, so the ceiling is above the ladder; SQLite 160/s, every written rate, so the ceiling is above the ladder.

### Future high-priority work alongside

With a large population of high-priority jobs due tomorrow, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 1 | 5,001 | 56 ms | 0.602 / 6.08 ms | held |
| SQL Server | 320 | 1 | 320 | 94 ms | 1.3 / 9.2 ms | held |
| SQLite | 160 | 1 | 160 | 80 ms | 0.034 / 0.0758 ms | held |

Highest rate held in every pass: PostgreSQL 5,000/s, every written rate, so the ceiling is above the ladder; SQL Server 320/s, every written rate, so the ceiling is above the ladder; SQLite 160/s, every written rate, so the ceiling is above the ladder.

### Ten children and a join

Do parents that fan out ten children and join them hold their offered rate with p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 1 | 250 | 310 ms | 0.0333 / 0.0423 ms | held |
| SQL Server | 200 | 1 | 200 | 346 ms | 0.109 / 0.842 ms | held |
| SQLite | 8 | 1 | 8 | 223 ms | 0.0308 / 0.116 ms | held |

Highest rate held in every pass: PostgreSQL 250/s, every written rate, so the ceiling is above the ladder; SQL Server 200/s, every written rate, so the ceiling is above the ladder; SQLite 8/s, every written rate, so the ceiling is above the ladder.

### Controlled I/O through an idempotent sink

Do jobs that each call an external idempotent sink for 5 ms hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 1 | 250 | 211 ms | 0.0217 / 0.048 ms | held |
| SQL Server | 200 | 1 | 200 | 246 ms | 0.0231 / 0.0248 ms | held |
| SQLite | 80 | 1 | 80.2 | 327 ms | 0.0345 / 0.05 ms | held |

Highest rate held in every pass: PostgreSQL 250/s, every written rate, so the ceiling is above the ladder; SQL Server 200/s, every written rate, so the ceiling is above the ladder; SQLite 80/s, every written rate, so the ceiling is above the ladder.

### Short and long work mixed

Do no-op, CPU, sink, timer and fan-out jobs mixed in turn hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 600 | 1 | 599 | 1.1 s | 0.0879 / 2.23 ms | held |
| SQL Server | 500 | 1 | 500 | 1.1 s | 0.0577 / 0.343 ms | held |
| SQLite | 80 | 1 | 80.3 | 1.1 s | 0.0244 / 0.0548 ms | held |

Highest rate held in every pass: PostgreSQL 600/s, every written rate, so the ceiling is above the ladder; SQL Server 500/s, every written rate, so the ceiling is above the ladder; SQLite 80/s, every written rate, so the ceiling is above the ladder.

### Throughput, one executor

Does a worker with a single executor keep up with a modest stream, so the result shows its serial cost?

Setup: workers: 1; namespaces: 1; executors per worker: 1; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 150 | 1 | 150 | 30 ms | 0.0218 / 0.0229 ms | held |
| SQL Server | 150 | 1 | 150 | 62 ms | 0.0371 / 0.153 ms | held |
| SQLite | 100 | 1 | 100 | 30 ms | 0.0324 / 0.0333 ms | held |

Highest rate held in every pass: PostgreSQL 150/s, every written rate, so the ceiling is above the ladder; SQL Server 150/s, every written rate, so the ceiling is above the ladder; SQLite 100/s, every written rate, so the ceiling is above the ladder.

### One hot lane

How fast does one ordered lane hand its jobs over, each waiting for the previous completion to commit?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 60 | 1 | 60 | 24 ms | 0.0234 / 0.0241 ms | held |
| PostgreSQL | 120 | 1 | 120 | 373 ms | 0.0237 / 0.0486 ms | held |
| PostgreSQL | 180 | 1 | 100 | 19.8 s | 0.023 / 0.025 ms | missed: backlog grew 79.3 jobs/s, 1.8 allowed |
| PostgreSQL | 220 | | | | | not run by rule |
| PostgreSQL | 260 | | | | | not run by rule |
| SQL Server | 100 | 1 | 100 | 32 ms | 0.156 / 3.62 ms | held |
| SQL Server | 150 | 1 | 153 | 247 ms | 0.0227 / 0.038 ms | held |
| SQL Server | 200 | 1 | 180 | 4.0 s | 0.0221 / 0.0232 ms | missed: backlog grew 11.4 jobs/s, 2 allowed |
| SQL Server | 250 | | | | | not run by rule |
| SQL Server | 300 | | | | | not run by rule |
| SQLite | 80 | 1 | 80 | 31 ms | 0.0385 / 0.13 ms | held |
| SQLite | 120 | 1 | 120 | 21 ms | 0.028 / 0.0595 ms | held |
| SQLite | 160 | 1 | 160 | 21 ms | 0.0247 / 0.0386 ms | held |
| SQLite | 200 | 1 | 200 | 19 ms | 0.0232 / 0.0331 ms | held |
| SQLite | 240 | 1 | 221 | 3.0 s | 0.0231 / 0.0293 ms | missed: backlog grew 5.1 jobs/s, 2.4 allowed |

Highest rate held in every pass: PostgreSQL 120/s; SQL Server 150/s; SQLite 200/s.

### One hot concurrency key

With every job sharing one concurrency key of limit one, does a stream of one a second keep a flat backlog with p99 under 30 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 30.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1 | 1 | 1 | 44 ms | 0.634 / 4.82 ms | held |
| SQL Server | 1 | 1 | 1 | 48 ms | 0.478 / 2.69 ms | held |
| SQLite | 4 | 1 | 4 | 34 ms | 0.121 / 0.777 ms | held |

Highest rate held in every pass: PostgreSQL 1/s, every written rate, so the ceiling is above the ladder; SQL Server 1/s, every written rate, so the ceiling is above the ladder; SQLite 4/s, every written rate, so the ceiling is above the ladder.

### Five-minute mixed soak

Does the mixed workload hold a steady rate for five minutes with p99 under 5 s and a flat backlog?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 700 | 1 | 700 | 1.2 s | 0.049 / 0.105 ms | held |
| SQL Server | 350 | 1 | 350 | 1.1 s | 0.0759 / 0.464 ms | held |
| SQLite | 56 | 1 | 56 | 1.1 s | 0.0295 / 0.0367 ms | held |

Highest rate held in every pass: PostgreSQL 700/s, every written rate, so the ceiling is above the ladder; SQL Server 350/s, every written rate, so the ceiling is above the ladder; SQLite 56/s, every written rate, so the ceiling is above the ladder.

### Overload, then recovery

Offered more than it can run, does the backlog grow, and does it fall back once the offered rate drops?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; p99 target: 2.0 s.

| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 13,000, then 2,500 | 1 | 7,750 | 8.6 s | 0.0441 / 0.0514 ms | pass: the backlog grew, then fell back |
| SQL Server | 8,000, then 1,000 | 1 | 4,500 | 11.5 s | 0.182 / 0.268 ms | pass: the backlog grew, then fell back |
| SQLite | | | | | | SQLite's one writer serves the enqueues and the worker alike, so an offer past what it absorbs queues in the caller, not in the database. |

## Correctness

| Scenario | PostgreSQL | SQL Server | SQLite |
|---|---|---|---|
| Checkpoint depths of 1, 10 and 100 steps | pass | pass | pass |
| Wide fan-out of 1000 children | pass | pass | pass |
| Nested tree five levels deep | pass | pass | pass |
| One failing child among ten | pass | pass | pass |
| Children in another namespace | pass | pass | pass |
| Signal sent before the wait | pass | pass | pass |
| Signal sent after the wait | pass | pass | pass |
| Same signal sent twice | pass | pass | pass |
| Poison jobs beside healthy ones | pass | pass | pass |
| Order across 1000 lanes | pass | pass | pass |
| Order in one hot lane | pass | pass | pass |
| One-slot concurrency key | pass | pass | pass |
| Priority across tenants | pass | pass | pass |
| Rate limit shared by two workers | pass | pass | pass |
| New work beside retained history | pass | pass | pass |
| Retention purges during traffic | pass | pass | pass |
| Retention of a waiting parent's children | pass | pass | pass |
| Enqueue in a committed transaction | pass | pass | pass |
| Enqueue in a rolled-back transaction | pass | pass | pass |
| Compatible step result change | pass | pass | pass |
| Incompatible input type change | pass | pass | pass |
| Schema upgrade from a supported release | skipped | skipped | skipped |
| Cross-node failure and success stamps | skipped | skipped | skipped |

## Faults

| Scenario | PostgreSQL | SQL Server | SQLite |
|---|---|---|---|
| Crash after a checkpoint commits | pass | pass | pass |
| Crash after an effect, before its checkpoint | pass | pass | pass |
| Crash inside a step with a check | pass | pass | pass |
| Crash inside an at-most-once step | pass | pass | pass |
| Parent dies during fan-out | pass | pass | pass |
| Last child against the join | pass | pass | pass |
| Cancelling a parent during fan-out | pass | pass | pass |
| Durable timer across a worker restart | pass | pass | pass |
| Signal sent during wait registration | pass | pass | pass |
| Signal against a wait timeout | pass | pass | pass |
| Timed-out attempt that keeps running | pass | pass | pass |
| Kill a busy worker | pass | pass | pass |
| Kill every worker | pass | pass | pass |
| Every worker killed over more than a thousand running jobs | pass | pass | pass |
| Worker paused past its lease | pass | pass | pass |
| Database connections cut | pass | pass | skipped |
| Database process crash | pass | pass | skipped |
| Cluster member stop during work | skipped | skipped | skipped |
| Lost reply to a completion | pass | pass | pass |
| Lost reply to an enqueue | pass | pass | pass |
| Wake signals dropped | pass | pass | pass |
| Outbox relay crash | pass | pass | pass |
| Keyless outbox records delivered again | pass | pass | pass |
| Non-idempotent effect, crash before completion | pass | pass | pass |
| Idempotent effect, crash before its checkpoint | pass | pass | pass |
| Rolling restart | pass | pass | pass |

## Chaos

| Scenario | PostgreSQL | SQL Server | SQLite |
|---|---|---|---|
| Worker kills under mixed load | pass | pass | pass |

## How this run was made

- Command: `acta-verify release --db all`.
- Commit `697889a3eb30948d72285dd80ed03c76fa60dd71`, measurement version 3, written standard `ed8d689656ee`.
- Machine: Intel(R) Core(TM) i9-14900K, 24 cores, 32 logical processors, Microsoft Windows 10.0.26300, .NET 10.0.15.
- Docker VM: 32 CPUs, 46.9 GB; measured containers capped at PostgreSQL 32031 MB.
- PostgreSQL: peak 519 database connections; disk before measuring: quiet before 29 of 33 cells.
- SQLite: peak 0 database connections; disk before measuring: quiet before 25 of 25 cells.
- Wall time: performance on PostgreSQL 2 h 13 min, correctness on PostgreSQL 7 min, chaos on PostgreSQL 20 min, performance on SQLite 1 h 20 min, correctness on SQLite 9 min, chaos on SQLite 7 min; correctness runs on every database at once, chaos one database at a time.
- Evidence: 24.1 MB of a 50 MB budget.
- A rate holds when every scheduled arrival reached an outcome and none was refused, the backlog trend stayed within 1% of the rate, p99 stayed within the target, at most 0.1% of arrivals were picked up late by the harness, and every job reconciled. These are the rc.6 criteria.
- p99 runs from an arrival's scheduled instant to its job's durable completion, or to the enqueue call's answer in an enqueue-only scenario. A scenario that streams arrivals to one worker in one namespace runs that worker in the process that enqueues, as a single Acta host does: it shares that process's heap and thread pool and the enqueue calls' connection pool, and each enqueue wakes it at once. A worker process claims again while its claims return jobs; after an empty claim it waits up to its 1 s safety poll, or until Redis wakes it where the setup says so.

| Disk, by phase and drive | Windows counters |
|---|---|
| before \| 0 c: | write 0.99 ms mean, 2.04 ms p95, 44 writes/s, 99% idle, 14 samples |
| before \| 1 d: | write 2.28 ms mean, 7.29 ms p95, 9 writes/s, 99% idle, 14 samples |
| chaos pg \| 0 c: | write 2.88 ms mean, 8.02 ms p95, 4 writes/s, 99% idle, 599 samples |
| chaos pg \| 1 d: | write 0.06 ms mean, 0.07 ms p95, 819 writes/s, 52% idle, 599 samples |
| chaos sqlite \| 0 c: | write 3.73 ms mean, 8.21 ms p95, 6 writes/s, 99% idle, 214 samples |
| chaos sqlite \| 1 d: | write 0.38 ms mean, 2.42 ms p95, 1347 writes/s, 51% idle, 214 samples |
| correctness \| 0 c: | write 3.36 ms mean, 8.11 ms p95, 10 writes/s, 99% idle, 359 samples |
| correctness \| 1 d: | write 0.26 ms mean, 0.98 ms p95, 502 writes/s, 81% idle, 359 samples |
| pg \| 0 c: | write 2.83 ms mean, 7.86 ms p95, 19 writes/s, 99% idle, 3976 samples |
| pg \| 1 d: | write 1.12 ms mean, 6.25 ms p95, 687 writes/s, 69% idle, 3976 samples |
| sqlite \| 0 c: | write 1.88 ms mean, 7.66 ms p95, 12 writes/s, 99% idle, 2391 samples |
| sqlite \| 1 d: | write 0.75 ms mean, 5.95 ms p95, 779 writes/s, 73% idle, 2391 samples |
| after \| 0 c: | write 2.02 ms mean, 7.75 ms p95, 8 writes/s, 99% idle, 15 samples |
| after \| 1 d: | write 3.50 ms mean, 7.91 ms p95, 7 writes/s, 100% idle, 15 samples |

- SQL Server's rerun: `20261206T070534957Z-696a484f6b254067bd7acaaa9de19bbc`.

