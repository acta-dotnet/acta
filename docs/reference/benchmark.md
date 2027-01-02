# Acta Verify: PASS

The release suite on PostgreSQL, SQL Server, SQLite, commit `27677f243`, started 2027-01-02 08:43 UTC, 4 h 56 min, on Intel(R) Core(TM) i9-14900K.

| | PostgreSQL | SQL Server | SQLite |
|---|---|---|---|
| Correctness | pass | pass | pass |
| Crash-recovery chaos | pass, 1,000,000 jobs, 84 busy kills reclaimed | pass, 1,000,000 jobs, 81 busy kills reclaimed | pass, 10,000 jobs, 34 busy kills reclaimed |
| Ledger checks | pass, 137 trials checked | pass, 146 trials checked | pass, 111 trials checked |
| Drain | 87,964 jobs/s | 78,030 jobs/s | 10,453 jobs/s |
| Throughput | 37,975 jobs/s | 18,200 jobs/s | 464 jobs/s |
| Throughput, one worker | 26,437 jobs/s | 17,797 jobs/s | not written |
| Throughput, eight workers over four namespaces | 38,100 jobs/s | 16,302 jobs/s | not written |

> **37,975 fully executed, durably completed jobs per second** on PostgreSQL: 4 workers polling for work, one job per enqueue call, up to 512 calls in flight, held 120 s at 38,100/s offered, p99 921 ms, Intel(R) Core(TM) i9-14900K.

> **18,200 fully executed, durably completed jobs per second** on SQL Server: 4 workers polling for work, one job per enqueue call, up to 256 calls in flight, held 120 s at 18,200/s offered, p99 1.1 s, Intel(R) Core(TM) i9-14900K.

> **464 fully executed, durably completed jobs per second** on SQLite: 1 worker, woken in process, one job per enqueue call, up to 8 calls in flight, held 120 s at 464/s offered, p99 40 ms, Intel(R) Core(TM) i9-14900K.

> **26,437 fully executed, durably completed jobs per second** on PostgreSQL: 1 worker, woken in process, one job per enqueue call, up to 256 calls in flight, held 120 s at 26,700/s offered, p99 1.6 s, Intel(R) Core(TM) i9-14900K.

> **17,797 fully executed, durably completed jobs per second** on SQL Server: 1 worker, woken in process, one job per enqueue call, up to 256 calls in flight, held 120 s at 17,800/s offered, p99 117 ms, Intel(R) Core(TM) i9-14900K.

> **38,100 fully executed, durably completed jobs per second** on PostgreSQL: 8 workers polling for work, one job per enqueue call, up to 512 calls in flight, held 120 s at 38,100/s offered, p99 1.2 s, Intel(R) Core(TM) i9-14900K.

> **16,302 fully executed, durably completed jobs per second** on SQL Server: 8 workers polling for work, one job per enqueue call, up to 256 calls in flight, held 120 s at 16,500/s offered, p99 1.8 s, Intel(R) Core(TM) i9-14900K.

## Performance

Speed is a number of the machine the run names and decides no verdict. Every job of every trial below was still reconciled, one by one, whether its rate held or not.

### Drain by namespaces and workers

The steady rate of every drain below, by the topology it ran on.

| PostgreSQL | 1 worker | 2 workers | 4 workers | 8 workers |
|---|---:|---:|---:|---:|
| 1 namespace | 46,846 jobs/s | 59,073 jobs/s | 59,830 jobs/s | 85,211 jobs/s |
| 2 namespaces |  | 100,796 jobs/s | 91,188 jobs/s | 87,964 jobs/s |
| 4 namespaces |  |  | 119,267 jobs/s | 135,578 jobs/s |

| SQL Server | 1 worker | 2 workers | 4 workers | 8 workers |
|---|---:|---:|---:|---:|
| 1 namespace | 36,203 jobs/s | 41,200 jobs/s | 63,773 jobs/s | 68,273 jobs/s |
| 2 namespaces |  | 47,944 jobs/s | 75,764 jobs/s | 78,030 jobs/s |
| 4 namespaces |  |  | 82,973 jobs/s | 114,642 jobs/s |

### Drain

How fast do eight workers over two namespaces run and durably complete a backlog enqueued before they start?

Setup: workers: 8 on PostgreSQL, 8 on SQL Server, 1 on SQLite; namespaces: 2 on PostgreSQL, 2 on SQL Server, 1 on SQLite; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 87,964 jobs/s | 12.6 s | 0.692 / 2.42 ms | held |
| SQL Server | 1,000,000 | 78,030 jobs/s | 13.6 s | 2.22 / 26.4 ms | held |
| SQLite | 100,000 | 10,453 jobs/s | 9.63 s | 0.0305 / 0.0547 ms | held |

### Sustained throughput

How many jobs per second, one per enqueue call, does Acta enqueue, run and durably complete with a flat backlog and p99 under 2 s?

Setup: workers: 4 on PostgreSQL, 4 on SQL Server, 1 on SQLite; namespaces: 2 on PostgreSQL, 2 on SQL Server, 1 on SQLite; executors per worker: the product default; enqueue calls in flight: 512 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling on PostgreSQL, by polling on SQL Server, in process on SQLite; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 40,000 | 60 s | 35,503 | 9.3 s | 0.306 / 0.538 ms | missed: backlog grew 5,116 jobs/s, 400 allowed |
| PostgreSQL | 31,500 | 60 s | 31,623 | 877 ms | 0.418 / 0.129 ms | held |
| PostgreSQL | 34,600 | 60 s | 34,614 | 951 ms | 1.59 / 10.9 ms | held |
| PostgreSQL | 36,300 | 60 s | 35,859 | 896 ms | 1.33 / 2.38 ms | held |
| PostgreSQL | 38,100 | 60 s | 38,291 | 868 ms | 2.26 / 6.89 ms | held |
| PostgreSQL | 38,100 | 120 s | 37,975 | 921 ms | 1.65 / 10.3 ms | held |
| SQL Server | 15,000 | 60 s | 14,680 | 1.0 s | 1.33 / 14.5 ms | held |
| SQL Server | 17,300 | 60 s | 17,301 | 665 ms | 0.402 / 1.15 ms | held |
| SQL Server | 23,100 | 60 s | 21,704 | 6.4 s | 0.401 / 0.935 ms | missed: backlog grew 791 jobs/s, 231 allowed |
| SQL Server | 20,000 | 60 s | 19,017 | 3.8 s | 0.733 / 1.09 ms | missed: backlog grew 1,005 jobs/s, 200 allowed |
| SQL Server | 18,200 | 60 s | 18,235 | 539 ms | 0.715 / 1.32 ms | held |
| SQL Server | 19,100 | 60 s | 18,866 | 1.0 s | 0.344 / 1.53 ms | missed: backlog grew 238 jobs/s, 191 allowed |
| SQL Server | 18,200 | 120 s | 18,226 | 1.1 s | 0.916 / 1.24 ms | held |
| SQLite | 750 | 60 s | 750 | 20 ms | 0.016 / 0.0163 ms | held |
| SQLite | 866 | 60 s | 546 | 35.4 s | 0.0248 / 0.0268 ms | missed: backlog grew 322 jobs/s, 8.66 allowed |
| SQLite | 787 | 60 s | 808 | 11.7 s | 0.0195 / 0.0274 ms | missed: p99 11.7 s against a 2.0 s target |
| SQLite | 750 | 120 s | 577 | 38.0 s | 0.0234 / 0.0274 ms | missed: backlog grew 190 jobs/s, 7.5 allowed |
| SQLite | 619 | 120 s | 623 | 6.8 s | 0.0216 / 0.0277 ms | missed: p99 6.8 s against a 2.0 s target |
| SQLite | 562 | 120 s | 553 | 2.1 s | 0.0248 / 0.0273 ms | missed: backlog grew 7.88 jobs/s, 5.62 allowed |
| SQLite | 464 | 120 s | 464 | 40 ms | 0.0262 / 0.0279 ms | held |

Result: PostgreSQL 37,975 jobs/s; SQL Server 18,200 jobs/s; SQLite 464 jobs/s.

### Sustained throughput, one worker

How many jobs per second does one worker of default executors, in the process that enqueues, run and durably complete, one job per enqueue call, with a flat backlog and p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 20,000 | 60 s | 19,997 | 55 ms | 0.266 / 0.0377 ms | held |
| PostgreSQL | 23,100 | 60 s | 23,101 | 48 ms | 0.132 / 0.0493 ms | held |
| PostgreSQL | 30,800 | 60 s | 28,533 | 5.3 s | 0.476 / 0.384 ms | missed: backlog grew 2,241 jobs/s, 308 allowed |
| PostgreSQL | 26,700 | 60 s | 26,698 | 331 ms | 1.92 / 0.0601 ms | held |
| PostgreSQL | 28,000 | 60 s | 27,729 | 630 ms | 4.29 / 0.165 ms | missed: backlog grew 339 jobs/s, 280 allowed |
| PostgreSQL | 26,700 | 120 s | 26,437 | 1.6 s | 1.05 / 2.51 ms | held |
| SQL Server | 10,000 | 60 s | 10,006 | 79 ms | 0.485 / 0.215 ms | held |
| SQL Server | 11,500 | 60 s | 11,499 | 82 ms | 0.0372 / 0.108 ms | held |
| SQL Server | 15,400 | 60 s | 15,388 | 115 ms | 1.56 / 3.47 ms | held |
| SQL Server | 27,400 | 60 s | 23,994 | 10.7 s | 1.65 / 16.4 ms | missed: backlog grew 3,146 jobs/s, 274 allowed |
| SQL Server | 20,500 | 60 s | 20,673 | 1.6 s | 0.735 / 0.177 ms | held |
| SQL Server | 23,700 | 60 s | 20,451 | 10.0 s | 0.362 / 2.12 ms | missed: backlog grew 3,638 jobs/s, 237 allowed |
| SQL Server | 21,500 | 60 s | 21,664 | 1.7 s | 3.22 / 0.849 ms | held |
| SQL Server | 22,600 | 60 s | 20,181 | 8.5 s | 3.68 / 5.84 ms | missed: backlog grew 2,387 jobs/s, 226 allowed |
| SQL Server | 21,500 | 120 s | 20,868 | 4.6 s | 1.9 / 7.17 ms | missed: backlog grew 382 jobs/s, 215 allowed |
| SQL Server | 19,600 | 120 s | 19,328 | 2.0 s | 0.405 / 1.68 ms | missed: backlog grew 295 jobs/s, 196 allowed |
| SQL Server | 17,800 | 120 s | 17,797 | 117 ms | 1.11 / 2.49 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Result: PostgreSQL 26,437 jobs/s; SQL Server 17,797 jobs/s.

### Sustained throughput, eight workers over four namespaces

How many jobs per second, one per enqueue call, do eight workers over four namespaces run and durably complete with a flat backlog and p99 under 2 s?

Setup: workers: 8; namespaces: 4; executors per worker: the product default; enqueue calls in flight: 512 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 40,000 | 60 s | 40,402 | 911 ms | 0.623 / 1.78 ms | held |
| PostgreSQL | 46,200 | 60 s | 42,690 | 6.5 s | 5.38 / 14.7 ms | missed: backlog grew 3,376 jobs/s, 462 allowed |
| PostgreSQL | 42,000 | 60 s | 42,132 | 1.2 s | 6.43 / 26 ms | held |
| PostgreSQL | 44,000 | 60 s | 42,787 | 2.9 s | 2.75 / 20 ms | missed: backlog grew 891 jobs/s, 440 allowed |
| PostgreSQL | 42,000 | 120 s | 40,599 | 5.9 s | 4.28 / 13.9 ms | missed: backlog grew 1,399 jobs/s, 420 allowed |
| PostgreSQL | 38,100 | 120 s | 38,254 | 1.2 s | 6.52 / 25.8 ms | held |
| SQL Server | 15,000 | 60 s | 15,099 | 854 ms | 1.27 / 1.47 ms | held |
| SQL Server | 17,300 | 60 s | 17,238 | 822 ms | 0.387 / 1.83 ms | held |
| SQL Server | 23,100 | 60 s | 17,602 | 19.1 s | 0.762 / 1.9 ms | missed: backlog grew 5,413 jobs/s, 231 allowed |
| SQL Server | 20,000 | 60 s | 17,500 | 8.8 s | 0.714 / 2.59 ms | missed: backlog grew 2,461 jobs/s, 200 allowed |
| SQL Server | 18,200 | 60 s | 18,285 | 835 ms | 0.29 / 2.34 ms | held |
| SQL Server | 19,100 | 60 s | 17,788 | 5.8 s | 0.876 / 2.28 ms | missed: backlog grew 1,364 jobs/s, 191 allowed |
| SQL Server | 18,200 | 120 s | 17,728 | 3.7 s | 0.52 / 1.79 ms | missed: p99 3.7 s against a 2.0 s target |
| SQL Server | 16,500 | 120 s | 16,302 | 1.8 s | 0.501 / 1.95 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Result: PostgreSQL 38,100 jobs/s; SQL Server 16,302 jobs/s.

### Enqueue, one job per call

How fast are single-job enqueue calls acknowledged, each in its own transaction, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 10,000 | 60 s | 0 | 26 ms | 0.52 / 5.43 ms | held |
| SQL Server | 5,000 | 60 s | 0 | 41 ms | 1.48 / 0.15 ms | held |
| SQLite | 200 | 60 s | 0 | 24 ms | 0.0472 / 0.0526 ms | held |

Result: PostgreSQL held 10,000/s offered; SQL Server held 5,000/s offered; SQLite held 200/s offered.

### Enqueue in batches of 100

How fast are batches of 100 jobs acknowledged, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 100; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 10,000 | 60 s | 0 | 22 ms | 0.267 / 5.44 ms | held |
| SQL Server | 5,000 | 60 s | 0 | 39 ms | 0.927 / 0.0423 ms | held |
| SQLite | 5,000 | 60 s | 0 | 31 ms | 0.0327 / 0.0532 ms | held |

Result: PostgreSQL held 10,000/s offered; SQL Server held 5,000/s offered; SQLite held 5,000/s offered.

### Enqueue in batches of 1,000

How fast are batches of 1,000 jobs acknowledged, before any worker runs?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1,000; workers learn of new work: by polling; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 20,000 | 60 s | 0 | 51 ms | 0.781 / 0.148 ms | held |
| SQL Server | 10,000 | 60 s | 0 | 152 ms | 0.73 / 0.0912 ms | held |
| SQLite | 10,000 | 60 s | 0 | 53 ms | 0.052 / 0.168 ms | held |

Result: PostgreSQL held 20,000/s offered; SQL Server held 10,000/s offered; SQLite held 10,000/s offered.

### Drain, one worker

How fast does one worker run and durably complete a backlog enqueued before it starts?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 46,846 jobs/s | 21.8 s | 0.769 / 5.14 ms | held |
| SQL Server | 1,000,000 | 36,203 jobs/s | 30.8 s | 3.77 / 3.45 ms | held |
| SQLite | 50,000 | 10,724 jobs/s | 4.66 s | 0.0401 / 0.0756 ms | held |

### Drain, two workers on one namespace

How fast do two workers on one namespace drain a backlog enqueued before they start?

Setup: workers: 2; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 59,073 jobs/s | 17.2 s | 10.6 / 48.9 ms | held |
| SQL Server | 1,000,000 | 41,200 jobs/s | 24.5 s | 2.91 / 29.7 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, four workers on one namespace

How fast do four workers on one namespace drain a backlog enqueued before they start?

Setup: workers: 4; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 59,830 jobs/s | 16 s | 3.6 / 19.8 ms | held |
| SQL Server | 1,000,000 | 63,773 jobs/s | 15.5 s | 4.99 / 41.7 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, eight workers on one namespace

How fast do eight workers on one namespace drain a backlog enqueued before they start?

Setup: workers: 8; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 85,211 jobs/s | 12.3 s | 0.0575 / 0.243 ms | held |
| SQL Server | 1,000,000 | 68,273 jobs/s | 15.3 s | 0.206 / 1.41 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, two workers

How fast do two workers over two namespaces drain a backlog enqueued before they start?

Setup: workers: 2; namespaces: 2; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 100,796 jobs/s | 11 s | 0.0683 / 0.189 ms | held |
| SQL Server | 1,000,000 | 47,944 jobs/s | 21.2 s | 4.63 / 41 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, four workers

How fast do four workers over two namespaces drain a backlog enqueued before they start?

Setup: workers: 4; namespaces: 2; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 91,188 jobs/s | 11.3 s | 16.2 / 44.2 ms | held |
| SQL Server | 1,000,000 | 75,764 jobs/s | 13.7 s | 3.52 / 23.6 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, four workers over four namespaces

How fast do four workers over four namespaces drain a backlog enqueued before they start?

Setup: workers: 4; namespaces: 4; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 119,267 jobs/s | 8.67 s | 29.8 / 94.3 ms | held |
| SQL Server | 1,000,000 | 82,973 jobs/s | 12.7 s | 5.98 / 69 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Drain, eight workers over four namespaces

How fast do eight workers over four namespaces drain a backlog enqueued before they start?

Setup: workers: 8; namespaces: 4; executors per worker: the product default; enqueue calls in flight: 8; jobs per call: 1,000.

| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 1,000,000 | 135,578 jobs/s | 7.44 s | 16.2 / 49.7 ms | held |
| SQL Server | 1,000,000 | 114,642 jobs/s | 9.25 s | 3.16 / 32.8 ms | held |
| SQLite | | | | | The scenario writes no cohort for sqlite. |

### Throughput, 32 executors

Does one worker with 32 executors hold the stream its default configuration holds?

Setup: workers: 1; namespaces: 1; executors per worker: 32; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 21 ms | 0.0565 / 0.0275 ms | held |
| SQL Server | 2,500 | 60 s | 2,501 | 49 ms | 1.86 / 0.062 ms | held |
| SQLite | 160 | 60 s | 160 | 20 ms | 0.0246 / 0.0278 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 160/s offered.

### Three persisted steps

Do jobs that commit three checkpoints each hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1,000 | 60 s | 1,000 | 40 ms | 0.0318 / 0.288 ms | held |
| SQL Server | 1,000 | 60 s | 1,000 | 62 ms | 0.0771 / 0.647 ms | held |
| SQLite | 40 | 60 s | 40 | 25 ms | 0.0308 / 0.0335 ms | held |

Result: PostgreSQL held 1,000/s offered; SQL Server held 1,000/s offered; SQLite held 40/s offered.

### Ten persisted steps

How many jobs per second that each commit ten durable steps does Acta run and durably complete with a flat backlog and p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 500 | 60 s | 500 | 68 ms | 0.0292 / 0.0219 ms | held |
| SQL Server | 500 | 60 s | 500 | 80 ms | 0.0419 / 0.164 ms | held |
| SQLite | 4 | 60 s | 4 | 31 ms | 0.0393 / 0.0681 ms | held |

Result: PostgreSQL held 500/s offered; SQL Server held 500/s offered; SQLite held 4/s offered.

### A hundred persisted steps

How many jobs per second that each commit a hundred durable steps does Acta run and durably complete with a flat backlog and p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 50 | 60 s | 50 | 424 ms | 0.0198 / 0.0198 ms | held |
| SQL Server | 50 | 60 s | 50 | 415 ms | 0.0224 / 0.119 ms | held |
| SQLite | 1 | 60 s | 1 | 77 ms | 0.0815 / 0.156 ms | held |

Result: PostgreSQL held 50/s offered; SQL Server held 50/s offered; SQLite held 1/s offered.

### Transient failure and retry

With one job in four failing twice before it succeeds, does the stream hold its rate with p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 2.1 s | 0.533 / 0.083 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 2.1 s | 0.0563 / 0.176 ms | held |
| SQLite | 400 | 60 s | 400 | 2.0 s | 0.0234 / 0.0458 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 400/s offered.

### Fixed CPU work

Do jobs that each hash for a fixed number of rounds hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 60 s | 4,000 | 42 ms | 0.178 / 0.893 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 55 ms | 0.0821 / 0.118 ms | held |
| SQLite | 400 | 60 s | 400 | 22 ms | 0.0226 / 0.0232 ms | held |

Result: PostgreSQL held 4,000/s offered; SQL Server held 2,500/s offered; SQLite held 400/s offered.

### Payloads of 256 B

Do jobs carrying a 256-byte payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 60 s | 4,001 | 30 ms | 0.117 / 0.0512 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 52 ms | 0.0388 / 0.0955 ms | held |
| SQLite | 120 | 60 s | 120 | 31 ms | 0.0256 / 0.0278 ms | held |

Result: PostgreSQL held 4,000/s offered; SQL Server held 2,500/s offered; SQLite held 120/s offered.

### Payloads of 4 KB

Do jobs carrying a 4 KB payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 33 ms | 1.21 / 0.0284 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 51 ms | 0.122 / 0.75 ms | held |
| SQLite | 320 | 60 s | 320 | 22 ms | 0.0267 / 0.0284 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 320/s offered.

### Payloads of 256 B, 4 KB and 64 KB mixed

Do jobs carrying payloads of three sizes in turn hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 2,500 | 60 s | 2,500 | 1.1 s | 18.8 / 33.7 ms | held |
| SQL Server | 1,000 | 60 s | 1,000 | 47 ms | 3.07 / 0.955 ms | held |
| SQLite | 400 | 60 s | 400 | 23 ms | 0.0238 / 0.0248 ms | held |

Result: PostgreSQL held 2,500/s offered; SQL Server held 1,000/s offered; SQLite held 400/s offered.

### Payloads of 64 KB

Do jobs carrying a 64 KB payload hold their offered rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1,000 | 60 s | 1,000 | 1.1 s | 4.99 / 50.9 ms | held |
| SQL Server | 500 | 60 s | 500 | 53 ms | 4.42 / 1.63 ms | held |
| SQLite | 120 | 60 s | 120 | 31 ms | 0.0305 / 0.0334 ms | held |

Result: PostgreSQL held 1,000/s offered; SQL Server held 500/s offered; SQLite held 120/s offered.

### A thousand lanes

Spread over a thousand ordered lanes, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 4,000 | 60 s | 4,000 | 33 ms | 0.15 / 0.0241 ms | held |
| SQL Server | 2,500 | 60 s | 2,501 | 52 ms | 10.1 / 0.0783 ms | held |
| SQLite | 120 | 60 s | 120 | 28 ms | 0.0258 / 0.0323 ms | held |

Result: PostgreSQL held 4,000/s offered; SQL Server held 2,500/s offered; SQLite held 120/s offered.

### Operator queries during processing

While the stream runs, do the operator list queries answer quickly, and does the stream keep its rate?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 31 ms | 0.0989 / 0.027 ms | held |
| SQL Server | 2,500 | 60 s | 2,500 | 40 ms | 0.126 / 0.0546 ms | held |
| SQLite | 320 | 60 s | 320 | 36 ms | 0.0275 / 0.0293 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 2,500/s offered; SQLite held 320/s offered.

### Parked work alongside

With a large population of jobs parked on signals, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,000 | 43 ms | 0.215 / 2.58 ms | held |
| SQL Server | 1,500 | 60 s | 1,501 | 47 ms | 0.0642 / 0.178 ms | held |
| SQLite | 400 | 60 s | 400 | 36 ms | 0.0271 / 0.0287 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 1,500/s offered; SQLite held 400/s offered.

### Future high-priority work alongside

With a large population of high-priority jobs due tomorrow, does the stream hold its rate with p99 under 2 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 5,000 | 60 s | 5,001 | 29 ms | 0.193 / 2 ms | held |
| SQL Server | 1,000 | 60 s | 1,000 | 41 ms | 1.17 / 0.363 ms | held |
| SQLite | 160 | 60 s | 160 | 22 ms | 0.0256 / 0.0284 ms | held |

Result: PostgreSQL held 5,000/s offered; SQL Server held 1,000/s offered; SQLite held 160/s offered.

### Ten children and a join

Do parents that fan out ten children and join them hold their offered rate with p99 under 10 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 60 s | 250 | 222 ms | 0.128 / 2.47 ms | held |
| SQL Server | 200 | 60 s | 200 | 262 ms | 0.22 / 1.3 ms | held |
| SQLite | 24 | 60 s | 24 | 48 ms | 0.0158 / 0.0161 ms | held |

Result: PostgreSQL held 250/s offered; SQL Server held 200/s offered; SQLite held 24/s offered.

### Ten children and a join, two workers

Do parents that fan out ten children and join them hold their offered rate with p99 under 10 s when two worker processes share the namespace?

Setup: workers: 2; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: by polling; p99 target: 10.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 60 s | 250 | 246 ms | 0.166 / 0.0257 ms | held |
| SQL Server | 200 | 60 s | 200 | 254 ms | 0.121 / 1.03 ms | held |
| SQLite | | | | | | The scenario writes no rate for sqlite. |

Result: PostgreSQL held 250/s offered; SQL Server held 200/s offered.

### Controlled I/O through an idempotent sink

Do jobs that each call an external idempotent sink for 5 ms hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 250 | 60 s | 250 | 38 ms | 0.021 / 0.0293 ms | held |
| SQL Server | 200 | 60 s | 200 | 54 ms | 0.0313 / 0.0229 ms | held |
| SQLite | 80 | 60 s | 80 | 59 ms | 0.029 / 0.031 ms | held |

Result: PostgreSQL held 250/s offered; SQL Server held 200/s offered; SQLite held 80/s offered.

### Short and long work mixed

Do no-op, CPU, sink, timer and fan-out jobs mixed in turn hold their offered rate with p99 under 5 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 600 | 60 s | 600 | 1.0 s | 0.0381 / 0.0237 ms | held |
| SQL Server | 500 | 60 s | 500 | 1.1 s | 0.0872 / 0.331 ms | held |
| SQLite | 80 | 60 s | 80 | 1.1 s | 0.0219 / 0.0233 ms | held |

Result: PostgreSQL held 600/s offered; SQL Server held 500/s offered; SQLite held 80/s offered.

### Throughput, one executor

Does a worker with a single executor keep up with a modest stream, so the result shows its serial cost?

Setup: workers: 1; namespaces: 1; executors per worker: 1; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 150 | 60 s | 150 | 30 ms | 0.0154 / 0.0183 ms | held |
| SQL Server | 150 | 60 s | 150 | 106 ms | 0.0176 / 0.0209 ms | held |
| SQLite | 100 | 60 s | 100 | 28 ms | 0.0233 / 0.0264 ms | held |

Result: PostgreSQL held 150/s offered; SQL Server held 150/s offered; SQLite held 100/s offered.

### One hot lane

How fast does one ordered lane hand its jobs over, each waiting for the previous completion to commit?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 60 | 60 s | 60 | 25 ms | 0.0228 / 0.0247 ms | held |
| SQL Server | 100 | 60 s | 100 | 52 ms | 0.0147 / 0.0176 ms | held |
| SQLite | 80 | 60 s | 80 | 24 ms | 0.0232 / 0.0263 ms | held |

Result: PostgreSQL held 60/s offered; SQL Server held 100/s offered; SQLite held 80/s offered.

### One hot concurrency key

With every job sharing one concurrency key of limit one, does a stream of one a second keep a flat backlog with p99 under 30 s?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 30.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 1 | 60 s | 1 | 46 ms | 0.788 / 4.53 ms | held |
| SQL Server | 1 | 60 s | 1 | 48 ms | 0.508 / 1.91 ms | held |
| SQLite | 4 | 60 s | 4 | 32 ms | 0.0539 / 0.0515 ms | held |

Result: PostgreSQL held 1/s offered; SQL Server held 1/s offered; SQLite held 4/s offered.

### Fifteen-minute endurance, every durable write

Does a fifteen-minute workload that makes every durable write a handler can make keep a flat backlog, a bounded p99 and storage within its limit?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; workers learn of new work: in process; p99 target: 5.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 700 | 900 s | 626 | 1.0 s | 0.033 / 0.183 ms | held |
| SQL Server | 350 | 900 s | 313 | 1.0 s | 0.09 / 0.422 ms | held |
| SQLite | 56 | 900 s | 50.1 | 1.1 s | 0.0216 / 0.0245 ms | held |

Result: PostgreSQL held 700/s offered; SQL Server held 350/s offered; SQLite held 56/s offered.

Storage, read before the first arrival and at the drain's end. A trial that held its rate fails when the growth is over the limit or was not read.

| Database | Offered/s | Figure | Start | End | Growth | Limit | WAL bytes per job |
|---|---:|---|---:|---:|---:|---:|---:|
| PostgreSQL | 700 | dead rows | 2 | 149,555 | 2.8% of all rows | 10% of all rows | 8,190 |
| SQL Server | 350 | used log | 62.0 MB | 140.1 MB | 78.1 MB | 1,024.0 MB | - |
| SQLite | 56 | -wal file | 0.5 MB | 4.1 MB | 3.6 MB | 64.0 MB | - |

### Overload, then recovery

Offered more than it can run, does the backlog grow, and does it fall back once the offered rate drops?

Setup: workers: 1; namespaces: 1; executors per worker: the product default; enqueue calls in flight: 256 on PostgreSQL, 256 on SQL Server, 8 on SQLite; jobs per call: 1; p99 target: 2.0 s.

| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |
|---|---:|---:|---:|---:|---:|---|
| PostgreSQL | 20,000 | 60 s | 19,997 | 242 ms | 1.57 / 2.5 ms | held |
| PostgreSQL | 40,000 | 60 s | 33,607 | 18.4 s | 2.41 / 9.86 ms | missed: backlog grew 3,633 jobs/s, 400 allowed |
| PostgreSQL | 100,820, then 3,361 | 60 s | 19,604 | 12.1 s | 1.32 / 0.366 ms | pass: the backlog grew, then fell back in 13 s |
| SQL Server | 10,000 | 60 s | 9,999 | 80 ms | 0.0429 / 0.116 ms | held |
| SQL Server | 20,000 | 60 s | 19,979 | 130 ms | 0.136 / 0.698 ms | held |
| SQL Server | 40,000 | 60 s | 19,546 | 69.0 s | 2.06 / 0.829 ms | missed: backlog grew 20,365 jobs/s, 400 allowed |
| SQL Server | 58,638, then 1,955 | 60 s | 11,403 | 17.9 s | 3.66 / 0.168 ms | pass: the backlog grew, then fell back in 19.2 s |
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
| Crash before a step commits | pass | pass | pass |
| Crash after a step commits | pass | pass | pass |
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
- Commit `27677f2436f552b69518b67b87797f87ff29fe24`, measurement version 4, written standard `358f8c4bd327`.
- Machine: Intel(R) Core(TM) i9-14900K, 24 cores, 32 logical processors, Microsoft Windows 10.0.26300, .NET 10.0.16.
- Docker VM: 32 CPUs, 46.9 GB; measured containers capped at PostgreSQL 32031 MB, SQL Server 32031 MB.
- PostgreSQL: peak 269 database connections.
- SQL Server: peak 360 database connections.
- SQLite: peak 0 database connections.
- Wall time: performance on PostgreSQL 1 h 25 min, correctness on PostgreSQL 7 min, chaos on PostgreSQL 17 min, performance on SQL Server 1 h 37 min, correctness on SQL Server 11 min, chaos on SQL Server 28 min, performance on SQLite 55 min, correctness on SQLite 7 min, chaos on SQLite 7 min; correctness runs on every database at once, chaos one server at a time with SQLite beside them.
- Evidence: 41.7 MB of a 50 MB budget.
- A rate holds when every scheduled arrival reached an outcome and none was refused, the backlog trend stayed within 1% of the rate, p99 stayed within the target, at most 0.1% of arrivals were picked up late by the harness, and every job reconciled. These are the rc.6 criteria.
- p99 runs from an arrival's scheduled instant to its job's durable completion, or to the enqueue call's answer in an enqueue-only scenario. A scenario that streams arrivals to one worker in one namespace runs that worker in the process that enqueues, as a single Acta host does: it shares that process's heap and thread pool and the enqueue calls' connection pool, and each enqueue wakes it at once. A worker process claims again while its claims return jobs; after an empty claim it waits up to its 1 s safety poll.

| Disk, by phase and drive | Windows counters |
|---|---|
| chaos \| 0 c: | write 0.23 ms mean, 1.00 ms p95, 943 writes/s, 49% idle, 1367 samples |
| chaos \| 1 d: | write 6.59 ms mean, 7.91 ms p95, 0 writes/s, 100% idle, 1367 samples |
| correctness \| 0 c: | write 0.23 ms mean, 0.85 ms p95, 411 writes/s, 87% idle, 352 samples |
| correctness \| 1 d: | write 6.11 ms mean, 7.90 ms p95, 1 writes/s, 100% idle, 352 samples |
| mssql \| 0 c: | write 0.98 ms mean, 2.34 ms p95, 2187 writes/s, 37% idle, 2914 samples |
| mssql \| 1 d: | write 6.76 ms mean, 7.91 ms p95, 0 writes/s, 100% idle, 2914 samples |
| pg \| 0 c: | write 1.91 ms mean, 3.39 ms p95, 1026 writes/s, 41% idle, 2554 samples |
| pg \| 1 d: | write 6.74 ms mean, 7.93 ms p95, 0 writes/s, 100% idle, 2554 samples |
| sqlite \| 0 c: | write 0.03 ms mean, 0.05 ms p95, 884 writes/s, 69% idle, 1670 samples |
| sqlite \| 1 d: | write 6.87 ms mean, 7.98 ms p95, 0 writes/s, 100% idle, 1670 samples |
