# Acta Verify: PASS

The release suite on PostgreSQL, SQL Server, SQLite, commit `a703753af`, started 2026-12-26 21:13 UTC, 4 h 45 min, on Intel(R) Core(TM) i9-14900K.

| | PostgreSQL | SQL Server | SQLite |
|---|---|---|---|
| Correctness | pass | pass | pass |
| Crash-recovery chaos | pass, 1,000,000 jobs, 84 busy kills reclaimed | pass, 1,000,000 jobs, 81 busy kills reclaimed | pass, 10,000 jobs, 30 busy kills reclaimed |
| Ledger checks | pass, 140 trials checked | pass, 140 trials checked | pass, 110 trials checked |
| Drain | 121,578 jobs/s | 76,552 jobs/s | 7,003 jobs/s |
| Throughput | 38,100 jobs/s | 17,168 jobs/s | 562 jobs/s |
| Throughput, one worker | 25,202 jobs/s | 18,700 jobs/s | not written |
| Throughput, eight workers over four namespaces | 36,252 jobs/s | 17,300 jobs/s | not written |

> **38,100 fully executed, durably completed jobs per second** on PostgreSQL: 4 workers polling for work, one job per enqueue call, up to 512 calls in flight, held 120 s at 38,100/s offered, p99 931 ms, Intel(R) Core(TM) i9-14900K.

> **17,168 fully executed, durably completed jobs per second** on SQL Server: 4 workers polling for work, one job per enqueue call, up to 256 calls in flight, held 120 s at 17,300/s offered, p99 1.5 s, Intel(R) Core(TM) i9-14900K.

> **562 fully executed, durably completed jobs per second** on SQLite: 1 worker, woken in process, one job per enqueue call, up to 8 calls in flight, held 120 s at 562/s offered, p99 74 ms, Intel(R) Core(TM) i9-14900K.

> **25,202 fully executed, durably completed jobs per second** on PostgreSQL: 1 worker, woken in process, one job per enqueue call, up to 256 calls in flight, held 120 s at 25,400/s offered, p99 1.1 s, Intel(R) Core(TM) i9-14900K.

> **18,700 fully executed, durably completed jobs per second** on SQL Server: 1 worker, woken in process, one job per enqueue call, up to 256 calls in flight, held 120 s at 18,700/s offered, p99 137 ms, Intel(R) Core(TM) i9-14900K.

> **36,252 fully executed, durably completed jobs per second** on PostgreSQL: 8 workers polling for work, one job per enqueue call, up to 512 calls in flight, held 120 s at 36,300/s offered, p99 1.7 s, Intel(R) Core(TM) i9-14900K.

> **17,300 fully executed, durably completed jobs per second** on SQL Server: 8 workers polling for work, one job per enqueue call, up to 256 calls in flight, held 120 s at 17,300/s offered, p99 1.2 s, Intel(R) Core(TM) i9-14900K.

## Performance

Speed is a number of the machine the run names and decides no verdict. Every job of every trial below was still reconciled, one by one, whether its rate held or not.

### Drain by namespaces and workers

The steady rate of every drain below, by the topology it ran on.

| PostgreSQL | 1 worker | 2 workers | 4 workers | 8 workers |
|---|---:|---:|---:|---:|
| 1 namespace | 46,469 jobs/s | 58,796 jobs/s | 66,180 jobs/s | 83,283 jobs/s |
| 2 namespaces |  | 115,869 jobs/s | 128,086 jobs/s | 121,578 jobs/s |
| 4 namespaces |  |  | 119,469 jobs/s | 128,407 jobs/s |

| SQL Server | 1 worker | 2 workers | 4 workers | 8 workers |
|---|---:|---:|---:|---:|
| 1 namespace | 26,276 jobs/s | 41,213 jobs/s | 66,173 jobs/s | 69,494 jobs/s |
| 2 namespaces |  | 54,666 jobs/s | 85,149 jobs/s | 76,552 jobs/s |
| 4 namespaces |  |  | 79,283 jobs/s | 106,216 jobs/s |

### Drain

How fast do eight workers over two namespaces run and durably complete a backlog enqueued before they start?

Setup: workers: 8 on PostgreSQL, 8 on SQL Server, 1 on SQLite; namespaces: 2 on PostgreSQL, 2 on SQL Server, 1 on SQLite; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 121,578 jobs/s | 9.85 s | 0.131 / 0.298 ms | held |
| SQL Server | 1,000,000 | 76,552 jobs/s | 13.6 s | 3.97 / 63.4 ms | held |
| SQLite | 100,000 | 7,003 jobs/s | 14.4 s | 0.042 / 0.124 ms | held |

### Sustained throughput

How many jobs per second, one per enqueue call, does Acta enqueue, run and durably complete with a flat backlog and p99 under 2 s?

Setup: workers: 4 on PostgreSQL, 4 on SQL Server, 1 on SQLite; namespaces: 2 on PostgreSQL, 2 on SQL Server, 1 on SQLite; executors per worker: the product default; enqueue calls in flight: 512 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling on PostgreSQL, by polling on SQL Server, in process on SQLite; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 40,000 | 60 s | 35,300 | 9.6 s | 0.278 / 0.504 ms | missed: backlog grew 5,597 jobs/s, 400 allowed |
| PostgreSQL | 31,500 | 60 s | 31,566 | 921 ms | 0.119 / 0.446 ms | held |
| PostgreSQL | 34,600 | 60 s | 34,825 | 872 ms | 0.559 / 0.85 ms | held |
| PostgreSQL | 36,300 | 60 s | 36,293 | 906 ms | 1.31 / 13.7 ms | held |
| PostgreSQL | 38,100 | 60 s | 38,460 | 877 ms | 1.02 / 10.5 ms | held |
| PostgreSQL | 38,100 | 120 s | 38,153 | 931 ms | 3.86 / 8.83 ms | held |
| SQL Server | 15,000 | 60 s | 14,999 | 1.2 s | 1.95 / 5.15 ms | held |
| SQL Server | 17,300 | 60 s | 17,374 | 427 ms | 0.375 / 0.935 ms | held |
| SQL Server | 23,100 | 60 s | 19,069 | 15.3 s | 0.747 / 1.25 ms | missed: backlog grew 3,542 jobs/s, 231 allowed |
| SQL Server | 20,000 | 60 s | 18,683 | 6.6 s | 1.05 / 2.73 ms | missed: backlog grew 1,239 jobs/s, 200 allowed |
| SQL Server | 18,200 | 60 s | 17,526 | 3.2 s | 0.375 / 1.19 ms | missed: backlog grew 286 jobs/s, 182 allowed |
| SQL Server | 17,300 | 120 s | 17,168 | 1.5 s | 1.77 / 1.23 ms | held |
| SQLite | 750 | 60 s | 759 | 7.9 s | 0.0196 / 0.0258 ms | missed: p99 7.9 s against a 2.0 s target |
| SQLite | 681 | 60 s | 620 | 6.3 s | 0.0194 / 0.0245 ms | missed: backlog grew 65.4 jobs/s, 6.81 allowed |
| SQLite | 536 | 60 s | 536 | 28 ms | 0.0248 / 0.0256 ms | held |
| SQLite | 590 | 60 s | 577 | 1.4 s | 0.0228 / 0.025 ms | missed: backlog grew 15.3 jobs/s, 5.9 allowed |
| SQLite | 562 | 60 s | 562 | 29 ms | 0.0232 / 0.024 ms | held |
| SQLite | 562 | 120 s | 562 | 74 ms | 0.0241 / 0.0258 ms | held |

Result: PostgreSQL 38,100 jobs/s; SQL Server 17,168 jobs/s; SQLite 562 jobs/s.

### Sustained throughput, one worker

How many jobs per second does one worker of default executors, in the process that enqueues, run and durably complete, one job per enqueue call, with a flat backlog and p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 20,000 | 60 s | 20,004 | 44 ms | 0.0426 / 0.0344 ms | held |
| PostgreSQL | 23,100 | 60 s | 23,095 | 333 ms | 2.03 / 2.04 ms | held |
| PostgreSQL | 30,800 | 60 s | 28,269 | 5.9 s | 4.12 / 9.88 ms | missed: backlog grew 2,645 jobs/s, 308 allowed |
| PostgreSQL | 26,700 | 60 s | 26,684 | 377 ms | 1.21 / 13.1 ms | held |
| PostgreSQL | 28,000 | 60 s | 27,938 | 222 ms | 0.127 / 0.678 ms | held |
| PostgreSQL | 29,400 | 60 s | 28,330 | 2.5 s | 0.512 / 7.16 ms | missed: backlog grew 1,004 jobs/s, 294 allowed |
| PostgreSQL | 28,000 | 120 s | 27,364 | 2.8 s | 0.227 / 1.76 ms | missed: backlog grew 524 jobs/s, 280 allowed |
| PostgreSQL | 25,400 | 120 s | 25,202 | 1.1 s | 0.621 / 2.57 ms | held |
| SQL Server | 10,000 | 60 s | 10,002 | 67 ms | 0.206 / 0.204 ms | held |
| SQL Server | 11,500 | 60 s | 11,499 | 87 ms | 0.122 / 0.39 ms | held |
| SQL Server | 15,400 | 60 s | 15,413 | 110 ms | 1.27 / 1.7 ms | held |
| SQL Server | 27,400 | 60 s | 23,216 | 14.7 s | 1.63 / 1.95 ms | missed: backlog grew 2,934 jobs/s, 274 allowed |
| SQL Server | 20,500 | 60 s | 19,442 | 3.9 s | 1.63 / 0.854 ms | missed: backlog grew 1,019 jobs/s, 205 allowed |
| SQL Server | 17,800 | 60 s | 17,808 | 98 ms | 1.79 / 0.185 ms | held |
| SQL Server | 18,700 | 60 s | 18,674 | 185 ms | 0.778 / 9.37 ms | held |
| SQL Server | 19,600 | 60 s | 19,241 | 1.6 s | 2.23 / 5.17 ms | missed: backlog grew 282 jobs/s, 196 allowed |
| SQL Server | 18,700 | 120 s | 18,715 | 137 ms | 1.29 / 1.8 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Result: PostgreSQL 25,202 jobs/s; SQL Server 18,700 jobs/s.

### Sustained throughput, eight workers over four namespaces

How many jobs per second, one per enqueue call, do eight workers over four namespaces run and durably complete with a flat backlog and p99 under 2 s?

Setup: workers: 8; namespaces: 4; executors per worker: the product default; enqueue calls in flight: 512 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 40,000 | 60 s | 39,983 | 891 ms | 1.53 / 15.6 ms | held |
| PostgreSQL | 46,200 | 60 s | 43,850 | 4.5 s | 3.27 / 21.8 ms | missed: backlog grew 2,312 jobs/s, 462 allowed |
| PostgreSQL | 42,000 | 60 s | 41,487 | 1.0 s | 2.04 / 7.32 ms | held |
| PostgreSQL | 44,000 | 60 s | 44,066 | 1.3 s | 2.44 / 9.25 ms | held |
| PostgreSQL | 44,000 | 120 s | 41,092 | 9.4 s | 4.27 / 11.3 ms | missed: backlog grew 3,431 jobs/s, 440 allowed |
| PostgreSQL | 40,000 | 120 s | 39,997 | 2.4 s | 1.9 / 3.84 ms | missed: p99 2.4 s against a 2.0 s target |
| PostgreSQL | 36,300 | 120 s | 36,252 | 1.7 s | 3.32 / 4.38 ms | held |
| SQL Server | 15,000 | 60 s | 15,007 | 863 ms | 0.603 / 1.85 ms | held |
| SQL Server | 17,300 | 60 s | 17,388 | 831 ms | 0.398 / 1.89 ms | held |
| SQL Server | 23,100 | 60 s | 16,945 | 24.0 s | 0.705 / 1.98 ms | missed: backlog grew 6,263 jobs/s, 231 allowed |
| SQL Server | 20,000 | 60 s | 20,253 | 5.7 s | 0.37 / 1.99 ms | missed: p99 5.7 s against a 2.0 s target |
| SQL Server | 18,200 | 60 s | 18,063 | 1.2 s | 0.38 / 1.81 ms | missed: backlog grew 199 jobs/s, 182 allowed |
| SQL Server | 17,300 | 120 s | 17,344 | 1.2 s | 0.726 / 2.36 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Result: PostgreSQL 36,252 jobs/s; SQL Server 17,300 jobs/s.

### Enqueue, one job per call

How fast are single-job enqueue calls acknowledged, each in its own transaction, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 10,000 | 60 s | 0 | 26 ms | 0.248 / 2.02 ms | held |
| SQL Server | 5,000 | 60 s | 0 | 33 ms | 0.829 / 0.0703 ms | held |
| SQLite | 200 | 60 s | 0 | 23 ms | 0.043 / 0.048 ms | held |

Result: PostgreSQL held 10,000/s offered; SQL Server held 5,000/s offered; SQLite held 200/s offered.

### Enqueue in batches of 100

How fast are batches of 100 jobs acknowledged, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 100; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 10,000 | 60 s | 0 | 22 ms | 0.52 / 1.56 ms | held |
| SQL Server | 5,000 | 60 s | 0 | 41 ms | 1.57 / 0.0438 ms | held |
| SQLite | 5,000 | 60 s | 0 | 28 ms | 0.0302 / 0.0483 ms | held |

Result: PostgreSQL held 10,000/s offered; SQL Server held 5,000/s offered; SQLite held 5,000/s offered.

### Enqueue in batches of 1,000

How fast are batches of 1,000 jobs acknowledged, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1,000; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 20,000 | 60 s | 0 | 50 ms | 0.533 / 0.149 ms | held |
| SQL Server | 10,000 | 60 s | 0 | 145 ms | 0.0233 / 0.0325 ms | held |
| SQLite | 10,000 | 60 s | 0 | 52 ms | 0.0438 / 0.131 ms | held |

Result: PostgreSQL held 20,000/s offered; SQL Server held 10,000/s offered; SQLite held 10,000/s offered.

### Drain, one worker

How fast does one worker run and durably complete a backlog enqueued before it starts?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 46,469 jobs/s | 22 s | 0.71 / 4.4 ms | held |
| SQL Server | 1,000,000 | 26,276 jobs/s | 37.9 s | 1.5 / 8.68 ms | held |
| SQLite | 50,000 | 8,905 jobs/s | 5.54 s | 0.0357 / 0.109 ms | held |

### Drain, two workers on one namespace

How fast do two workers on one namespace drain a backlog enqueued before they start?

Setup: workers: 2; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 58,796 jobs/s | 17.3 s | 12.9 / 62.3 ms | held |
| SQL Server | 1,000,000 | 41,213 jobs/s | 24.6 s | 2.83 / 31.8 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, four workers on one namespace

How fast do four workers on one namespace drain a backlog enqueued before they start?

Setup: workers: 4; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 66,180 jobs/s | 15.2 s | 8.96 / 53.2 ms | held |
| SQL Server | 1,000,000 | 66,173 jobs/s | 15.6 s | 0.287 / 2.7 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, eight workers on one namespace

How fast do eight workers on one namespace drain a backlog enqueued before they start?

Setup: workers: 8; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 83,283 jobs/s | 12.5 s | 0.0963 / 0.221 ms | held |
| SQL Server | 1,000,000 | 69,494 jobs/s | 15 s | 3.17 / 26.9 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, two workers

How fast do two workers over two namespaces drain a backlog enqueued before they start?

Setup: workers: 2; namespaces: 2; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 115,869 jobs/s | 9.17 s | 0.0942 / 0.227 ms | held |
| SQL Server | 1,000,000 | 54,666 jobs/s | 18.6 s | 3.02 / 39 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, four workers

How fast do four workers over two namespaces drain a backlog enqueued before they start?

Setup: workers: 4; namespaces: 2; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 128,086 jobs/s | 8.05 s | 0.104 / 0.205 ms | held |
| SQL Server | 1,000,000 | 85,149 jobs/s | 12.4 s | 0.111 / 0.392 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, four workers over four namespaces

How fast do four workers over four namespaces drain a backlog enqueued before they start?

Setup: workers: 4; namespaces: 4; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 119,469 jobs/s | 8.69 s | 2.65 / 8.21 ms | held |
| SQL Server | 1,000,000 | 79,283 jobs/s | 12.7 s | 2.51 / 23.6 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, eight workers over four namespaces

How fast do eight workers over four namespaces drain a backlog enqueued before they start?

Setup: workers: 8; namespaces: 4; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 128,407 jobs/s | 8.1 s | 18.9 / 54.4 ms | held |
| SQL Server | 1,000,000 | 106,216 jobs/s | 10.8 s | 3.34 / 27.4 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Throughput, 32 executors

Does one worker with 32 executors hold the stream its default configuration holds?

Setup: workers: 1; namespaces: 1; executors per worker: 32; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,001 | 31 ms | 0.0859 / 0.0204 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 47 ms | 2.26 / 0.0869 ms | held |
| SQLite | 160 | 60 s | 160 | 19 ms | 0.0266 / 0.0282 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 160/s offered.

### Three persisted steps

Do jobs that commit three checkpoints each hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1,000 | 60 s | 1,000 | 41 ms | 0.0268 / 0.17 ms | held |
| SQL Server | 1,000 | 60 s | 1,000 | 55 ms | 0.0644 / 0.226 ms | held |
| SQLite | 40 | 60 s | 40 | 35 ms | 0.0296 / 0.0329 ms | held |

Result: PostgreSQL held 1,000/s offered; SQL Server held 1,000/s offered; SQLite held 40/s offered.

### Ten persisted steps

How many jobs per second that each commit ten durable steps does Acta run and durably complete with a flat backlog and p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 500 | 60 s | 500 | 69 ms | 0.0225 / 0.0406 ms | held |
| SQL Server | 500 | 60 s | 500 | 81 ms | 0.0208 / 0.0518 ms | held |
| SQLite | 4 | 60 s | 4 | 33 ms | 0.039 / 0.102 ms | held |

Result: PostgreSQL held 500/s offered; SQL Server held 500/s offered; SQLite held 4/s offered.

### A hundred persisted steps

How many jobs per second that each commit a hundred durable steps does Acta run and durably complete with a flat backlog and p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 50 | 60 s | 50 | 431 ms | 0.0188 / 0.0178 ms | held |
| SQL Server | 50 | 60 s | 50 | 404 ms | 0.0148 / 0.0178 ms | held |
| SQLite | 1 | 60 s | 1 | 73 ms | 0.102 / 0.208 ms | held |

Result: PostgreSQL held 50/s offered; SQL Server held 50/s offered; SQLite held 1/s offered.

### Transient failure and retry

With one job in four failing twice before it succeeds, does the stream hold its rate with p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 2.1 s | 0.179 / 0.0223 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 2.1 s | 0.0437 / 0.151 ms | held |
| SQLite | 400 | 60 s | 400 | 2.1 s | 0.0232 / 0.0613 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 400/s offered.

### Fixed CPU work

Do jobs that each hash for a fixed number of rounds hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 60 s | 4,000 | 41 ms | 0.123 / 1.46 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 54 ms | 0.0269 / 0.0636 ms | held |
| SQLite | 400 | 60 s | 400 | 22 ms | 0.0215 / 0.0226 ms | held |

Result: PostgreSQL held 4,000/s offered; SQL Server held 2,500/s offered; SQLite held 400/s offered.

### Payloads of 256 B

Do jobs carrying a 256-byte payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 60 s | 4,000 | 31 ms | 0.168 / 0.0353 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 52 ms | 0.048 / 0.107 ms | held |
| SQLite | 120 | 60 s | 120 | 20 ms | 0.0282 / 0.0371 ms | held |

Result: PostgreSQL held 4,000/s offered; SQL Server held 2,500/s offered; SQLite held 120/s offered.

### Payloads of 4 KB

Do jobs carrying a 4 KB payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 35 ms | 0.903 / 0.0286 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 51 ms | 0.332 / 1.82 ms | held |
| SQLite | 320 | 60 s | 320 | 20 ms | 0.0267 / 0.0277 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 320/s offered.

### Payloads of 256 B, 4 KB and 64 KB mixed

Do jobs carrying payloads of three sizes in turn hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 2,500 | 60 s | 2,499 | 338 ms | 1.54 / 0.141 ms | held |
| SQL Server | 1,000 | 60 s | 1,000 | 45 ms | 1.68 / 0.946 ms | held |
| SQLite | 400 | 60 s | 400 | 28 ms | 0.0236 / 0.027 ms | held |

Result: PostgreSQL held 2,500/s offered; SQL Server held 1,000/s offered; SQLite held 400/s offered.

### Payloads of 64 KB

Do jobs carrying a 64 KB payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1,000 | 60 s | 1,000 | 684 ms | 7.92 / 0.153 ms | held |
| SQL Server | 500 | 60 s | 500 | 55 ms | 4.52 / 7.79 ms | held |
| SQLite | 120 | 60 s | 120 | 21 ms | 0.0278 / 0.0382 ms | held |

Result: PostgreSQL held 1,000/s offered; SQL Server held 500/s offered; SQLite held 120/s offered.

### A thousand lanes

Spread over a thousand ordered lanes, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 60 s | 4,001 | 32 ms | 0.0846 / 0.457 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 53 ms | 3.45 / 0.157 ms | held |
| SQLite | 120 | 60 s | 120 | 21 ms | 0.0266 / 0.0326 ms | held |

Result: PostgreSQL held 4,000/s offered; SQL Server held 2,500/s offered; SQLite held 120/s offered.

### Operator queries during processing

While the stream runs, do the operator list queries answer quickly, and does the stream keep its rate?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 30 ms | 0.0561 / 0.0212 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 46 ms | 0.222 / 0.449 ms | held |
| SQLite | 320 | 60 s | 320 | 20 ms | 0.0266 / 0.0279 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 320/s offered.

### Parked work alongside

With a large population of jobs parked on signals, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 46 ms | 0.175 / 2.1 ms | held |
| SQL Server | 1,500 | 60 s | 1,501 | 37 ms | 0.0424 / 0.0244 ms | held |
| SQLite | 400 | 60 s | 400 | 19 ms | 0.0264 / 0.0275 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 1,500/s offered; SQLite held 400/s offered.

### Future high-priority work alongside

With a large population of high-priority jobs due tomorrow, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,001 | 30 ms | 0.175 / 2.1 ms | held |
| SQL Server | 1,000 | 60 s | 1,000 | 37 ms | 0.0196 / 0.0193 ms | held |
| SQLite | 160 | 60 s | 160 | 20 ms | 0.027 / 0.0284 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 1,000/s offered; SQLite held 160/s offered.

### Ten children and a join

Do parents that fan out ten children and join them hold their offered rate with p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 60 s | 250 | 218 ms | 0.0482 / 0.301 ms | held |
| SQL Server | 200 | 60 s | 200 | 239 ms | 0.107 / 0.579 ms | held |
| SQLite | 24 | 60 s | 23.9 | 324 ms | 0.016 / 0.0199 ms | held |

Result: PostgreSQL held 250/s offered; SQL Server held 200/s offered; SQLite held 24/s offered.

### Ten children and a join, two workers

Do parents that fan out ten children and join them hold their offered rate with p99 under 10 s when two worker processes share the namespace?

Setup: workers: 2; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 60 s | 250 | 251 ms | 0.101 / 0.0241 ms | held |
| SQL Server | 200 | 60 s | 200 | 6.3 s | 0.144 / 0.599 ms | held; 1 deadlocks |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Result: PostgreSQL held 250/s offered; SQL Server held 200/s offered.

### Controlled I/O through an idempotent sink

Do jobs that each call an external idempotent sink for 5 ms hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 60 s | 250 | 38 ms | 0.125 / 0.0522 ms | held |
| SQL Server | 200 | 60 s | 200 | 54 ms | 0.0244 / 0.022 ms | held |
| SQLite | 80 | 60 s | 80 | 55 ms | 0.0275 / 0.0295 ms | held |

Result: PostgreSQL held 250/s offered; SQL Server held 200/s offered; SQLite held 80/s offered.

### Short and long work mixed

Do no-op, CPU, sink, timer and fan-out jobs mixed in turn hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 600 | 60 s | 600 | 1.0 s | 0.0393 / 0.0232 ms | held |
| SQL Server | 500 | 60 s | 500 | 1.1 s | 0.0825 / 0.392 ms | held |
| SQLite | 80 | 60 s | 80 | 1.1 s | 0.021 / 0.0235 ms | held |

Result: PostgreSQL held 600/s offered; SQL Server held 500/s offered; SQLite held 80/s offered.

### Throughput, one executor

Does a worker with a single executor keep up with a modest stream, so the result shows its serial cost?

Setup: workers: 1; namespaces: 1; executors per worker: 1; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 150 | 60 s | 150 | 30 ms | 0.0153 / 0.0185 ms | held |
| SQL Server | 150 | 60 s | 150 | 43 ms | 0.0162 / 0.0185 ms | held |
| SQLite | 100 | 60 s | 100 | 22 ms | 0.0245 / 0.0262 ms | held |

Result: PostgreSQL held 150/s offered; SQL Server held 150/s offered; SQLite held 100/s offered.

### One hot lane

How fast does one ordered lane hand its jobs over, each waiting for the previous completion to commit?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 60 | 60 s | 60 | 24 ms | 0.0215 / 0.023 ms | held |
| SQL Server | 100 | 60 s | 100 | 118 ms | 0.0159 / 0.0151 ms | held |
| SQLite | 80 | 60 s | 80 | 23 ms | 0.0247 / 0.0293 ms | held |

Result: PostgreSQL held 60/s offered; SQL Server held 100/s offered; SQLite held 80/s offered.

### One hot concurrency key

With every job sharing one concurrency key of limit one, does a stream of one a second keep a flat backlog with p99 under 30 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 30.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1 | 60 s | 1 | 42 ms | 0.679 / 3.03 ms | held |
| SQL Server | 1 | 60 s | 1 | 45 ms | 0.388 / 2.09 ms | held |
| SQLite | 4 | 60 s | 4 | 26 ms | 0.0514 / 0.0749 ms | held |

Result: PostgreSQL held 1/s offered; SQL Server held 1/s offered; SQLite held 4/s offered.

### Fifteen-minute endurance, every durable write

Does a fifteen-minute workload that makes every durable write a handler can make keep a flat backlog, a bounded p99 and storage within its limit?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 700 | 900 s | 626 | 1.0 s | 0.0232 / 0.085 ms | held |
| SQL Server | 350 | 900 s | 313 | 1.0 s | 0.0986 / 0.492 ms | held |
| SQLite | 56 | 900 s | 50.1 | 1.1 s | 0.0211 / 0.0228 ms | held |

Result: PostgreSQL held 700/s offered; SQL Server held 350/s offered; SQLite held 56/s offered.

Storage, read before the first arrival and at the drain's end. A trial that held its rate fails when the growth is over the limit or was not read.

| Database | Offered/s | Figure | Start | End | Growth | Limit | WAL bytes per job |
|---|---:|---|---:|---:|---:|---:|---:|
| PostgreSQL | 700 | dead rows | 2 | 90,936 | 1.72% of all rows | 10% of all rows | 8,134 |
| SQL Server | 350 | used log | 14.2 MB | 161.3 MB | 147.1 MB | 1,024.0 MB | - |
| SQLite | 56 | -wal file | 0.5 MB | 4.1 MB | 3.6 MB | 64.0 MB | - |

### Overload, then recovery

Offered more than it can run, does the backlog grow, and does it fall back once the offered rate drops?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 20,000 | 60 s | 20,001 | 57 ms | 0.45 / 0.116 ms | held |
| PostgreSQL | 40,000 | 60 s | 33,664 | 17.1 s | 3.45 / 4.61 ms | missed: backlog grew 4,357 jobs/s, 400 allowed |
| PostgreSQL | 100,993, then 3,366 | 60 s | 19,638 | 23.7 s | 1.68 / 0.043 ms | pass: the backlog grew, then fell back in 25.5 s |
| SQL Server | 10,000 | 60 s | 10,001 | 78 ms | 0.0326 / 0.0827 ms | held |
| SQL Server | 20,000 | 60 s | 19,495 | 1.6 s | 0.227 / 1.08 ms | missed: backlog grew 513 jobs/s, 200 allowed |
| SQL Server | 58,486, then 1,950 | 60 s | 11,372 | 20.5 s | 2.83 / 0.278 ms | pass: the backlog grew, then fell back in 22.8 s |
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
- Commit `a703753af70729fbddbfe9e890fe36fbd727cfed`, measurement version 4, written standard `d256e025db90`.
- Machine: Intel(R) Core(TM) i9-14900K, 24 cores, 32 logical processors, Microsoft Windows 10.0.26300, .NET 10.0.16.
- Docker VM: 32 CPUs, 46.9 GB; measured containers capped at PostgreSQL 32031 MB, SQL Server 32031 MB.
- PostgreSQL: peak 269 database connections.
- SQL Server: peak 464 database connections.
- SQLite: peak 0 database connections.
- Wall time: performance on PostgreSQL 1 h 31 min, correctness on PostgreSQL 7 min, chaos on PostgreSQL 17 min, performance on SQL Server 1 h 25 min, correctness on SQL Server 11 min, chaos on SQL Server 28 min, performance on SQLite 50 min, correctness on SQLite 6 min, chaos on SQLite 7 min; correctness runs on every database at once, chaos one server at a time with SQLite beside them.
- Evidence: 39.7 MB of a 50 MB budget.
- A rate holds when every scheduled arrival reached an outcome and none was refused, the backlog trend stayed within 1% of the rate, p99 stayed within the target, at most 0.1% of arrivals were picked up late by the harness, and every job reconciled. These are the rc.6 criteria.
- p99 runs from an arrival's scheduled instant to its job's durable completion, or to the enqueue call's answer in an enqueue-only scenario. A scenario that streams arrivals to one worker in one namespace runs that worker in the process that enqueues, as a single Acta host does: it shares that process's heap and thread pool and the enqueue calls' connection pool, and each enqueue wakes it at once. A worker process claims again while its claims return jobs; after an empty claim it waits up to its 1 s safety poll.

| Disk, by phase and drive | Windows counters |
|---|---|
| chaos \| 0 c: | write 0.26 ms mean, 1.14 ms p95, 952 writes/s, 49% idle, 1381 samples |
| chaos \| 1 d: | write 4.08 ms mean, 7.05 ms p95, 0 writes/s, 100% idle, 1381 samples |
| correctness \| 0 c: | write 0.26 ms mean, 1.50 ms p95, 412 writes/s, 88% idle, 347 samples |
| correctness \| 1 d: | write 4.78 ms mean, 6.89 ms p95, 0 writes/s, 100% idle, 347 samples |
| mssql \| 0 c: | write 0.83 ms mean, 2.11 ms p95, 2004 writes/s, 35% idle, 2546 samples |
| mssql \| 1 d: | write 4.63 ms mean, 7.67 ms p95, 0 writes/s, 100% idle, 2546 samples |
| pg \| 0 c: | write 1.42 ms mean, 3.25 ms p95, 1055 writes/s, 41% idle, 2719 samples |
| pg \| 1 d: | write 4.42 ms mean, 7.54 ms p95, 0 writes/s, 100% idle, 2719 samples |
| sqlite \| 0 c: | write 0.03 ms mean, 0.05 ms p95, 823 writes/s, 72% idle, 1517 samples |
| sqlite \| 1 d: | write 4.38 ms mean, 7.94 ms p95, 0 writes/s, 100% idle, 1517 samples |
