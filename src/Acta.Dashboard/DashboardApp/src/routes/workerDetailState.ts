export interface WorkerDetailShape {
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

export function workerStatusInterpretation(status: string): string {
  switch (status.toLowerCase()) {
    case 'active':
      return 'Live and eligible to claim jobs in its namespace.';
    case 'draining':
      return 'Finishing in-flight work without claiming new jobs.';
    case 'stopped':
      return 'Stopped cleanly and will not claim more jobs.';
    case 'dead':
      return 'Heartbeat expired unexpectedly; this registration will not return.';
    default:
      return 'Worker state is not recognized by this dashboard version.';
  }
}

export interface WorkerVerdict {
  tone: 'ok' | 'warn' | 'bad';
  heading: string;
  sentence: string;
}

// The worker page's state block. stale is the server's verdict on a live worker past its own expiry, as the workers
// list marks it: the heading keeps the status word beside it, since the status has not changed.
export function workerVerdict(worker: Pick<WorkerDetailShape, 'status' | 'stale'>): WorkerVerdict {
  const { status, stale } = worker;
  if (stale && (status === 'active' || status === 'draining')) {
    return {
      tone: 'warn',
      heading: (status === 'active' ? 'Active' : 'Draining') + ' but stale',
      sentence: 'No heartbeat within the lease window, so its jobs can be reclaimed.'
    };
  }
  return {
    tone: status === 'active' ? 'ok' : status === 'dead' ? 'bad' : 'warn',
    heading:
      status === 'active' ? 'Active and healthy' : status === 'dead' ? 'Dead: the worker is offline' : status === 'draining' ? 'Worker is draining' : 'Worker stopped',
    sentence: workerStatusInterpretation(status)
  };
}

export function workerSupportSummary(worker: WorkerDetailShape): string {
  return [
    `Acta worker ${worker.workerRef}`,
    `Namespace: ${worker.jobNamespace}`,
    `Status: ${worker.status}${worker.stale ? ' (stale: no heartbeat within the lease window)' : ''}`,
    `Host/PID: ${worker.hostName}/${worker.processId ?? 'unknown'}`,
    `Deployment: ${worker.deploymentVersion}`,
    `Engine: ${worker.engineVersion ?? 'unknown'}`,
    `.NET: ${worker.dotnetVersion ?? 'unknown'}`,
    `Max executors: ${worker.maxConcurrentExecutors}`,
    `Last heartbeat: ${worker.lastSeenAtUtc}`,
    `Started: ${worker.startedAtUtc}`
  ].join('\n');
}
