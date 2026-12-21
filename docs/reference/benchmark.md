# Acta Verify: PASS

The release suite on PostgreSQL, SQL Server, SQLite, commit `a070530c3`, started 2026-12-21 04:39 UTC, 4 h 52 min, on Intel(R) Core(TM) i9-14900K.

| | PostgreSQL | SQL Server | SQLite |
|---|---|---|---|
| Correctness | pass | pass | pass |
| Crash-recovery chaos | pass, 1,000,000 jobs, 84 busy kills reclaimed | pass, 1,000,000 jobs, 81 busy kills reclaimed | pass, 10,000 jobs, 31 busy kills reclaimed |
| Ledger checks | pass, 140 trials checked | pass, 142 trials checked | pass, 110 trials checked |
| Drain | 121,920 jobs/s | 78,614 jobs/s | 7,008 jobs/s |
| Throughput | 38,100 jobs/s | 14,999 jobs/s | 536 jobs/s |
| Throughput, one worker | 24,200 jobs/s | 19,600 jobs/s | not written |
| Throughput, eight workers over four namespaces | 38,100 jobs/s | 16,461 jobs/s | not written |

> **38,100 fully executed, durably completed jobs per second** on PostgreSQL: 4 workers polling for work, one job per enqueue call, up to 512 calls in flight, held 120 s at 38,100/s offered, p99 1.7 s, Intel(R) Core(TM) i9-14900K.

> **14,999 fully executed, durably completed jobs per second** on SQL Server: 4 workers polling for work, one job per enqueue call, up to 256 calls in flight, held 120 s at 15,000/s offered, p99 941 ms, Intel(R) Core(TM) i9-14900K.

> **536 fully executed, durably completed jobs per second** on SQLite: 1 worker, woken in process, one job per enqueue call, up to 8 calls in flight, held 120 s at 536/s offered, p99 35 ms, Intel(R) Core(TM) i9-14900K.

> **24,200 fully executed, durably completed jobs per second** on PostgreSQL: 1 worker, woken in process, one job per enqueue call, up to 256 calls in flight, held 120 s at 24,200/s offered, p99 722 ms, Intel(R) Core(TM) i9-14900K.

> **19,600 fully executed, durably completed jobs per second** on SQL Server: 1 worker, woken in process, one job per enqueue call, up to 256 calls in flight, held 120 s at 19,600/s offered, p99 1.9 s, Intel(R) Core(TM) i9-14900K.

> **38,100 fully executed, durably completed jobs per second** on PostgreSQL: 8 workers polling for work, one job per enqueue call, up to 512 calls in flight, held 120 s at 38,100/s offered, p99 1.4 s, Intel(R) Core(TM) i9-14900K.

> **16,461 fully executed, durably completed jobs per second** on SQL Server: 8 workers polling for work, one job per enqueue call, up to 256 calls in flight, held 120 s at 16,500/s offered, p99 1.3 s, Intel(R) Core(TM) i9-14900K.

## Performance

Speed is a number of the machine the run names and decides no verdict. Every job of every trial below was still reconciled, one by one, whether its rate held or not.

### Drain by namespaces and workers

The steady rate of every drain below, by the topology it ran on.

| PostgreSQL | 1 worker | 2 workers | 4 workers | 8 workers |
|---|---:|---:|---:|---:|
| 1 namespace | 73,948 jobs/s | 58,381 jobs/s | 91,717 jobs/s | 53,804 jobs/s |
| 2 namespaces |  | 115,636 jobs/s | 92,609 jobs/s | 121,920 jobs/s |
| 4 namespaces |  |  | 116,289 jobs/s | 145,198 jobs/s |

| SQL Server | 1 worker | 2 workers | 4 workers | 8 workers |
|---|---:|---:|---:|---:|
| 1 namespace | 28,507 jobs/s | 43,285 jobs/s | 66,805 jobs/s | 66,817 jobs/s |
| 2 namespaces |  | 51,554 jobs/s | 78,298 jobs/s | 78,614 jobs/s |
| 4 namespaces |  |  | 81,083 jobs/s | 107,614 jobs/s |

### Drain

How fast do eight workers over two namespaces run and durably complete a backlog enqueued before they start?

Setup: workers: 8 on PostgreSQL, 8 on SQL Server, 1 on SQLite; namespaces: 2 on PostgreSQL, 2 on SQL Server, 1 on SQLite; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 121,920 jobs/s | 10.2 s | 4.02 / 19.8 ms | held |
| SQL Server | 1,000,000 | 78,614 jobs/s | 14.5 s | 0.215 / 2.72 ms | held |
| SQLite | 100,000 | 7,008 jobs/s | 14.4 s | 0.0396 / 0.0601 ms | held |

### Sustained throughput

How many jobs per second, one per enqueue call, does Acta enqueue, run and durably complete with a flat backlog and p99 under 2 s?

Setup: workers: 4 on PostgreSQL, 4 on SQL Server, 1 on SQLite; namespaces: 2 on PostgreSQL, 2 on SQL Server, 1 on SQLite; executors per worker: the product default; enqueue calls in flight: 512 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling on PostgreSQL, by polling on SQL Server, in process on SQLite; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 40,000 | 60 s | 35,406 | 11.0 s | 0.0989 / 0.6 ms | missed: backlog grew 5,961 jobs/s, 400 allowed |
| PostgreSQL | 31,500 | 60 s | 31,606 | 1.1 s | 0.0509 / 0.106 ms | held |
| PostgreSQL | 34,600 | 60 s | 34,761 | 1.4 s | 1.04 / 7.85 ms | held |
| PostgreSQL | 36,300 | 60 s | 35,895 | 1.6 s | 1.81 / 32.7 ms | held |
| PostgreSQL | 38,100 | 60 s | 38,291 | 1.4 s | 0.773 / 3.33 ms | held |
| PostgreSQL | 38,100 | 120 s | 38,310 | 1.7 s | 1.57 / 6.6 ms | held |
| SQL Server | 15,000 | 60 s | 14,980 | 1.0 s | 0.868 / 1.28 ms | held |
| SQL Server | 17,300 | 60 s | 16,557 | 3.7 s | 0.508 / 3.28 ms | missed: backlog grew 1,090 jobs/s, 173 allowed |
| SQL Server | 15,700 | 60 s | 15,720 | 941 ms | 0.422 / 1.06 ms | held |
| SQL Server | 16,500 | 60 s | 16,497 | 916 ms | 1.76 / 1 ms | held |
| SQL Server | 16,500 | 120 s | 16,486 | 2.1 s | 2.19 / 1.48 ms | missed: p99 2.1 s against a 2.0 s target |
| SQL Server | 15,000 | 120 s | 14,999 | 941 ms | 1.55 / 1.17 ms | held |
| SQLite | 750 | 60 s | 686 | 7.2 s | 0.026 / 0.0315 ms | missed: backlog grew 65.2 jobs/s, 7.5 allowed |
| SQLite | 590 | 60 s | 588 | 344 ms | 0.031 / 0.0319 ms | held |
| SQLite | 649 | 60 s | 588 | 7.2 s | 0.0312 / 0.0323 ms | missed: backlog grew 59.1 jobs/s, 6.49 allowed |
| SQLite | 619 | 60 s | 603 | 2.0 s | 0.0298 / 0.0322 ms | missed: backlog grew 13.3 jobs/s, 6.19 allowed |
| SQLite | 590 | 120 s | 578 | 2.7 s | 0.0314 / 0.0324 ms | missed: backlog grew 12.2 jobs/s, 5.9 allowed |
| SQLite | 536 | 120 s | 536 | 35 ms | 0.0308 / 0.0331 ms | held |

Result: PostgreSQL 38,100 jobs/s; SQL Server 14,999 jobs/s; SQLite 536 jobs/s.

### Sustained throughput, one worker

How many jobs per second does one worker of default executors, in the process that enqueues, run and durably complete, one job per enqueue call, with a flat backlog and p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 20,000 | 60 s | 19,807 | 896 ms | 1.29 / 0.0473 ms | held |
| PostgreSQL | 23,100 | 60 s | 23,198 | 1.0 s | 0.314 / 5.62 ms | held |
| PostgreSQL | 30,800 | 60 s | 30,082 | 3.1 s | 0.51 / 2.5 ms | missed: backlog grew 1,025 jobs/s, 308 allowed |
| PostgreSQL | 26,700 | 60 s | 27,417 | 1.2 s | 0.438 / 1.87 ms | held |
| PostgreSQL | 28,000 | 60 s | 28,756 | 1.6 s | 0.427 / 2.77 ms | held |
| PostgreSQL | 29,400 | 60 s | 29,688 | 1.6 s | 0.458 / 3.8 ms | held |
| PostgreSQL | 29,400 | 120 s | 27,740 | 9.7 s | 0.499 / 1.62 ms | missed: backlog grew 1,993 jobs/s, 294 allowed |
| PostgreSQL | 26,700 | 120 s | 26,445 | 3.4 s | 0.966 / 7.79 ms | missed: backlog grew 777 jobs/s, 267 allowed |
| PostgreSQL | 24,200 | 120 s | 24,375 | 722 ms | 0.489 / 0.597 ms | held |
| SQL Server | 10,000 | 60 s | 9,999 | 88 ms | 0.0405 / 0.0736 ms | held |
| SQL Server | 11,500 | 60 s | 11,500 | 115 ms | 1.95 / 0.199 ms | held |
| SQL Server | 15,400 | 60 s | 15,647 | 1.0 s | 2.23 / 0.638 ms | held |
| SQL Server | 27,400 | 60 s | 20,161 | 25.5 s | 1.2 / 2.03 ms | missed: backlog grew 7,450 jobs/s, 274 allowed |
| SQL Server | 20,500 | 60 s | 21,110 | 2.1 s | 2.93 / 3.27 ms | missed: p99 2.1 s against a 2.0 s target |
| SQL Server | 17,800 | 60 s | 18,185 | 1.2 s | 1.48 / 2.97 ms | held |
| SQL Server | 18,700 | 60 s | 19,044 | 906 ms | 4.56 / 21 ms | held |
| SQL Server | 19,600 | 60 s | 19,577 | 1.5 s | 2.1 / 9.24 ms | held |
| SQL Server | 19,600 | 120 s | 19,946 | 1.9 s | 1.39 / 3.32 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Result: PostgreSQL 24,200 jobs/s; SQL Server 19,600 jobs/s.

### Sustained throughput, eight workers over four namespaces

How many jobs per second, one per enqueue call, do eight workers over four namespaces run and durably complete with a flat backlog and p99 under 2 s?

Setup: workers: 8; namespaces: 4; executors per worker: the product default; enqueue calls in flight: 512 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 40,000 | 60 s | 39,559 | 1.7 s | 0.0969 / 0.309 ms | held |
| PostgreSQL | 46,200 | 60 s | 43,621 | 4.8 s | 1.69 / 13.6 ms | missed: backlog grew 2,631 jobs/s, 462 allowed |
| PostgreSQL | 42,000 | 60 s | 41,840 | 1.2 s | 0.696 / 0.169 ms | held |
| PostgreSQL | 44,000 | 60 s | 41,095 | 5.3 s | 2.05 / 22.7 ms | missed: backlog grew 2,408 jobs/s, 440 allowed |
| PostgreSQL | 42,000 | 120 s | 39,368 | 10.5 s | 3.07 / 13.5 ms | missed: backlog grew 2,374 jobs/s, 420 allowed |
| PostgreSQL | 38,100 | 120 s | 38,262 | 1.4 s | 3.16 / 15.6 ms | held |
| SQL Server | 15,000 | 60 s | 15,068 | 983 ms | 0.818 / 2.64 ms | held |
| SQL Server | 17,300 | 60 s | 17,328 | 1.3 s | 0.704 / 3.17 ms | held |
| SQL Server | 23,100 | 60 s | 17,708 | 20.7 s | 0.793 / 3.36 ms | missed: backlog grew 4,955 jobs/s, 231 allowed |
| SQL Server | 20,000 | 60 s | 19,050 | 4.5 s | 0.559 / 2.24 ms | missed: backlog grew 1,203 jobs/s, 200 allowed |
| SQL Server | 18,200 | 60 s | 18,116 | 1.7 s | 0.626 / 2.57 ms | held |
| SQL Server | 19,100 | 60 s | 18,754 | 2.5 s | 0.571 / 2.27 ms | missed: p99 2.5 s against a 2.0 s target |
| SQL Server | 18,200 | 120 s | 17,435 | 6.8 s | 1.28 / 3.09 ms | missed: backlog grew 865 jobs/s, 182 allowed |
| SQL Server | 16,500 | 120 s | 16,461 | 1.3 s | 0.64 / 2.24 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Result: PostgreSQL 38,100 jobs/s; SQL Server 16,461 jobs/s.

### Enqueue, one job per call

How fast are single-job enqueue calls acknowledged, each in its own transaction, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 10,000 | 60 s | 0 | 22 ms | 0.0565 / 0.474 ms | held |
| SQL Server | 5,000 | 60 s | 0 | 40 ms | 1.51 / 0.0517 ms | held |
| SQLite | 200 | 60 s | 0 | 21 ms | 0.0385 / 0.0445 ms | held |

Result: PostgreSQL held 10,000/s offered; SQL Server held 5,000/s offered; SQLite held 200/s offered.

### Enqueue in batches of 100

How fast are batches of 100 jobs acknowledged, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 100; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 10,000 | 60 s | 0 | 26 ms | 2.71 / 11 ms | held |
| SQL Server | 5,000 | 60 s | 0 | 42 ms | 1.65 / 0.0587 ms | held |
| SQLite | 5,000 | 60 s | 0 | 26 ms | 0.0343 / 0.0486 ms | held |

Result: PostgreSQL held 10,000/s offered; SQL Server held 5,000/s offered; SQLite held 5,000/s offered.

### Enqueue in batches of 1,000

How fast are batches of 1,000 jobs acknowledged, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1,000; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 20,000 | 60 s | 0 | 79 ms | 2.3 / 9.23 ms | held |
| SQL Server | 10,000 | 60 s | 0 | 165 ms | 1.04 / 0.187 ms | held |
| SQLite | 10,000 | 60 s | 0 | 49 ms | 0.0392 / 0.099 ms | held |

Result: PostgreSQL held 20,000/s offered; SQL Server held 10,000/s offered; SQLite held 10,000/s offered.

### Drain, one worker

How fast does one worker run and durably complete a backlog enqueued before it starts?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 73,948 jobs/s | 15.2 s | 0.139 / 0.414 ms | held |
| SQL Server | 1,000,000 | 28,507 jobs/s | 38 s | 2.54 / 5.06 ms | held |
| SQLite | 50,000 | 8,671 jobs/s | 5.42 s | 0.0319 / 0.0378 ms | held |

### Drain, two workers on one namespace

How fast do two workers on one namespace drain a backlog enqueued before they start?

Setup: workers: 2; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 58,381 jobs/s | 19.3 s | 8.82 / 43.4 ms | held |
| SQL Server | 1,000,000 | 43,285 jobs/s | 25.3 s | 3.57 / 74.3 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, four workers on one namespace

How fast do four workers on one namespace drain a backlog enqueued before they start?

Setup: workers: 4; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 91,717 jobs/s | 12.6 s | 0.232 / 1.45 ms | held |
| SQL Server | 1,000,000 | 66,805 jobs/s | 16.7 s | 5.56 / 35.7 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, eight workers on one namespace

How fast do eight workers on one namespace drain a backlog enqueued before they start?

Setup: workers: 8; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 53,804 jobs/s | 21 s | 1.51 / 6.75 ms | held |
| SQL Server | 1,000,000 | 66,817 jobs/s | 16 s | 5.57 / 134 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, two workers

How fast do two workers over two namespaces drain a backlog enqueued before they start?

Setup: workers: 2; namespaces: 2; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 115,636 jobs/s | 10.9 s | 8.89 / 42.2 ms | held |
| SQL Server | 1,000,000 | 51,554 jobs/s | 21.2 s | 3.03 / 53.8 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, four workers

How fast do four workers over two namespaces drain a backlog enqueued before they start?

Setup: workers: 4; namespaces: 2; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 92,609 jobs/s | 12.9 s | 14.5 / 57 ms | held |
| SQL Server | 1,000,000 | 78,298 jobs/s | 14.6 s | 5.09 / 55.3 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, four workers over four namespaces

How fast do four workers over four namespaces drain a backlog enqueued before they start?

Setup: workers: 4; namespaces: 4; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 116,289 jobs/s | 10.1 s | 11.7 / 44.5 ms | held |
| SQL Server | 1,000,000 | 81,083 jobs/s | 14.1 s | 2.88 / 29.2 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, eight workers over four namespaces

How fast do eight workers over four namespaces drain a backlog enqueued before they start?

Setup: workers: 8; namespaces: 4; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 145,198 jobs/s | 7.51 s | 6.83 / 25.7 ms | held |
| SQL Server | 1,000,000 | 107,614 jobs/s | 11.1 s | 4.69 / 32.4 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Throughput, 32 executors

Does one worker with 32 executors hold the stream its default configuration holds?

Setup: workers: 1; namespaces: 1; executors per worker: 32; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 31 ms | 0.106 / 0.0289 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 50 ms | 2.99 / 0.32 ms | held |
| SQLite | 160 | 60 s | 160 | 47 ms | 0.0332 / 0.036 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 160/s offered.

### Three persisted steps

Do jobs that commit three checkpoints each hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1,000 | 60 s | 1,000 | 42 ms | 0.042 / 0.233 ms | held |
| SQL Server | 1,000 | 60 s | 1,000 | 56 ms | 0.0624 / 0.772 ms | held |
| SQLite | 40 | 60 s | 40 | 34 ms | 0.0383 / 0.0407 ms | held |

Result: PostgreSQL held 1,000/s offered; SQL Server held 1,000/s offered; SQLite held 40/s offered.

### Ten persisted steps

How many jobs per second that each commit ten durable steps does Acta run and durably complete with a flat backlog and p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 500 | 60 s | 500 | 69 ms | 0.0354 / 0.0276 ms | held |
| SQL Server | 500 | 60 s | 500 | 81 ms | 0.0301 / 0.044 ms | held |
| SQLite | 4 | 60 s | 4 | 48 ms | 0.0495 / 0.0504 ms | held |

Result: PostgreSQL held 500/s offered; SQL Server held 500/s offered; SQLite held 4/s offered.

### A hundred persisted steps

How many jobs per second that each commit a hundred durable steps does Acta run and durably complete with a flat backlog and p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 50 | 60 s | 50 | 431 ms | 0.0296 / 0.0265 ms | held |
| SQL Server | 50 | 60 s | 50 | 420 ms | 0.0285 / 0.036 ms | held |
| SQLite | 1 | 60 s | 1 | 235 ms | 0.12 / 0.327 ms | held |

Result: PostgreSQL held 50/s offered; SQL Server held 50/s offered; SQLite held 1/s offered.

### Transient failure and retry

With one job in four failing twice before it succeeds, does the stream hold its rate with p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 2.1 s | 0.28 / 2.29 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 2.1 s | 0.067 / 0.152 ms | held |
| SQLite | 400 | 60 s | 400 | 2.1 s | 0.0284 / 0.03 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 400/s offered.

### Fixed CPU work

Do jobs that each hash for a fixed number of rounds hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 60 s | 4,000 | 36 ms | 0.0537 / 0.0311 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 57 ms | 0.0518 / 0.166 ms | held |
| SQLite | 400 | 60 s | 400 | 23 ms | 0.0293 / 0.035 ms | held |

Result: PostgreSQL held 4,000/s offered; SQL Server held 2,500/s offered; SQLite held 400/s offered.

### Payloads of 256 B

Do jobs carrying a 256-byte payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 60 s | 3,999 | 29 ms | 0.113 / 0.0719 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 47 ms | 0.0316 / 0.0566 ms | held |
| SQLite | 120 | 60 s | 120 | 20 ms | 0.0364 / 0.0421 ms | held |

Result: PostgreSQL held 4,000/s offered; SQL Server held 2,500/s offered; SQLite held 120/s offered.

### Payloads of 4 KB

Do jobs carrying a 4 KB payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 199 ms | 5.77 / 20.5 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 51 ms | 0.381 / 1.06 ms | held |
| SQLite | 320 | 60 s | 320 | 18 ms | 0.032 / 0.0327 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 320/s offered.

### Payloads of 256 B, 4 KB and 64 KB mixed

Do jobs carrying payloads of three sizes in turn hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 2,500 | 60 s | 2,500 | 502 ms | 9.53 / 50.1 ms | held |
| SQL Server | 1,000 | 60 s | 1,000 | 51 ms | 2.66 / 23.6 ms | held |
| SQLite | 400 | 60 s | 400 | 26 ms | 0.0296 / 0.0356 ms | held |

Result: PostgreSQL held 2,500/s offered; SQL Server held 1,000/s offered; SQLite held 400/s offered.

### Payloads of 64 KB

Do jobs carrying a 64 KB payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1,000 | 60 s | 1,000 | 107 ms | 2.59 / 15 ms | held |
| SQL Server | 500 | 60 s | 500 | 51 ms | 1.46 / 5.74 ms | held |
| SQLite | 120 | 60 s | 120 | 102 ms | 0.0361 / 0.0386 ms | held |

Result: PostgreSQL held 1,000/s offered; SQL Server held 500/s offered; SQLite held 120/s offered.

### A thousand lanes

Spread over a thousand ordered lanes, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 60 s | 3,997 | 26 ms | 0.165 / 1.63 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 52 ms | 6.7 / 0.132 ms | held |
| SQLite | 120 | 60 s | 120 | 41 ms | 0.0332 / 0.0348 ms | held |

Result: PostgreSQL held 4,000/s offered; SQL Server held 2,500/s offered; SQLite held 120/s offered.

### Operator queries during processing

While the stream runs, do the operator list queries answer quickly, and does the stream keep its rate?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 33 ms | 0.308 / 0.0307 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 47 ms | 0.073 / 0.145 ms | held |
| SQLite | 320 | 60 s | 320 | 35 ms | 0.0335 / 0.0345 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 320/s offered.

### Parked work alongside

With a large population of jobs parked on signals, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 4,999 | 36 ms | 0.26 / 1.14 ms | held |
| SQL Server | 1,500 | 60 s | 1,500 | 48 ms | 0.0566 / 0.15 ms | held |
| SQLite | 400 | 60 s | 400 | 23 ms | 0.0333 / 0.0345 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 1,500/s offered; SQLite held 400/s offered.

### Future high-priority work alongside

With a large population of high-priority jobs due tomorrow, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 34 ms | 0.507 / 4.52 ms | held |
| SQL Server | 1,000 | 60 s | 1,000 | 40 ms | 1.01 / 0.189 ms | held |
| SQLite | 160 | 60 s | 160 | 19 ms | 0.0322 / 0.0331 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 1,000/s offered; SQLite held 160/s offered.

### Ten children and a join

Do parents that fan out ten children and join them hold their offered rate with p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 60 s | 250 | 210 ms | 0.147 / 0.0304 ms | held |
| SQL Server | 200 | 60 s | 200 | 238 ms | 0.149 / 0.752 ms | held |
| SQLite | 24 | 60 s | 23.9 | 385 ms | 0.0238 / 0.0282 ms | held |

Result: PostgreSQL held 250/s offered; SQL Server held 200/s offered; SQLite held 24/s offered.

### Ten children and a join, two workers

Do parents that fan out ten children and join them hold their offered rate with p99 under 10 s when two worker processes share the namespace?

Setup: workers: 2; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 60 s | 250 | 243 ms | 0.215 / 0.0335 ms | held |
| SQL Server | 200 | 60 s | 200 | 251 ms | 0.167 / 0.55 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Result: PostgreSQL held 250/s offered; SQL Server held 200/s offered.

### Controlled I/O through an idempotent sink

Do jobs that each call an external idempotent sink for 5 ms hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 60 s | 250 | 40 ms | 0.0285 / 0.0312 ms | held |
| SQL Server | 200 | 60 s | 200 | 58 ms | 0.0269 / 0.0294 ms | held |
| SQLite | 80 | 60 s | 80 | 59 ms | 0.0341 / 0.0353 ms | held |

Result: PostgreSQL held 250/s offered; SQL Server held 200/s offered; SQLite held 80/s offered.

### Short and long work mixed

Do no-op, CPU, sink, timer and fan-out jobs mixed in turn hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 600 | 60 s | 600 | 1.0 s | 0.111 / 0.03 ms | held |
| SQL Server | 500 | 60 s | 500 | 1.1 s | 0.146 / 0.827 ms | held |
| SQLite | 80 | 60 s | 80 | 1.1 s | 0.0236 / 0.0287 ms | held |

Result: PostgreSQL held 600/s offered; SQL Server held 500/s offered; SQLite held 80/s offered.

### Throughput, one executor

Does a worker with a single executor keep up with a modest stream, so the result shows its serial cost?

Setup: workers: 1; namespaces: 1; executors per worker: 1; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 150 | 60 s | 150 | 29 ms | 0.0232 / 0.0264 ms | held |
| SQL Server | 150 | 60 s | 150 | 87 ms | 0.0235 / 0.0239 ms | held |
| SQLite | 100 | 60 s | 100 | 30 ms | 0.0316 / 0.0319 ms | held |

Result: PostgreSQL held 150/s offered; SQL Server held 150/s offered; SQLite held 100/s offered.

### One hot lane

How fast does one ordered lane hand its jobs over, each waiting for the previous completion to commit?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 60 | 60 s | 60 | 24 ms | 0.0286 / 0.0301 ms | held |
| SQL Server | 100 | 60 s | 100 | 312 ms | 0.0276 / 0.032 ms | held |
| SQLite | 80 | 60 s | 80 | 30 ms | 0.032 / 0.0342 ms | held |

Result: PostgreSQL held 60/s offered; SQL Server held 100/s offered; SQLite held 80/s offered.

### One hot concurrency key

With every job sharing one concurrency key of limit one, does a stream of one a second keep a flat backlog with p99 under 30 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 30.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1 | 60 s | 1 | 42 ms | 0.507 / 2.85 ms | held |
| SQL Server | 1 | 60 s | 1 | 45 ms | 0.236 / 1.06 ms | held |
| SQLite | 4 | 60 s | 4 | 31 ms | 0.061 / 0.0671 ms | held |

Result: PostgreSQL held 1/s offered; SQL Server held 1/s offered; SQLite held 4/s offered.

### Fifteen-minute endurance, every durable write

Does a fifteen-minute workload that makes every durable write a handler can make keep a flat backlog, a bounded p99, and bounded database bloat and WAL/log growth?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 700 | 900 s | 626 | 1.0 s | 0.0417 / 0.204 ms | held |
| SQL Server | 350 | 900 s | 313 | 1.0 s | 0.13 / 0.544 ms | held |
| SQLite | 56 | 900 s | 50.1 | 1.1 s | 0.0286 / 0.0301 ms | held |

Result: PostgreSQL held 700/s offered; SQL Server held 350/s offered; SQLite held 56/s offered.

### Overload, then recovery

Offered more than it can run, does the backlog grow, and does it fall back once the offered rate drops?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 20,000 | 60 s | 19,996 | 787 ms | 2.37 / 0.211 ms | held |
| PostgreSQL | 40,000 | 60 s | 32,267 | 25.3 s | 2.36 / 0.373 ms | missed: backlog grew 8,788 jobs/s, 400 allowed |
| PostgreSQL | 96,800, then 3,227 | 60 s | 18,822 | 23.0 s | 3.83 / 0.0557 ms | pass: the backlog grew, then fell back in 25.8 s |
| SQL Server | 10,000 | 60 s | 9,998 | 90 ms | 0.062 / 0.124 ms | held |
| SQL Server | 20,000 | 60 s | 19,804 | 3.0 s | 1.39 / 3.09 ms | missed: backlog grew 415 jobs/s, 200 allowed |
| SQL Server | 59,413, then 1,980 | 60 s | 11,552 | 15.5 s | 1.33 / 0.209 ms | pass: the backlog grew, then fell back in 17.2 s |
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
| Crash inside a database step | pass | pass | pass |
| Crash after a database step commits | pass | pass | pass |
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
- Commit `a070530c301ae32596695ca40bcb49ba2f88d2c3`, measurement version 4, written standard `d62d93ea990b`.
- Machine: Intel(R) Core(TM) i9-14900K, 24 cores, 32 logical processors, Microsoft Windows 10.0.26300, .NET 10.0.16.
- Docker VM: 32 CPUs, 46.9 GB; measured containers capped at PostgreSQL 32031 MB, SQL Server 32031 MB.
- PostgreSQL: peak 262 database connections.
- SQL Server: peak 214 database connections.
- SQLite: peak 0 database connections.
- Wall time: performance on PostgreSQL 1 h 31 min, correctness on PostgreSQL 7 min, chaos on PostgreSQL 17 min, performance on SQL Server 1 h 30 min, correctness on SQL Server 11 min, chaos on SQL Server 28 min, performance on SQLite 51 min, correctness on SQLite 7 min, chaos on SQLite 7 min; correctness runs on every database at once, chaos one server at a time with SQLite beside them.
- Evidence: 40.5 MB of a 50 MB budget.
- A rate holds when every scheduled arrival reached an outcome and none was refused, the backlog trend stayed within 1% of the rate, p99 stayed within the target, at most 0.1% of arrivals were picked up late by the harness, and every job reconciled. These are the rc.6 criteria.
- p99 runs from an arrival's scheduled instant to its job's durable completion, or to the enqueue call's answer in an enqueue-only scenario. A scenario that streams arrivals to one worker in one namespace runs that worker in the process that enqueues, as a single Acta host does: it shares that process's heap and thread pool and the enqueue calls' connection pool, and each enqueue wakes it at once. A worker process claims again while its claims return jobs; after an empty claim it waits up to its 1 s safety poll.

| Disk, by phase and drive | Windows counters |
|---|---|
| chaos \| 0 c: | write 3.19 ms mean, 8.06 ms p95, 6 writes/s, 99% idle, 1381 samples |
| chaos \| 1 d: | write 0.18 ms mean, 0.54 ms p95, 1010 writes/s, 47% idle, 1381 samples |
| correctness \| 0 c: | write 3.31 ms mean, 7.60 ms p95, 13 writes/s, 99% idle, 357 samples |
| correctness \| 1 d: | write 0.29 ms mean, 1.41 ms p95, 437 writes/s, 90% idle, 357 samples |
| mssql \| 0 c: | write 3.61 ms mean, 8.05 ms p95, 14 writes/s, 99% idle, 2717 samples |
| mssql \| 1 d: | write 1.17 ms mean, 2.57 ms p95, 2068 writes/s, 33% idle, 2717 samples |
| pg \| 0 c: | write 3.47 ms mean, 7.99 ms p95, 21 writes/s, 99% idle, 2728 samples |
| pg \| 1 d: | write 1.38 ms mean, 2.71 ms p95, 1166 writes/s, 40% idle, 2728 samples |
| sqlite \| 0 c: | write 2.74 ms mean, 8.02 ms p95, 29 writes/s, 99% idle, 1539 samples |
| sqlite \| 1 d: | write 0.03 ms mean, 0.06 ms p95, 959 writes/s, 64% idle, 1539 samples |
