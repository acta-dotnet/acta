// Field order mirrors the server-side GetJobResponse record, which in turn mirrors the jobs entity and
// then its jobs_state row: identity, scope/routing, caller keys, the input's and the result's format and size, runtime
// state, audit.
export interface JobDetail {
  jobRef: string;
  kind: string;
  jobNamespace: string;
  jobName: string;
  lineageRootJobRef: string | null;
  parentJobRef: string | null;
  tenantName: string | null;
  idempotencyKey: string | null;
  correlationKey: string | null;
  concurrencyKey: string | null;
  inputFormatId: number;
  // Sizes in bytes; null, and a result format id of 0, where nothing is stored.
  inputByteLength: number | null;
  resultFormatId: number;
  resultByteLength: number | null;
  status: string;
  priority: string;
  // The lane the job runs in, and while it is Blocked the lane member it waits behind.
  lane: string | null;
  blockedBehindJobRef: string | null;
  failureMessage: string | null;
  nextRunAtUtc: string | null;
  executionNumber: number;
  failureCount: number;
  leasedByWorkerRef: string | null;
  leaseExpiresAtUtc: string | null;
  // Executing past its lease on the database clock: its worker stopped heartbeating.
  leaseLapsed?: boolean;
  retentionUntilUtc: string | null;
  createdAtUtc: string;
  modifiedAtUtc: string;
  version: number;
}

export interface JobWait {
  kind: string;
  name: string;
  dueAtUtc: string | null;
  // A child wait names its child, by ref and by the name its parent gave it; absent for other waits.
  childJobRef?: string | null;
  childName?: string | null;
}

// One step; status is the kebab StepStatus.
export interface JobStep {
  name: string;
  status: string;
  explanation: string;
}

export interface JobExplanation {
  headline: string;
  activeWait: JobWait | null;
  lease: {
    // Both go null together once retention purged the holding worker's row. Every worker of a deploy shares
    // its version, so the ref is what names the worker and the version stands beside it.
    workerRef: string | null;
    workerVersion: string | null;
    expiresAtUtc: string | null;
    expired: boolean;
    workerLastSeenAtUtc: string | null;
    workerDead: boolean;
    recoveryExpectation: string;
  } | null;
  lastExecutedBy: string | null;
  // The newest steps; stepsHasMore says older ones exist.
  steps: JobStep[];
  stepsHasMore: boolean;
  reason: string | null;
  nextActions: { kind: string; description: string }[];
}

export interface JobLineageNode {
  jobRef: string;
  jobName: string;
  status: string;
  createdAtUtc: string;
  modifiedAtUtc: string;
  // A child carries the name its parent gave it and whether it has children of its own; absent on ancestors and the job itself.
  childName?: string | null;
  hasChildren?: boolean;
}

export interface JobLineage {
  // The nearest ancestors and the newest steps; each HasMore says the set goes further.
  ancestors: JobLineageNode[];
  ancestorsHasMore: boolean;
  job: JobLineageNode;
  steps: JobStep[];
  stepsHasMore: boolean;
  activeWait: JobWait | null;
  children: JobLineageNode[];
  childrenHasMore: boolean;
}

export interface JobWorker {
  workerRef: string;
  jobNamespace: string;
  status: string;
  hostName: string;
  deploymentVersion: string;
  engineVersion: string | null;
  dotnetVersion: string | null;
  processId: number | null;
  maxConcurrentExecutors: number;
  lastSeenAtUtc: string;
  stale: boolean;
  startedAtUtc: string;
  modifiedAtUtc: string;
}
