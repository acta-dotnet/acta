# Acta 1.0.0-rc.17: benchmark and release validation

The 1.0.0-rc.17 release evidence, measured by the project on its own machine: an Acta Verify release run on `49440938d` on PostgreSQL, SQL Server, and SQLite. Every correctness, fault, and chaos scenario passed, and every trial's ledger passed the ledger checks. The tagged commit adds documentation and test fixes to the commit measured, and changes nothing the engine or Acta Verify runs.

- A first run, a day earlier on an earlier commit of the candidate, found no failure and was inconclusive in one scenario: the overload it offered on PostgreSQL and SQL Server no longer grew a backlog on the faster engine, so there was nothing to recover from. The overload is now three times what the workers were seen to complete, and the whole suite ran again.
- PostgreSQL's four workers held 38,100/s offered for 60 s and again for 120 s, completing 38,096 jobs a second with p99 1.4 s. One worker, woken in process, completed 19,988 a second with p99 1.1 s. SQL Server completed 17,195 a second on four workers (p99 1.0 s) and 12,100 on one (p99 1.3 s). SQLite completed 536 a second on one worker with p99 135 ms.
- The crash-recovery chaos runs finished a million jobs each on PostgreSQL and SQL Server while a worker was killed every five seconds, with 84 and 81 busy kills reclaimed, and ten thousand on SQLite with 35.
- This is measurement version 4, where rc.16 was version 3, so `acta-verify compare` does not set the two runs side by side. Version 4 holds each rate for 60 s instead of three 30 s passes, searches for the highest rate a headline scenario holds instead of trying written rates, keeps up to 512 enqueue calls in flight on PostgreSQL instead of 256, and no longer waits for a quiet disk before each trial.
- Set beside rc.16 by hand, every drain ran as fast or faster, and four workers completed 38,096 jobs a second against 15,049 on PostgreSQL, 17,195 against 5,000 on SQL Server, and 536 against 250 on SQLite.
- Five p99s read clearly higher than rc.16's, and each was run on both releases in turn, twice. Four were faster on rc.17 both times. One held: one SQL Server lane at a steady 100 jobs a second, where each job waits for the one before it, had a median p99 of 53 ms on rc.17 against 36 ms on rc.16 over thirteen runs of each, inside the 2 s target. The lane's limit was the same on both, and with SQL Server's commits not waiting for the disk the two matched. The gap is accepted for rc.17 and checked again before 1.0.0; the release notes give every figure.

# Acta Verify: PASS

The release suite on PostgreSQL, SQL Server, SQLite, commit `49440938d`, started 2026-12-16 21:29 UTC, 4 h 28 min, on Intel(R) Core(TM) i9-14900K.

| | PostgreSQL | SQL Server | SQLite |
|---|---|---|---|
| Correctness | pass | pass | pass |
| Crash-recovery chaos | pass, 1,000,000 jobs, 84 busy kills reclaimed | pass, 1,000,000 jobs, 81 busy kills reclaimed | pass, 10,000 jobs, 35 busy kills reclaimed |
| Ledger checks | pass, 123 trials checked | pass, 127 trials checked | pass, 107 trials checked |
| Drain | 105,075 jobs/s | 50,575 jobs/s | 6,755 jobs/s |
| Throughput | 38,096 jobs/s | 17,195 jobs/s | 536 jobs/s |
| Throughput, one worker | 19,988 jobs/s | 12,100 jobs/s | not written |

> **38,096 fully executed, durably completed jobs per second** on PostgreSQL: 4 workers polling for work, one job per enqueue call, up to 512 calls in flight, held 120 s at 38,100/s offered, p99 1.4 s, Intel(R) Core(TM) i9-14900K.

> **17,195 fully executed, durably completed jobs per second** on SQL Server: 4 workers polling for work, one job per enqueue call, up to 256 calls in flight, held 120 s at 17,300/s offered, p99 1.0 s, Intel(R) Core(TM) i9-14900K.

> **536 fully executed, durably completed jobs per second** on SQLite: 1 worker, woken in process, one job per enqueue call, up to 8 calls in flight, held 120 s at 536/s offered, p99 135 ms, Intel(R) Core(TM) i9-14900K.

> **19,988 fully executed, durably completed jobs per second** on PostgreSQL: 1 worker, woken in process, one job per enqueue call, up to 256 calls in flight, held 120 s at 20,000/s offered, p99 1.1 s, Intel(R) Core(TM) i9-14900K.

> **12,100 fully executed, durably completed jobs per second** on SQL Server: 1 worker, woken in process, one job per enqueue call, up to 256 calls in flight, held 120 s at 12,100/s offered, p99 1.3 s, Intel(R) Core(TM) i9-14900K.

## Performance

Speed is a number of the machine the run names and decides no verdict. Every job of every trial below was still reconciled, one by one, whether its rate held or not.

### Drain

How fast do eight workers over two namespaces run and durably complete a backlog enqueued before they start?

Setup: workers: 8 on PostgreSQL, 8 on SQL Server, 1 on SQLite; namespaces: 2 on PostgreSQL, 2 on SQL Server, 1 on SQLite; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 105,075 jobs/s | 10.9 s | 8.95 / 28.9 ms | held |
| SQL Server | 1,000,000 | 50,575 jobs/s | 20.8 s | 3 / 44.9 ms | held |
| SQLite | 100,000 | 6,755 jobs/s | 15.6 s | 0.0399 / 0.0616 ms | held |

### Sustained throughput

How many jobs per second, one per enqueue call, does Acta enqueue, run and durably complete with a flat backlog and p99 under 2 s?

Setup: workers: 4 on PostgreSQL, 4 on SQL Server, 1 on SQLite; namespaces: 2 on PostgreSQL, 2 on SQL Server, 1 on SQLite; executors per worker: the product default; enqueue calls in flight: 512 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling on PostgreSQL, by polling on SQL Server, in process on SQLite; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 40,000 | 60 s | 36,830 | 6.8 s | 0.812 / 2.45 ms | missed: backlog grew 3,197 jobs/s, 400 allowed |
| PostgreSQL | 33,000 | 60 s | 32,867 | 1.0 s | 0.82 / 4.55 ms | held |
| PostgreSQL | 36,300 | 60 s | 36,442 | 1.0 s | 1.49 / 1.46 ms | held |
| PostgreSQL | 38,100 | 60 s | 37,958 | 1.1 s | 4.37 / 2.3 ms | held |
| PostgreSQL | 38,100 | 120 s | 38,096 | 1.4 s | 5.96 / 19.2 ms | held |
| SQL Server | 15,000 | 60 s | 14,990 | 1.0 s | 1.88 / 1.72 ms | held |
| SQL Server | 17,300 | 60 s | 17,386 | 1.2 s | 0.231 / 0.906 ms | held |
| SQL Server | 23,100 | 60 s | 18,885 | 14.8 s | 1.57 / 1.28 ms | missed: backlog grew 4,040 jobs/s, 231 allowed |
| SQL Server | 20,000 | 60 s | 18,287 | 6.5 s | 0.53 / 1.73 ms | missed: backlog grew 1,598 jobs/s, 200 allowed |
| SQL Server | 18,200 | 60 s | 17,981 | 1.4 s | 2 / 26.4 ms | held |
| SQL Server | 19,100 | 60 s | 19,122 | 1.0 s | 0.497 / 1.5 ms | held |
| SQL Server | 19,100 | 120 s | 18,365 | 5.5 s | 1.55 / 2.66 ms | missed: backlog grew 660 jobs/s, 191 allowed |
| SQL Server | 17,300 | 120 s | 17,195 | 1.0 s | 1.24 / 1.86 ms | held |
| SQLite | 750 | 60 s | 555 | 17.9 s | 0.0308 / 0.0358 ms | missed: backlog grew 207 jobs/s, 7.5 allowed |
| SQLite | 487 | 60 s | 487 | 40 ms | 0.0339 / 0.0345 ms | held |
| SQLite | 590 | 60 s | 578 | 1.6 s | 0.031 / 0.0337 ms | held |
| SQLite | 649 | 60 s | 558 | 9.8 s | 0.0323 / 0.0337 ms | missed: backlog grew 92.7 jobs/s, 6.49 allowed |
| SQLite | 619 | 60 s | 565 | 6.3 s | 0.0318 / 0.0339 ms | missed: backlog grew 53.3 jobs/s, 6.19 allowed |
| SQLite | 590 | 120 s | 559 | 7.1 s | 0.0331 / 0.0344 ms | missed: backlog grew 32 jobs/s, 5.9 allowed |
| SQLite | 536 | 120 s | 536 | 135 ms | 0.0338 / 0.0348 ms | held |

Result: PostgreSQL 38,096 jobs/s; SQL Server 17,195 jobs/s; SQLite 536 jobs/s.

### Sustained throughput, one worker

How many jobs per second does one worker of default executors, in the process that enqueues, run and durably complete, one job per enqueue call, with a flat backlog and p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 20,000 | 60 s | 20,127 | 566 ms | 5.4 / 0.0469 ms | held |
| PostgreSQL | 23,100 | 60 s | 22,428 | 2.6 s | 2.21 / 0.051 ms | missed: backlog grew 766 jobs/s, 231 allowed |
| PostgreSQL | 21,000 | 60 s | 21,150 | 373 ms | 1.77 / 12.8 ms | held |
| PostgreSQL | 22,000 | 60 s | 21,807 | 1.2 s | 2.2 / 23.3 ms | held |
| PostgreSQL | 22,000 | 120 s | 20,630 | 8.3 s | 4.41 / 10.5 ms | missed: backlog grew 1,897 jobs/s, 220 allowed |
| PostgreSQL | 20,000 | 120 s | 19,988 | 1.1 s | 3.15 / 4.06 ms | held |
| SQL Server | 10,000 | 60 s | 9,999 | 76 ms | 0.14 / 0.0998 ms | held |
| SQL Server | 11,500 | 60 s | 11,561 | 259 ms | 1.66 / 0.965 ms | held |
| SQL Server | 15,400 | 60 s | 13,584 | 9.9 s | 0.766 / 7.66 ms | missed: backlog grew 1,735 jobs/s, 154 allowed |
| SQL Server | 13,300 | 60 s | 13,412 | 1.1 s | 0.965 / 0.128 ms | held |
| SQL Server | 14,000 | 60 s | 13,577 | 3.4 s | 2.63 / 2.49 ms | missed: backlog grew 470 jobs/s, 140 allowed |
| SQL Server | 13,300 | 120 s | 13,360 | 3.2 s | 1.2 / 2.71 ms | missed: p99 3.2 s against a 2.0 s target |
| SQL Server | 12,100 | 120 s | 12,154 | 1.3 s | 1.28 / 1.19 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Result: PostgreSQL 19,988 jobs/s; SQL Server 12,100 jobs/s.

### Enqueue, one job per call

How fast are single-job enqueue calls acknowledged, each in its own transaction, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 10,000 | 60 s | 0 | 24 ms | 0.413 / 0.0333 ms | held |
| SQL Server | 5,000 | 60 s | 0 | 35 ms | 0.785 / 0.0288 ms | held |
| SQLite | 200 | 60 s | 0 | 24 ms | 0.0573 / 0.0616 ms | held |

Result: PostgreSQL held 10,000/s offered; SQL Server held 5,000/s offered; SQLite held 200/s offered.

### Enqueue in batches of 100

How fast are batches of 100 jobs acknowledged, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 100; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 10,000 | 60 s | 0 | 26 ms | 1.02 / 0.0471 ms | held |
| SQL Server | 5,000 | 60 s | 0 | 46 ms | 0.0518 / 0.0973 ms | held |
| SQLite | 5,000 | 60 s | 0 | 29 ms | 0.0401 / 0.0554 ms | held |

Result: PostgreSQL held 10,000/s offered; SQL Server held 5,000/s offered; SQLite held 5,000/s offered.

### Enqueue in batches of 1,000

How fast are batches of 1,000 jobs acknowledged, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1,000; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 20,000 | 60 s | 0 | 53 ms | 3.62 / 2.38 ms | held |
| SQL Server | 10,000 | 60 s | 0 | 153 ms | 0.209 / 0.213 ms | held |
| SQLite | 10,000 | 60 s | 0 | 52 ms | 0.0567 / 0.145 ms | held |

Result: PostgreSQL held 20,000/s offered; SQL Server held 10,000/s offered; SQLite held 10,000/s offered.

### Drain, one worker

How fast does one worker run and durably complete a backlog enqueued before it starts?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 200,000 | 30,674 jobs/s | 7.3 s | 0.925 / 3.1 ms | held |
| SQL Server | 200,000 | 13,765 jobs/s | 14.8 s | 7.59 / 28.7 ms | held |
| SQLite | 50,000 | 8,718 jobs/s | 5.34 s | 0.037 / 0.0498 ms | held |

### Drain, four workers

How fast do four workers over two namespaces drain a backlog enqueued before they start?

Setup: workers: 4; namespaces: 2; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 200,000 | 59,615 jobs/s | 3.51 s | 3.29 / 6.48 ms | held |
| SQL Server | 200,000 | 40,858 jobs/s | 4.94 s | 2.67 / 12.9 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, sixteen workers

How fast do sixteen workers over two namespaces drain a backlog enqueued before they start?

Setup: workers: 16; namespaces: 2; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 81,702 jobs/s | 13.3 s | 15.7 / 56.1 ms | held |
| SQL Server | 1,000,000 | 48,232 jobs/s | 22.9 s | 3.87 / 36.5 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Throughput, sixteen workers

Do sixteen worker processes over two namespaces hold a high offered rate with p99 under 2 s?

Setup: workers: 16; namespaces: 2; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 12,500 | 60 s | 12,406 | 983 ms | 2.57 / 12.1 ms | held |
| SQL Server | 4,000 | 60 s | 4,006 | 655 ms | 1.05 / 1.09 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Result: PostgreSQL held 12,500/s offered; SQL Server held 4,000/s offered.

### Throughput, sixteen workers on one namespace

Do sixteen worker processes sharing one namespace hold a high offered rate with p99 under 2 s?

Setup: workers: 16; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 12,500 | 60 s | 12,506 | 706 ms | 3.09 / 0.0449 ms | held |
| SQL Server | 4,000 | 60 s | 4,000 | 398 ms | 0.268 / 0.894 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Result: PostgreSQL held 12,500/s offered; SQL Server held 4,000/s offered.

### Throughput, 32 executors

Does one worker with 32 executors hold the stream its default configuration holds?

Setup: workers: 1; namespaces: 1; executors per worker: 32; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 33 ms | 0.169 / 0.0293 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 47 ms | 0.0363 / 0.0701 ms | held |
| SQLite | 160 | 60 s | 160 | 47 ms | 0.0341 / 0.0365 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 160/s offered.

### Three persisted steps

Do jobs that commit three checkpoints each hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1,000 | 60 s | 1,000 | 40 ms | 0.0364 / 0.0287 ms | held |
| SQL Server | 1,000 | 60 s | 1,000 | 59 ms | 0.0631 / 0.604 ms | held |
| SQLite | 40 | 60 s | 40 | 36 ms | 0.0404 / 0.043 ms | held |

Result: PostgreSQL held 1,000/s offered; SQL Server held 1,000/s offered; SQLite held 40/s offered.

### Ten persisted steps

How many jobs per second that each commit ten durable steps does Acta run and durably complete with a flat backlog and p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 500 | 60 s | 500 | 68 ms | 0.0362 / 0.234 ms | held |
| SQL Server | 500 | 60 s | 500 | 81 ms | 0.0303 / 0.0832 ms | held |
| SQLite | 4 | 60 s | 4 | 48 ms | 0.0583 / 0.057 ms | held |

Result: PostgreSQL held 500/s offered; SQL Server held 500/s offered; SQLite held 4/s offered.

### A hundred persisted steps

How many jobs per second that each commit a hundred durable steps does Acta run and durably complete with a flat backlog and p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 50 | 60 s | 50 | 431 ms | 0.0338 / 0.0263 ms | held |
| SQL Server | 50 | 60 s | 50 | 420 ms | 0.0299 / 0.0251 ms | held |
| SQLite | 1 | 60 s | 1 | 242 ms | 0.121 / 0.292 ms | held |

Result: PostgreSQL held 50/s offered; SQL Server held 50/s offered; SQLite held 1/s offered.

### Transient failure and retry

With one job in four failing twice before it succeeds, does the stream hold its rate with p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 4,993 | 2.1 s | 0.888 / 10.8 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 2.1 s | 0.0805 / 0.19 ms | held |
| SQLite | 400 | 60 s | 400 | 2.1 s | 0.0294 / 0.0321 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 400/s offered.

### Fixed CPU work

Do jobs that each hash for a fixed number of rounds hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 60 s | 4,001 | 37 ms | 0.0981 / 0.0309 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 51 ms | 0.0826 / 0.287 ms | held |
| SQLite | 400 | 60 s | 400 | 31 ms | 0.03 / 0.0311 ms | held |

Result: PostgreSQL held 4,000/s offered; SQL Server held 2,500/s offered; SQLite held 400/s offered.

### Payloads of 256 B

Do jobs carrying a 256-byte payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 60 s | 4,000 | 31 ms | 0.534 / 5.75 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 48 ms | 0.0331 / 0.0722 ms | held |
| SQLite | 120 | 60 s | 120 | 23 ms | 0.0327 / 0.0346 ms | held |

Result: PostgreSQL held 4,000/s offered; SQL Server held 2,500/s offered; SQLite held 120/s offered.

### Payloads of 4 KB

Do jobs carrying a 4 KB payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 181 ms | 5.37 / 0.0379 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 59 ms | 1.31 / 0.103 ms | held |
| SQLite | 320 | 60 s | 320 | 27 ms | 0.0343 / 0.0365 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 320/s offered.

### Payloads of 256 B, 4 KB and 64 KB mixed

Do jobs carrying payloads of three sizes in turn hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 2,500 | 60 s | 2,500 | 581 ms | 14.2 / 117 ms | held |
| SQL Server | 1,000 | 60 s | 1,000 | 47 ms | 2.99 / 1.91 ms | held |
| SQLite | 400 | 60 s | 400 | 88 ms | 0.0337 / 0.0365 ms | held |

Result: PostgreSQL held 2,500/s offered; SQL Server held 1,000/s offered; SQLite held 400/s offered.

### Payloads of 64 KB

Do jobs carrying a 64 KB payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1,000 | 60 s | 994 | 559 ms | 7.04 / 35.6 ms | held |
| SQL Server | 500 | 60 s | 500 | 58 ms | 5.25 / 5.42 ms | held |
| SQLite | 120 | 60 s | 120 | 98 ms | 0.0342 / 0.0387 ms | held |

Result: PostgreSQL held 1,000/s offered; SQL Server held 500/s offered; SQLite held 120/s offered.

### A thousand lanes

Spread over a thousand ordered lanes, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 60 s | 4,000 | 32 ms | 0.318 / 0.0308 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 54 ms | 7.21 / 0.189 ms | held |
| SQLite | 120 | 60 s | 120 | 40 ms | 0.0331 / 0.0389 ms | held |

Result: PostgreSQL held 4,000/s offered; SQL Server held 2,500/s offered; SQLite held 120/s offered.

### Operator queries during processing

While the stream runs, do the operator list queries answer quickly, and does the stream keep its rate?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 4,999 | 31 ms | 0.1 / 0.0315 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 47 ms | 0.066 / 0.237 ms | held |
| SQLite | 320 | 60 s | 320 | 19 ms | 0.0344 / 0.0351 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 320/s offered.

### Parked work alongside

With a large population of jobs parked on signals, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 42 ms | 0.304 / 2.31 ms | held |
| SQL Server | 1,500 | 60 s | 1,500 | 44 ms | 0.0583 / 0.181 ms | held |
| SQLite | 400 | 60 s | 400 | 30 ms | 0.034 / 0.0349 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 1,500/s offered; SQLite held 400/s offered.

### Future high-priority work alongside

With a large population of high-priority jobs due tomorrow, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 4,999 | 31 ms | 0.43 / 3.3 ms | held |
| SQL Server | 1,000 | 60 s | 1,000 | 35 ms | 0.806 / 0.0382 ms | held |
| SQLite | 160 | 60 s | 160 | 29 ms | 0.0345 / 0.04 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 1,000/s offered; SQLite held 160/s offered.

### Ten children and a join

Do parents that fan out ten children and join them hold their offered rate with p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 60 s | 250 | 208 ms | 0.122 / 0.0298 ms | held |
| SQL Server | 200 | 60 s | 200 | 261 ms | 0.227 / 1.18 ms | held |
| SQLite | 24 | 60 s | 24.1 | 1.2 s | 0.0279 / 0.029 ms | held |

Result: PostgreSQL held 250/s offered; SQL Server held 200/s offered; SQLite held 24/s offered.

### Ten children and a join, two workers

Do parents that fan out ten children and join them hold their offered rate with p99 under 10 s when two worker processes share the namespace?

Setup: workers: 2; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 60 s | 250 | 233 ms | 0.21 / 0.693 ms | held |
| SQL Server | 200 | 60 s | 200 | 261 ms | 0.101 / 0.386 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Result: PostgreSQL held 250/s offered; SQL Server held 200/s offered.

### Controlled I/O through an idempotent sink

Do jobs that each call an external idempotent sink for 5 ms hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 60 s | 250 | 38 ms | 0.0308 / 0.0341 ms | held |
| SQL Server | 200 | 60 s | 200 | 55 ms | 0.0285 / 0.0384 ms | held |
| SQLite | 80 | 60 s | 80 | 51 ms | 0.0352 / 0.0371 ms | held |

Result: PostgreSQL held 250/s offered; SQL Server held 200/s offered; SQLite held 80/s offered.

### Short and long work mixed

Do no-op, CPU, sink, timer and fan-out jobs mixed in turn hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 600 | 60 s | 600 | 1.0 s | 0.091 / 0.638 ms | held |
| SQL Server | 500 | 60 s | 500 | 1.1 s | 0.139 / 0.869 ms | held |
| SQLite | 80 | 60 s | 80 | 1.1 s | 0.029 / 0.0308 ms | held |

Result: PostgreSQL held 600/s offered; SQL Server held 500/s offered; SQLite held 80/s offered.

### Throughput, one executor

Does a worker with a single executor keep up with a modest stream, so the result shows its serial cost?

Setup: workers: 1; namespaces: 1; executors per worker: 1; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 150 | 60 s | 150 | 29 ms | 0.0231 / 0.0244 ms | held |
| SQL Server | 150 | 60 s | 150 | 135 ms | 0.0254 / 0.0294 ms | held |
| SQLite | 100 | 60 s | 100 | 28 ms | 0.0314 / 0.033 ms | held |

Result: PostgreSQL held 150/s offered; SQL Server held 150/s offered; SQLite held 100/s offered.

### One hot lane

How fast does one ordered lane hand its jobs over, each waiting for the previous completion to commit?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 60 | 60 s | 60 | 26 ms | 0.0296 / 0.0316 ms | held |
| SQL Server | 100 | 60 s | 100 | 49 ms | 0.0261 / 0.0672 ms | held |
| SQLite | 80 | 60 s | 80 | 27 ms | 0.032 / 0.036 ms | held |

Result: PostgreSQL held 60/s offered; SQL Server held 100/s offered; SQLite held 80/s offered.

### One hot concurrency key

With every job sharing one concurrency key of limit one, does a stream of one a second keep a flat backlog with p99 under 30 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 30.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1 | 60 s | 1 | 47 ms | 0.823 / 4.69 ms | held |
| SQL Server | 1 | 60 s | 1 | 47 ms | 0.321 / 2.6 ms | held |
| SQLite | 4 | 60 s | 4 | 27 ms | 0.0863 / 0.183 ms | held |

Result: PostgreSQL held 1/s offered; SQL Server held 1/s offered; SQLite held 4/s offered.

### Fifteen-minute endurance, every durable write

Does a fifteen-minute workload that makes every durable write a handler can make keep a flat backlog, a bounded p99, and bounded database bloat and WAL/log growth?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 700 | 900 s | 626 | 1.0 s | 0.0616 / 0.492 ms | held |
| SQL Server | 350 | 900 s | 313 | 1.0 s | 0.116 / 0.566 ms | held |
| SQLite | 56 | 900 s | 50.1 | 1.1 s | 0.0294 / 0.0311 ms | held |

Result: PostgreSQL held 700/s offered; SQL Server held 350/s offered; SQLite held 56/s offered.

### Overload, then recovery

Offered more than it can run, does the backlog grow, and does it fall back once the offered rate drops?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 20,000 | 60 s | 20,147 | 1.0 s | 2.56 / 0.194 ms | held |
| PostgreSQL | 40,000 | 60 s | 23,810 | 44.7 s | 3.49 / 32.2 ms | missed: backlog grew 14,871 jobs/s, 400 allowed |
| PostgreSQL | 71,431, then 2,381 | 60 s | 13,889 | 17.5 s | 0.944 / 0.0496 ms | pass: the backlog grew, then fell back in 19.5 s |
| SQL Server | 10,000 | 60 s | 10,000 | 197 ms | 0.0506 / 0.139 ms | held |
| SQL Server | 20,000 | 60 s | 12,590 | 38.6 s | 0.816 / 0.16 ms | missed: backlog grew 7,378 jobs/s, 200 allowed |
| SQL Server | 37,770, then 1,259 | 60 s | 7,344 | 14.9 s | 0.0321 / 0.104 ms | pass: the backlog grew, then fell back in 16 s |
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
| Schema upgrade from baseline | pass | pass | pass |
| Cross-node failure and success stamps | skipped | skipped | skipped |

## Faults

| Scenario | PostgreSQL | SQL Server | SQLite |
|---|---|---|---|
| Crash after a checkpoint commits | pass | pass | pass |
| Crash after an effect, before its checkpoint | pass | pass | pass |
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
- Commit `49440938dd498f022f60ae572633901ae6442c1d`, measurement version 4, written standard `62a4e3324006`.
- Machine: Intel(R) Core(TM) i9-14900K, 24 cores, 32 logical processors, Microsoft Windows 10.0.26300, .NET 10.0.16.
- Docker VM: 32 CPUs, 46.9 GB; measured containers capped at PostgreSQL 32031 MB, SQL Server 32031 MB.
- PostgreSQL: peak 262 database connections.
- SQL Server: peak 213 database connections.
- SQLite: peak 0 database connections.
- Wall time: performance on PostgreSQL 1 h 15 min, correctness on PostgreSQL 7 min, chaos on PostgreSQL 16 min, performance on SQL Server 1 h 19 min, correctness on SQL Server 12 min, chaos on SQL Server 31 min, performance on SQLite 53 min, correctness on SQLite 7 min, chaos on SQLite 7 min; correctness runs on every database at once, chaos one server at a time with SQLite beside them.
- Evidence: 23.6 MB of a 50 MB budget.
- A rate holds when every scheduled arrival reached an outcome and none was refused, the backlog trend stayed within 1% of the rate, p99 stayed within the target, at most 0.1% of arrivals were picked up late by the harness, and every job reconciled. These are the rc.6 criteria.
- p99 runs from an arrival's scheduled instant to its job's durable completion, or to the enqueue call's answer in an enqueue-only scenario. A scenario that streams arrivals to one worker in one namespace runs that worker in the process that enqueues, as a single Acta host does: it shares that process's heap and thread pool and the enqueue calls' connection pool, and each enqueue wakes it at once. A worker process claims again while its claims return jobs; after an empty claim it waits up to its 1 s safety poll.

| Disk, by phase and drive | Windows counters |
|---|---|
| chaos \| 0 c: | write 2.49 ms mean, 7.59 ms p95, 10 writes/s, 99% idle, 1436 samples |
| chaos \| 1 d: | write 0.18 ms mean, 0.62 ms p95, 1151 writes/s, 48% idle, 1436 samples |
| correctness \| 0 c: | write 2.77 ms mean, 7.62 ms p95, 9 writes/s, 99% idle, 367 samples |
| correctness \| 1 d: | write 0.42 ms mean, 2.20 ms p95, 409 writes/s, 86% idle, 367 samples |
| mssql \| 0 c: | write 2.88 ms mean, 7.65 ms p95, 6 writes/s, 99% idle, 2365 samples |
| mssql \| 1 d: | write 0.82 ms mean, 1.68 ms p95, 1800 writes/s, 36% idle, 2365 samples |
| pg \| 0 c: | write 2.85 ms mean, 7.71 ms p95, 9 writes/s, 99% idle, 2248 samples |
| pg \| 1 d: | write 1.82 ms mean, 4.87 ms p95, 972 writes/s, 37% idle, 2248 samples |
| sqlite \| 0 c: | write 4.07 ms mean, 8.32 ms p95, 4 writes/s, 99% idle, 1605 samples |
| sqlite \| 1 d: | write 0.04 ms mean, 0.06 ms p95, 919 writes/s, 60% idle, 1605 samples |
