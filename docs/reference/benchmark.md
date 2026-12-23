# Acta Verify: PASS

The release suite on PostgreSQL, SQL Server, SQLite, commit `232a7cd53`, started 2026-12-23 15:57 UTC, 4 h 47 min, on Intel(R) Core(TM) i9-14900K.

| | PostgreSQL | SQL Server | SQLite |
|---|---|---|---|
| Correctness | pass | pass | pass |
| Crash-recovery chaos | pass, 1,000,000 jobs, 84 busy kills reclaimed | pass, 1,000,000 jobs, 80 busy kills reclaimed | pass, 10,000 jobs, 40 busy kills reclaimed |
| Ledger checks | pass, 139 trials checked | pass, 141 trials checked | pass, 110 trials checked |
| Drain | 119,072 jobs/s | 77,629 jobs/s | 7,003 jobs/s |
| Throughput | 34,600 jobs/s | 18,200 jobs/s | 562 jobs/s |
| Throughput, one worker | 25,400 jobs/s | 18,700 jobs/s | not written |
| Throughput, eight workers over four namespaces | 38,100 jobs/s | 14,994 jobs/s | not written |

> **34,600 fully executed, durably completed jobs per second** on PostgreSQL: 4 workers polling for work, one job per enqueue call, up to 512 calls in flight, held 120 s at 34,600/s offered, p99 1.8 s, Intel(R) Core(TM) i9-14900K.

> **18,200 fully executed, durably completed jobs per second** on SQL Server: 4 workers polling for work, one job per enqueue call, up to 256 calls in flight, held 120 s at 18,200/s offered, p99 714 ms, Intel(R) Core(TM) i9-14900K.

> **562 fully executed, durably completed jobs per second** on SQLite: 1 worker, woken in process, one job per enqueue call, up to 8 calls in flight, held 120 s at 562/s offered, p99 122 ms, Intel(R) Core(TM) i9-14900K.

> **25,400 fully executed, durably completed jobs per second** on PostgreSQL: 1 worker, woken in process, one job per enqueue call, up to 256 calls in flight, held 120 s at 25,400/s offered, p99 1.1 s, Intel(R) Core(TM) i9-14900K.

> **18,700 fully executed, durably completed jobs per second** on SQL Server: 1 worker, woken in process, one job per enqueue call, up to 256 calls in flight, held 120 s at 18,700/s offered, p99 1.6 s, Intel(R) Core(TM) i9-14900K.

> **38,100 fully executed, durably completed jobs per second** on PostgreSQL: 8 workers polling for work, one job per enqueue call, up to 512 calls in flight, held 120 s at 38,100/s offered, p99 1.9 s, Intel(R) Core(TM) i9-14900K.

> **14,994 fully executed, durably completed jobs per second** on SQL Server: 8 workers polling for work, one job per enqueue call, up to 256 calls in flight, held 120 s at 15,000/s offered, p99 967 ms, Intel(R) Core(TM) i9-14900K.

## Performance

Speed is a number of the machine the run names and decides no verdict. Every job of every trial below was still reconciled, one by one, whether its rate held or not.

### Drain by namespaces and workers

The steady rate of every drain below, by the topology it ran on.

| PostgreSQL | 1 worker | 2 workers | 4 workers | 8 workers |
|---|---:|---:|---:|---:|
| 1 namespace | 77,631 jobs/s | 94,386 jobs/s | 76,305 jobs/s | 83,140 jobs/s |
| 2 namespaces |  | 108,813 jobs/s | 92,151 jobs/s | 119,072 jobs/s |
| 4 namespaces |  |  | 137,082 jobs/s | 128,318 jobs/s |

| SQL Server | 1 worker | 2 workers | 4 workers | 8 workers |
|---|---:|---:|---:|---:|
| 1 namespace | 27,187 jobs/s | 42,430 jobs/s | 64,769 jobs/s | 62,900 jobs/s |
| 2 namespaces |  | 52,124 jobs/s | 81,336 jobs/s | 77,629 jobs/s |
| 4 namespaces |  |  | 83,715 jobs/s | 111,410 jobs/s |

### Drain

How fast do eight workers over two namespaces run and durably complete a backlog enqueued before they start?

Setup: workers: 8 on PostgreSQL, 8 on SQL Server, 1 on SQLite; namespaces: 2 on PostgreSQL, 2 on SQL Server, 1 on SQLite; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 119,072 jobs/s | 10.8 s | 1.25 / 6.45 ms | held |
| SQL Server | 1,000,000 | 77,629 jobs/s | 14.6 s | 0.431 / 6.15 ms | held |
| SQLite | 100,000 | 7,003 jobs/s | 14.6 s | 0.041 / 0.0624 ms | held |

### Sustained throughput

How many jobs per second, one per enqueue call, does Acta enqueue, run and durably complete with a flat backlog and p99 under 2 s?

Setup: workers: 4 on PostgreSQL, 4 on SQL Server, 1 on SQLite; namespaces: 2 on PostgreSQL, 2 on SQL Server, 1 on SQLite; executors per worker: the product default; enqueue calls in flight: 512 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling on PostgreSQL, by polling on SQL Server, in process on SQLite; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 40,000 | 60 s | 32,310 | 17.1 s | 0.116 / 0.265 ms | missed: backlog grew 10,151 jobs/s, 400 allowed |
| PostgreSQL | 28,600 | 60 s | 28,287 | 1.2 s | 0.126 / 0.144 ms | held |
| PostgreSQL | 33,000 | 60 s | 33,492 | 1.3 s | 0.664 / 0.152 ms | held |
| PostgreSQL | 36,300 | 60 s | 36,293 | 1.5 s | 0.157 / 0.144 ms | held |
| PostgreSQL | 38,100 | 60 s | 38,059 | 1.4 s | 0.404 / 2.35 ms | held |
| PostgreSQL | 38,100 | 120 s | 38,330 | 4.2 s | 0.429 / 1.76 ms | missed: p99 4.2 s against a 2.0 s target |
| PostgreSQL | 34,600 | 120 s | 34,610 | 1.8 s | 1.02 / 1.72 ms | held |
| SQL Server | 15,000 | 60 s | 14,841 | 1.1 s | 1.81 / 7.98 ms | held |
| SQL Server | 17,300 | 60 s | 17,248 | 1.1 s | 0.108 / 0.538 ms | held |
| SQL Server | 23,100 | 60 s | 19,310 | 14.6 s | 0.963 / 1.86 ms | missed: backlog grew 4,636 jobs/s, 231 allowed |
| SQL Server | 20,000 | 60 s | 18,849 | 5.9 s | 1.75 / 1.6 ms | missed: backlog grew 1,326 jobs/s, 200 allowed |
| SQL Server | 18,200 | 60 s | 18,275 | 177 ms | 0.286 / 1.2 ms | held |
| SQL Server | 19,100 | 60 s | 18,614 | 2.8 s | 0.77 / 1.59 ms | missed: backlog grew 1,026 jobs/s, 191 allowed |
| SQL Server | 18,200 | 120 s | 18,219 | 714 ms | 0.98 / 1.86 ms | held |
| SQLite | 750 | 60 s | 604 | 15.8 s | 0.0307 / 0.0322 ms | missed: backlog grew 153 jobs/s, 7.5 allowed |
| SQLite | 536 | 60 s | 536 | 52 ms | 0.0316 / 0.0324 ms | held |
| SQLite | 619 | 60 s | 596 | 2.8 s | 0.0297 / 0.0331 ms | missed: backlog grew 21 jobs/s, 6.19 allowed |
| SQLite | 562 | 60 s | 562 | 86 ms | 0.0312 / 0.0319 ms | held |
| SQLite | 590 | 60 s | 582 | 1.1 s | 0.0306 / 0.032 ms | missed: backlog grew 9.11 jobs/s, 5.9 allowed |
| SQLite | 562 | 120 s | 562 | 122 ms | 0.0312 / 0.0322 ms | held |

Result: PostgreSQL 34,600 jobs/s; SQL Server 18,200 jobs/s; SQLite 562 jobs/s.

### Sustained throughput, one worker

How many jobs per second does one worker of default executors, in the process that enqueues, run and durably complete, one job per enqueue call, with a flat backlog and p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 20,000 | 60 s | 19,996 | 901 ms | 0.456 / 7.94 ms | held |
| PostgreSQL | 23,100 | 60 s | 23,060 | 1.3 s | 1.33 / 11.3 ms | held |
| PostgreSQL | 30,800 | 60 s | 30,298 | 2.5 s | 0.642 / 0.101 ms | missed: backlog grew 951 jobs/s, 308 allowed |
| PostgreSQL | 26,700 | 60 s | 26,919 | 1.5 s | 1.55 / 0.37 ms | held |
| PostgreSQL | 28,000 | 60 s | 28,717 | 1.8 s | 1.05 / 0.142 ms | held |
| PostgreSQL | 29,400 | 60 s | 27,815 | 3.5 s | 4.03 / 35.2 ms | missed: backlog grew 1,465 jobs/s, 294 allowed |
| PostgreSQL | 28,000 | 120 s | 27,395 | 4.8 s | 2.02 / 3.66 ms | missed: backlog grew 745 jobs/s, 280 allowed |
| PostgreSQL | 25,400 | 120 s | 25,711 | 1.1 s | 0.365 / 0.651 ms | held |
| SQL Server | 10,000 | 60 s | 9,999 | 81 ms | 0.0391 / 0.0914 ms | held |
| SQL Server | 11,500 | 60 s | 11,504 | 305 ms | 2.33 / 5.92 ms | held |
| SQL Server | 15,400 | 60 s | 15,640 | 648 ms | 1.23 / 5.79 ms | held |
| SQL Server | 27,400 | 60 s | 20,233 | 26.6 s | 1.04 / 2.11 ms | missed: backlog grew 7,490 jobs/s, 274 allowed |
| SQL Server | 20,500 | 60 s | 20,636 | 2.1 s | 2 / 8.55 ms | missed: p99 2.1 s against a 2.0 s target |
| SQL Server | 17,800 | 60 s | 18,336 | 1.4 s | 1.68 / 11.7 ms | held |
| SQL Server | 18,700 | 60 s | 19,350 | 1.7 s | 1.21 / 2.43 ms | held |
| SQL Server | 19,600 | 60 s | 20,337 | 2.0 s | 2.16 / 2.63 ms | missed: p99 2.0 s against a 2.0 s target |
| SQL Server | 18,700 | 120 s | 18,813 | 1.6 s | 1.87 / 5.44 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Result: PostgreSQL 25,400 jobs/s; SQL Server 18,700 jobs/s.

### Sustained throughput, eight workers over four namespaces

How many jobs per second, one per enqueue call, do eight workers over four namespaces run and durably complete with a flat backlog and p99 under 2 s?

Setup: workers: 8; namespaces: 4; executors per worker: the product default; enqueue calls in flight: 512 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 40,000 | 60 s | 38,554 | 3.9 s | 4.9 / 67.9 ms | missed: backlog grew 1,268 jobs/s, 400 allowed |
| PostgreSQL | 34,600 | 60 s | 34,560 | 1.0 s | 1.86 / 12.6 ms | held |
| PostgreSQL | 36,300 | 60 s | 36,420 | 1.3 s | 6.79 / 89.8 ms | held |
| PostgreSQL | 38,100 | 60 s | 38,261 | 1.1 s | 6.61 / 23.6 ms | held |
| PostgreSQL | 38,100 | 120 s | 38,345 | 1.9 s | 6.71 / 10.3 ms | held |
| SQL Server | 15,000 | 60 s | 15,075 | 977 ms | 2.01 / 2.34 ms | held |
| SQL Server | 17,300 | 60 s | 16,615 | 3.1 s | 0.773 / 2.35 ms | missed: backlog grew 693 jobs/s, 173 allowed |
| SQL Server | 15,700 | 60 s | 15,577 | 1.3 s | 0.498 / 1.84 ms | held |
| SQL Server | 16,500 | 60 s | 16,457 | 962 ms | 0.69 / 2.43 ms | held |
| SQL Server | 16,500 | 120 s | 16,055 | 3.1 s | 0.908 / 2.55 ms | missed: p99 3.1 s against a 2.0 s target |
| SQL Server | 15,000 | 120 s | 14,994 | 967 ms | 0.728 / 2.06 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Result: PostgreSQL 38,100 jobs/s; SQL Server 14,994 jobs/s.

### Enqueue, one job per call

How fast are single-job enqueue calls acknowledged, each in its own transaction, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 10,000 | 60 s | 0 | 22 ms | 0.111 / 0.535 ms | held |
| SQL Server | 5,000 | 60 s | 0 | 39 ms | 0.989 / 0.0717 ms | held |
| SQLite | 200 | 60 s | 0 | 23 ms | 0.0513 / 0.0565 ms | held |

Result: PostgreSQL held 10,000/s offered; SQL Server held 5,000/s offered; SQLite held 200/s offered.

### Enqueue in batches of 100

How fast are batches of 100 jobs acknowledged, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 100; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 10,000 | 60 s | 0 | 26 ms | 1.74 / 0.0492 ms | held |
| SQL Server | 5,000 | 60 s | 0 | 37 ms | 0.926 / 0.0554 ms | held |
| SQLite | 5,000 | 60 s | 0 | 26 ms | 0.0352 / 0.0471 ms | held |

Result: PostgreSQL held 10,000/s offered; SQL Server held 5,000/s offered; SQLite held 5,000/s offered.

### Enqueue in batches of 1,000

How fast are batches of 1,000 jobs acknowledged, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1,000; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 20,000 | 60 s | 0 | 78 ms | 1.33 / 1.09 ms | held |
| SQL Server | 10,000 | 60 s | 0 | 156 ms | 0.743 / 0.0797 ms | held |
| SQLite | 10,000 | 60 s | 0 | 52 ms | 0.0457 / 0.127 ms | held |

Result: PostgreSQL held 20,000/s offered; SQL Server held 10,000/s offered; SQLite held 10,000/s offered.

### Drain, one worker

How fast does one worker run and durably complete a backlog enqueued before it starts?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 77,631 jobs/s | 16.2 s | 0.436 / 1.94 ms | held |
| SQL Server | 1,000,000 | 27,187 jobs/s | 39.3 s | 2.8 / 4.48 ms | held |
| SQLite | 50,000 | 8,570 jobs/s | 5.45 s | 0.0438 / 0.122 ms | held |

### Drain, two workers on one namespace

How fast do two workers on one namespace drain a backlog enqueued before they start?

Setup: workers: 2; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 94,386 jobs/s | 13.6 s | 8.66 / 53.7 ms | held |
| SQL Server | 1,000,000 | 42,430 jobs/s | 25.1 s | 3.02 / 33.3 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, four workers on one namespace

How fast do four workers on one namespace drain a backlog enqueued before they start?

Setup: workers: 4; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 76,305 jobs/s | 15.2 s | 0.882 / 4.65 ms | held |
| SQL Server | 1,000,000 | 64,769 jobs/s | 17.2 s | 5.25 / 47.1 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, eight workers on one namespace

How fast do eight workers on one namespace drain a backlog enqueued before they start?

Setup: workers: 8; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 83,140 jobs/s | 15.4 s | 10.6 / 55.3 ms | held |
| SQL Server | 1,000,000 | 62,900 jobs/s | 17.1 s | 5.53 / 61.8 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, two workers

How fast do two workers over two namespaces drain a backlog enqueued before they start?

Setup: workers: 2; namespaces: 2; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 108,813 jobs/s | 11.4 s | 0.367 / 1.36 ms | held |
| SQL Server | 1,000,000 | 52,124 jobs/s | 20.8 s | 4.46 / 51.1 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, four workers

How fast do four workers over two namespaces drain a backlog enqueued before they start?

Setup: workers: 4; namespaces: 2; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 92,151 jobs/s | 13.2 s | 15.1 / 56.5 ms | held |
| SQL Server | 1,000,000 | 81,336 jobs/s | 14.1 s | 6.13 / 78.6 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, four workers over four namespaces

How fast do four workers over four namespaces drain a backlog enqueued before they start?

Setup: workers: 4; namespaces: 4; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 137,082 jobs/s | 8.42 s | 0.0938 / 0.236 ms | held |
| SQL Server | 1,000,000 | 83,715 jobs/s | 13.6 s | 6.01 / 63.3 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, eight workers over four namespaces

How fast do eight workers over four namespaces drain a backlog enqueued before they start?

Setup: workers: 8; namespaces: 4; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 128,318 jobs/s | 9.08 s | 32.4 / 96.9 ms | held |
| SQL Server | 1,000,000 | 111,410 jobs/s | 10.2 s | 6.33 / 64.2 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Throughput, 32 executors

Does one worker with 32 executors hold the stream its default configuration holds?

Setup: workers: 1; namespaces: 1; executors per worker: 32; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 30 ms | 0.0771 / 0.0291 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 47 ms | 1.59 / 0.211 ms | held |
| SQLite | 160 | 60 s | 160 | 44 ms | 0.0326 / 0.037 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 160/s offered.

### Three persisted steps

Do jobs that commit three checkpoints each hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1,000 | 60 s | 1,000 | 42 ms | 0.0373 / 0.156 ms | held |
| SQL Server | 1,000 | 60 s | 1,000 | 60 ms | 0.077 / 0.419 ms | held |
| SQLite | 40 | 60 s | 40 | 30 ms | 0.036 / 0.038 ms | held |

Result: PostgreSQL held 1,000/s offered; SQL Server held 1,000/s offered; SQLite held 40/s offered.

### Ten persisted steps

How many jobs per second that each commit ten durable steps does Acta run and durably complete with a flat backlog and p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 500 | 60 s | 500 | 68 ms | 0.0339 / 0.0287 ms | held |
| SQL Server | 500 | 60 s | 500 | 77 ms | 0.0333 / 0.0832 ms | held |
| SQLite | 4 | 60 s | 4 | 30 ms | 0.056 / 0.226 ms | held |

Result: PostgreSQL held 500/s offered; SQL Server held 500/s offered; SQLite held 4/s offered.

### A hundred persisted steps

How many jobs per second that each commit a hundred durable steps does Acta run and durably complete with a flat backlog and p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 50 | 60 s | 50 | 431 ms | 0.0293 / 0.0264 ms | held |
| SQL Server | 50 | 60 s | 50 | 424 ms | 0.0254 / 0.0385 ms | held |
| SQLite | 1 | 60 s | 1 | 79 ms | 0.11 / 0.315 ms | held |

Result: PostgreSQL held 50/s offered; SQL Server held 50/s offered; SQLite held 1/s offered.

### Transient failure and retry

With one job in four failing twice before it succeeds, does the stream hold its rate with p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 2.1 s | 0.675 / 7.25 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 2.1 s | 0.0566 / 0.176 ms | held |
| SQLite | 400 | 60 s | 400 | 2.1 s | 0.0289 / 0.0322 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 400/s offered.

### Fixed CPU work

Do jobs that each hash for a fixed number of rounds hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 60 s | 4,000 | 39 ms | 0.0852 / 0.0322 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 54 ms | 0.089 / 0.317 ms | held |
| SQLite | 400 | 60 s | 400 | 28 ms | 0.0284 / 0.0288 ms | held |

Result: PostgreSQL held 4,000/s offered; SQL Server held 2,500/s offered; SQLite held 400/s offered.

### Payloads of 256 B

Do jobs carrying a 256-byte payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 60 s | 4,001 | 29 ms | 0.0898 / 0.871 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 51 ms | 0.033 / 0.0497 ms | held |
| SQLite | 120 | 60 s | 120 | 28 ms | 0.0324 / 0.0349 ms | held |

Result: PostgreSQL held 4,000/s offered; SQL Server held 2,500/s offered; SQLite held 120/s offered.

### Payloads of 4 KB

Do jobs carrying a 4 KB payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 35 ms | 0.287 / 0.0382 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 43 ms | 0.185 / 1.17 ms | held |
| SQLite | 320 | 60 s | 320 | 29 ms | 0.0315 / 0.0325 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 320/s offered.

### Payloads of 256 B, 4 KB and 64 KB mixed

Do jobs carrying payloads of three sizes in turn hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 2,500 | 60 s | 2,499 | 60 ms | 1 / 0.274 ms | held |
| SQL Server | 1,000 | 60 s | 1,000 | 45 ms | 0.208 / 0.869 ms | held |
| SQLite | 400 | 60 s | 400 | 26 ms | 0.0299 / 0.0368 ms | held |

Result: PostgreSQL held 2,500/s offered; SQL Server held 1,000/s offered; SQLite held 400/s offered.

### Payloads of 64 KB

Do jobs carrying a 64 KB payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1,000 | 60 s | 999 | 1.1 s | 15.2 / 22.1 ms | held |
| SQL Server | 500 | 60 s | 500 | 55 ms | 6.14 / 8.47 ms | held |
| SQLite | 120 | 60 s | 120 | 101 ms | 0.0351 / 0.0382 ms | held |

Result: PostgreSQL held 1,000/s offered; SQL Server held 500/s offered; SQLite held 120/s offered.

### A thousand lanes

Spread over a thousand ordered lanes, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 60 s | 4,000 | 31 ms | 0.0361 / 0.0331 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 57 ms | 4.73 / 0.124 ms | held |
| SQLite | 120 | 60 s | 120 | 36 ms | 0.0328 / 0.0344 ms | held |

Result: PostgreSQL held 4,000/s offered; SQL Server held 2,500/s offered; SQLite held 120/s offered.

### Operator queries during processing

While the stream runs, do the operator list queries answer quickly, and does the stream keep its rate?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 32 ms | 0.292 / 0.0295 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 47 ms | 0.257 / 0.179 ms | held |
| SQLite | 320 | 60 s | 320 | 36 ms | 0.0324 / 0.0338 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 320/s offered.

### Parked work alongside

With a large population of jobs parked on signals, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 39 ms | 0.0682 / 0.449 ms | held |
| SQL Server | 1,500 | 60 s | 1,500 | 39 ms | 0.0573 / 0.165 ms | held |
| SQLite | 400 | 60 s | 400 | 29 ms | 0.0329 / 0.0337 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 1,500/s offered; SQLite held 400/s offered.

### Future high-priority work alongside

With a large population of high-priority jobs due tomorrow, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 30 ms | 0.211 / 1.22 ms | held |
| SQL Server | 1,000 | 60 s | 1,000 | 40 ms | 0.984 / 0.369 ms | held |
| SQLite | 160 | 60 s | 160 | 23 ms | 0.0326 / 0.0338 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 1,000/s offered; SQLite held 160/s offered.

### Ten children and a join

Do parents that fan out ten children and join them hold their offered rate with p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 60 s | 250 | 209 ms | 0.161 / 2.13 ms | held |
| SQL Server | 200 | 60 s | 200 | 271 ms | 0.275 / 1.09 ms | held |
| SQLite | 24 | 60 s | 23.9 | 434 ms | 0.0238 / 0.0283 ms | held |

Result: PostgreSQL held 250/s offered; SQL Server held 200/s offered; SQLite held 24/s offered.

### Ten children and a join, two workers

Do parents that fan out ten children and join them hold their offered rate with p99 under 10 s when two worker processes share the namespace?

Setup: workers: 2; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 60 s | 250 | 246 ms | 0.0989 / 0.0347 ms | held |
| SQL Server | 200 | 60 s | 200 | 266 ms | 0.166 / 0.528 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Result: PostgreSQL held 250/s offered; SQL Server held 200/s offered.

### Controlled I/O through an idempotent sink

Do jobs that each call an external idempotent sink for 5 ms hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 60 s | 250 | 38 ms | 0.0316 / 0.031 ms | held |
| SQL Server | 200 | 60 s | 200 | 59 ms | 0.0401 / 0.0748 ms | held |
| SQLite | 80 | 60 s | 80 | 60 ms | 0.034 / 0.0361 ms | held |

Result: PostgreSQL held 250/s offered; SQL Server held 200/s offered; SQLite held 80/s offered.

### Short and long work mixed

Do no-op, CPU, sink, timer and fan-out jobs mixed in turn hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 600 | 60 s | 600 | 1.0 s | 0.0905 / 0.0303 ms | held |
| SQL Server | 500 | 60 s | 500 | 1.1 s | 0.111 / 0.418 ms | held |
| SQLite | 80 | 60 s | 80 | 1.1 s | 0.0248 / 0.0294 ms | held |

Result: PostgreSQL held 600/s offered; SQL Server held 500/s offered; SQLite held 80/s offered.

### Throughput, one executor

Does a worker with a single executor keep up with a modest stream, so the result shows its serial cost?

Setup: workers: 1; namespaces: 1; executors per worker: 1; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 150 | 60 s | 150 | 28 ms | 0.0237 / 0.0308 ms | held |
| SQL Server | 150 | 60 s | 150 | 36 ms | 0.0228 / 0.0233 ms | held |
| SQLite | 100 | 60 s | 100 | 29 ms | 0.0314 / 0.0356 ms | held |

Result: PostgreSQL held 150/s offered; SQL Server held 150/s offered; SQLite held 100/s offered.

### One hot lane

How fast does one ordered lane hand its jobs over, each waiting for the previous completion to commit?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 60 | 60 s | 60 | 24 ms | 0.0275 / 0.0287 ms | held |
| SQL Server | 100 | 60 s | 100 | 139 ms | 0.0238 / 0.0255 ms | held |
| SQLite | 80 | 60 s | 80 | 31 ms | 0.0325 / 0.0353 ms | held |

Result: PostgreSQL held 60/s offered; SQL Server held 100/s offered; SQLite held 80/s offered.

### One hot concurrency key

With every job sharing one concurrency key of limit one, does a stream of one a second keep a flat backlog with p99 under 30 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 30.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1 | 60 s | 1 | 42 ms | 0.338 / 1.12 ms | held |
| SQL Server | 1 | 60 s | 1 | 62 ms | 0.204 / 2.61 ms | held |
| SQLite | 4 | 60 s | 4 | 33 ms | 0.0583 / 0.0622 ms | held |

Result: PostgreSQL held 1/s offered; SQL Server held 1/s offered; SQLite held 4/s offered.

### Fifteen-minute endurance, every durable write

Does a fifteen-minute workload that makes every durable write a handler can make keep a flat backlog, a bounded p99, and bounded database bloat and WAL/log growth?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 700 | 900 s | 626 | 1.0 s | 0.0384 / 0.129 ms | held |
| SQL Server | 350 | 900 s | 313 | 1.0 s | 0.13 / 0.552 ms | held |
| SQLite | 56 | 900 s | 50.1 | 1.1 s | 0.028 / 0.0298 ms | held |

Result: PostgreSQL held 700/s offered; SQL Server held 350/s offered; SQLite held 56/s offered.

### Overload, then recovery

Offered more than it can run, does the backlog grow, and does it fall back once the offered rate drops?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 20,000 | 60 s | 19,995 | 817 ms | 1.34 / 0.239 ms | held |
| PostgreSQL | 40,000 | 60 s | 31,577 | 33.0 s | 1.76 / 1.53 ms | missed: backlog grew 6,842 jobs/s, 400 allowed |
| PostgreSQL | 94,732, then 3,158 | 60 s | 18,420 | 21.3 s | 1.11 / 0.058 ms | pass: the backlog grew, then fell back in 23.8 s |
| SQL Server | 10,000 | 60 s | 10,000 | 111 ms | 0.0597 / 0.236 ms | held |
| SQL Server | 20,000 | 60 s | 20,423 | 2.0 s | 1.42 / 2.64 ms | missed: p99 2.0 s against a 2.0 s target |
| SQL Server | 61,269, then 2,042 | 60 s | 11,913 | 15.5 s | 6.09 / 0.191 ms | pass: the backlog grew, then fell back in 16.8 s |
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
- Commit `232a7cd53da40719be2d0f581ee02723ab48052b`, measurement version 4, written standard `1ca4719f78ce`.
- Machine: Intel(R) Core(TM) i9-14900K, 24 cores, 32 logical processors, Microsoft Windows 10.0.26300, .NET 10.0.16.
- Docker VM: 32 CPUs, 46.9 GB; measured containers capped at PostgreSQL 32031 MB, SQL Server 32031 MB.
- PostgreSQL: peak 263 database connections.
- SQL Server: peak 332 database connections.
- SQLite: peak 0 database connections.
- Wall time: performance on PostgreSQL 1 h 29 min, correctness on PostgreSQL 7 min, chaos on PostgreSQL 17 min, performance on SQL Server 1 h 28 min, correctness on SQL Server 12 min, chaos on SQL Server 28 min, performance on SQLite 50 min, correctness on SQLite 7 min, chaos on SQLite 7 min; correctness runs on every database at once, chaos one server at a time with SQLite beside them.
- Evidence: 39.9 MB of a 50 MB budget.
- A rate holds when every scheduled arrival reached an outcome and none was refused, the backlog trend stayed within 1% of the rate, p99 stayed within the target, at most 0.1% of arrivals were picked up late by the harness, and every job reconciled. These are the rc.6 criteria.
- p99 runs from an arrival's scheduled instant to its job's durable completion, or to the enqueue call's answer in an enqueue-only scenario. A scenario that streams arrivals to one worker in one namespace runs that worker in the process that enqueues, as a single Acta host does: it shares that process's heap and thread pool and the enqueue calls' connection pool, and each enqueue wakes it at once. A worker process claims again while its claims return jobs; after an empty claim it waits up to its 1 s safety poll.

| Disk, by phase and drive | Windows counters |
|---|---|
| chaos \| 0 c: | write 3.32 ms mean, 8.24 ms p95, 7 writes/s, 99% idle, 1378 samples |
| chaos \| 1 d: | write 0.16 ms mean, 0.52 ms p95, 1007 writes/s, 47% idle, 1378 samples |
| correctness \| 0 c: | write 3.68 ms mean, 8.30 ms p95, 12 writes/s, 99% idle, 364 samples |
| correctness \| 1 d: | write 0.26 ms mean, 1.16 ms p95, 426 writes/s, 91% idle, 364 samples |
| mssql \| 0 c: | write 3.11 ms mean, 8.01 ms p95, 22 writes/s, 99% idle, 2644 samples |
| mssql \| 1 d: | write 1.06 ms mean, 2.43 ms p95, 2044 writes/s, 34% idle, 2644 samples |
| pg \| 0 c: | write 3.26 ms mean, 8.11 ms p95, 15 writes/s, 99% idle, 2674 samples |
| pg \| 1 d: | write 1.68 ms mean, 2.42 ms p95, 1125 writes/s, 41% idle, 2674 samples |
| sqlite \| 0 c: | write 3.19 ms mean, 8.19 ms p95, 7 writes/s, 99% idle, 1513 samples |
| sqlite \| 1 d: | write 0.04 ms mean, 0.06 ms p95, 944 writes/s, 64% idle, 1513 samples |
