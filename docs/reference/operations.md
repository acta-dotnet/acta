# Operations

> Generated from the source tree. Do not edit by hand. Regenerate:
> `ACTA_EMIT_DOCS=1 dotnet test tests/Acta.Tests --filter OperationsIndexTests`.

One row per operation folder, `src/Acta/Operations/<Group>/<Operation>/`, and one per HTTP-only operation, `src/Acta.AspNetCore/Operations/<Group>/<Operation>/`, a route that composes what the facades answer. **Facade** is the public method named for it; an operation with none is engine-only or HTTP-only, and a method that runs several operations is listed under its group. **HTTP** routes sit under `{mount}/v1`, each with its OpenAPI operation id and the permission it needs under `RequirePermissions`. **SQL** is `inline` when every dialect runs a statement, `routine` when PostgreSQL and SQL Server call an installed routine and SQLite runs the statement inline, and spelled per dialect otherwise. **Writes** lists the tables its SQL inserts into, updates, or deletes from. **Specs** are in `tests/Acta.Tests.Conformance/Operations/<Group>/`.

## Alerts

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `AcknowledgeAlert` | `IAlerts.AcknowledgeAsync` | `POST /alerts/{alertRef}/acknowledge` (`acknowledgeAlert`, `acta.control`) | · | inline | `alerts`, `events` | `AcknowledgeAlertSpec` |
| `GetAlert` | `IAlerts.GetAsync` | `GET /alerts/{alertRef}` (`getAlert`, `acta.read`) | · | inline | · | `GetAlertSpec` |
| `GetAlertFloor` | · | · | · | inline | · | `GetAlertFloorSpec` |
| `GetAlertRefByDeduplicationKey` | · | · | · | inline | · | `GetAlertRefByDeduplicationKeySpec` |
| `ListAlertableEvents` | · | · | · | inline | · | `ListAlertableEventsSpec` |
| `ListAlerts` | `IAlerts.ListAsync` | `GET /alerts` (`listAlerts`, `acta.read`) | · | inline | · | `ListAlertsFilterMatrixSpec`, `ListAlertsSpec` |
| `ListDeliverableAlerts` | · | · | · | inline | · | `ListDeliverableAlertsSpec` |
| `ListPoisonAlertEvents` | · | · | · | inline | · | `ListPoisonAlertEventsSpec` |
| `RaiseAlert` | · | · | · | inline | `alerts` | `RaiseAlertRefStabilitySpec`, `RaiseAlertSpec` |
| `ResolveAlert` | `IAlerts.ResolveAsync` | `POST /alerts/{alertRef}/resolve` (`resolveAlert`, `acta.control`) | · | inline | `alerts`, `events` | `ResolveAlertSpec` |
| `ResolveAlerts` | · | · | · | inline | `alerts` | `ResolveAlertsSpec` |
| `UpdateAlertDelivery` | · | · | · | inline | `alerts` | `UpdateAlertDeliverySpec` |

## Calendars

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `ArchiveCalendar` | `ICalendars.ArchiveAsync` | `POST /calendars/{jobNamespace}/{calendarName}/archive` (`archiveCalendar`, `acta.admin`) | · | inline | `calendars`, `events` | `ArchiveCalendarSpec` |
| `GetCalendar` | `ICalendars.GetAsync` | `GET /calendars/{jobNamespace}/{calendarName}` (`getCalendar`, `acta.read`) | · | inline | · | `GetCalendarSpec` |
| `GetCalendarDetail` | · | `GET /calendars/{jobNamespace}/{calendarName}/detail` (`getCalendarDetail`, `acta.read`) | · | · | · | · |
| `GetCalendarPublication` | · | · | · | inline | · | `GetCalendarPublicationSpec` |
| `GetCalendarVersion` | · | · | · | inline | · | `GetCalendarVersionSpec` |
| `ListCalendarDependents` | `ICalendars.ListDependentsAsync` | `GET /calendars/{jobNamespace}/{calendarName}/dependents` (`listCalendarDependents`, `acta.read`) | · | inline | · | `ListCalendarDependentsSpec` |
| `ListCalendarSchedules` | · | · | · | inline | · | `ListCalendarSchedulesSpec` |
| `ListCalendarVersions` | `ICalendars.ListVersionsAsync` | `GET /calendars/{jobNamespace}/{calendarName}/versions` (`listCalendarVersions`, `acta.read`) | · | inline | · | `ListCalendarVersionsSpec` |
| `ListCalendars` | `ICalendars.ListAsync` | `GET /calendars` (`listCalendars`, `acta.read`) | · | inline | · | `ListCalendarsSpec` |
| `ListCurrentCalendars` | · | · | · | inline | · | `ListCurrentCalendarsSpec` |
| `PreviewCalendar` | `ICalendars.PreviewAsync` | `GET /calendars/{jobNamespace}/{calendarName}/preview` (`previewCalendar`, `acta.read`) | · | · | · | `PreviewCalendarSpec` |
| `PublishCalendar` | `ICalendars.PublishAsync` | `POST /calendars/{jobNamespace}/{calendarName}/publish` (`publishCalendar`, `acta.admin`) | · | inline | `calendars`, `events`, `schedules`, `schedules_state` | `PublishCalendarSpec` |
| `SaveCalendarDraft` | `ICalendars.SaveDraftAsync` | `POST /calendars/{jobNamespace}/{calendarName}/drafts` (`saveCalendarDraft`, `acta.admin`) | · | inline | `calendars`, `events`, `namespaces` | `SaveCalendarDraftSpec` |

## Capabilities

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `GetCapabilities` | · | `GET /capabilities` (`getCapabilities`, `acta.read`) | · | · | · | · |

## Clock

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `GetUtcNow` | · | · | · | inline | · | `GetUtcNowSpec` |

## Definitions

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `CancelDefinitionJobs` | · | · | · | inline | `checkpoints`, `events`, `jobs_state`, `lanes`, `schedules_state` | `CancelDefinitionJobsSpec` |
| `GetDefinition` | `IDefinitions.GetAsync` | `GET /definitions/{jobNamespace}/{jobName}` (`getDefinition`, `acta.read`) | · | inline | · | `GetDefinitionSpec` |
| `GetDefinitionId` | · | · | · | · | · | `GetDefinitionIdSpec` |
| `GetDefinitionInputTemplate` | `IDefinitions.GetInputTemplateAsync` | `GET /definitions/{jobNamespace}/{jobName}/input-template` (`getDefinitionInputTemplate`, `acta.read`) | · | inline | · | `GetDefinitionInputTemplateSpec` |
| `GetDefinitionPerformance` | `IDefinitions.GetPerformanceAsync` | `GET /definitions/{jobNamespace}/{jobName}/performance` (`getDefinitionPerformance`, `acta.read`) | · | inline | · | `GetDefinitionPerformanceSpec` |
| `ListDefinitionContracts` | · | · | · | inline | · | `ListDefinitionContractsSpec` |
| `ListDefinitionManifests` | · | · | · | inline | · | `ListDefinitionManifestsSpec` |
| `ListDefinitions` | `IDefinitions.ListAsync` | `GET /definitions` (`listDefinitions`, `acta.read`) | · | inline | · | `ListDefinitionsFilterMatrixSpec`, `ListDefinitionsSpec` |
| `RegisterDefinitions` | · | · | · | inline | `definitions` | `RegisterDefinitionsInputTemplateSpec`, `RegisterDefinitionsManifestSpec`, `RegisterDefinitionsRetentionSpec`, `RegisterDefinitionsSpec` |
| `RetireDefinition` | `IDefinitions.RetireAsync` | `POST /definitions/{jobNamespace}/{jobName}/retire` (`retireDefinition`, `acta.admin`) | · | inline | `checkpoints`, `definitions`, `events`, `jobs_state`, `schedules`, `schedules_state` | `RetireDefinitionSlotSpec`, `RetireDefinitionSpec` |
| `UpdateDefinitionOverrides` | `IDefinitions.UpdateOverridesAsync` | `PUT /definitions/{jobNamespace}/{jobName}/overrides` (`updateDefinitionOverrides`, `acta.admin`) | · | inline | `definitions`, `events`, `jobs`, `jobs_state` | `UpdateDefinitionOverridesBindMatrixSpec`, `UpdateDefinitionOverridesSpec` |

## Deployments

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `RecordDeployment` | · | · | · | inline | `deployments`, `events`, `namespaces` | `RecordDeploymentSpec` |
| `StartDeployment` | · | · | · | inline | `namespaces` | `StartDeploymentSpec` |

## Execution

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `AccessJobCheckpoint` | · | · | · | routine | `checkpoints` | `AccessJobCheckpointSpec` |
| `ArmOrConsumeJobSleepTimer` | · | · | · | routine | `checkpoints`, `jobs_state` | `ArmOrConsumeJobSleepTimerSpec` |
| `ClaimJob` | · | · | · | inline | `jobs_state` | `ClaimJobSpec` |
| `ClaimJobs` | · | · | · | routine | `jobs_state` | `ClaimJobsSkewSpec`, `ClaimJobsSpec` |
| `CompleteExecutions` | · | · | · | routine | `checkpoints`, `events`, `jobs_state`, `lanes`, `schedules`, `schedules_state` | `CompleteExecutionsKindMatrixSpec`, `CompleteExecutionsSpec`, `CompleteExecutionsWaitSpec` |
| `GetJobStepState` | · | · | · | inline | · | `GetJobStepStateSpec` |
| `GetScheduleFiring` | · | · | · | inline | · | `GetScheduleFiringSpec` |
| `ListChildJobIds` | · | · | · | inline | · | `ListChildJobIdsSpec` |
| `ListChildJobsByName` | · | · | · | inline | · | `ListChildJobsByNameSpec` |
| `ListJobChildLatches` | · | · | · | inline | · | `ListJobChildLatchesSpec` |
| `ListStaleJobChildLatches` | · | · | · | inline | · | `ListStaleJobChildLatchesSpec` |
| `ReclaimStuckJobs` | · | · | · | routine | `checkpoints`, `events`, `jobs_state`, `lanes`, `schedules`, `schedules_state`, `workers` | `ReclaimStuckJobsBatchSpec`, `ReclaimStuckJobsRenewalSpec`, `ReclaimStuckJobsScheduleLockSpec`, `ReclaimStuckJobsSpec`, `ReclaimStuckJobsWaitTimeoutSpec` |
| `RecordJobNote` | · | · | · | inline | `events` | `RecordJobNoteSpec` |
| `RecordJobStep` | · | · | · | routine | `steps` | `RecordJobStepSpec` |
| `StartJobStep` | · | · | · | routine | `steps` | `StartJobStepRaceSpec`, `StartJobStepSpec` |

## Jobs

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `CancelJob` | `IJobs.CancelAsync` | `POST /jobs/{jobRef}/cancel` (`cancelJob`, `acta.control`) | `cancel` | inline | `checkpoints`, `events`, `jobs`, `jobs_state`, `lanes`, `schedules_state` | `CancelJobSpec` |
| `EnqueueJob` | `IJobs.EnqueueAsync` | `POST /jobs` (`enqueueJob`, `acta.enqueue`) | · | routine | `jobs`, `jobs_state`, `lanes`, `tags` | `EnqueueJobManyCallersSpec`, `EnqueueJobNamespaceSpec`, `EnqueueJobRejectionTaxonomySpec`, `EnqueueJobTenantRequirementSpec`, `EnqueueJobTenantSpec`, `EnqueueJobTenantSuspensionSpec`, `EnqueueJobTransactionalSmokeSpec`, `EnqueueJobTransactionalSpec` |
| `EnqueueJobs` | `IJobs.EnqueueJobsAsync` | `POST /jobs/batch` (`enqueueJobs`, `acta.enqueue`) | · | routine | `jobs`, `jobs_state`, `lanes`, `tags` | `EnqueueJobsConcurrencySpec`, `EnqueueJobsRejectionSpec`, `EnqueueJobsSpec` |
| `ExplainJob` | `IJobs.ExplainAsync` | `GET /jobs/{jobRef}/explain` (`explainJob`, `acta.read`) | `explain` | inline | · | `ExplainJobCancelReasonSpec`, `ExplainJobSpec` |
| `GetJob` | `IJobs.GetAsync` | `GET /jobs/{jobRef}` (`getJob`, `acta.read`)<br>`GET /jobs/by-idempotency-key` (`getJobByIdempotencyKey`, `acta.read`) | · | inline | · | `GetJobSpec` |
| `GetJobCheckpointValue` | `IJobs.GetCheckpointValueAsync` | `GET /jobs/{jobRef}/checkpoints/{checkpointKind}/{checkpointName}/value` (`getJobCheckpointValue`, `acta.read`) | · | inline | · | `GetJobCheckpointValueSpec` |
| `GetJobDetail` | · | `GET /jobs/{jobRef}/detail` (`getJobDetail`, `acta.read`) | · | · | · | · |
| `GetJobId` | `IJobs.GetIdAsync` | · | · | · | · | `GetJobIdSpec` |
| `GetJobIdByIdempotencyKey` | · | · | · | inline | · | `GetJobIdByIdempotencyKeySpec` |
| `GetJobIdByRef` | · | · | · | inline | · | `GetJobIdByRefSpec` |
| `GetJobIdBySlot` | · | · | · | inline | · | `GetJobIdBySlotSpec` |
| `GetJobInput` | `IJobs.GetInputAsync` | `GET /jobs/{jobRef}/input` (`getJobInput`, `acta.read`) | `input` | inline | · | `GetJobInputSpec` |
| `GetJobLineageMap` | `IJobs.GetLineageMapAsync` | `GET /jobs/{jobRef}/lineage` (`getJobLineageMap`, `acta.read`) | · | inline | · | `GetJobLineageMapSpec` |
| `GetJobResult` | `IJobs.GetResultAsync` | `GET /jobs/{jobRef}/result` (`getJobResult`, `acta.read`) | `result` | inline | · | `GetJobResultSpec` |
| `GetJobStatus` | `IJobs.GetStatusAsync` | `GET /jobs/{jobRef}/status` (`getJobStatus`, `acta.read`) | `status` | inline | · | `GetJobStatusSpec` |
| `GetJobStepResultOrDefault` | `IJobs.GetStepResultOrDefaultAsync` | · | · | inline | · | `GetJobStepResultOrDefaultSpec` |
| `GetJobVariableOrDefault` | `IJobs.GetVariableOrDefaultAsync` | · | · | inline | · | `GetJobVariableOrDefaultSpec` |
| `ListJobCheckpoints` | `IJobs.ListCheckpointsAsync` | `GET /jobs/{jobRef}/checkpoints` (`listJobCheckpoints`, `acta.read`) | · | inline | · | `ListJobCheckpointsSpec` |
| `ListJobResults` | · | · | · | inline | · | `ListJobResultsSpec` |
| `ListJobSteps` | `IJobs.ListStepsAsync` | `GET /jobs/{jobRef}/steps` (`listJobSteps`, `acta.read`) | · | inline | · | `ListJobStepsSpec` |
| `ListJobsByRef` | · | · | · | inline | · | `ListJobsByRefSpec` |
| `PauseJob` | `IJobs.PauseAsync` | `POST /jobs/{jobRef}/pause` (`pauseJob`, `acta.control`) | `pause` | inline | `events`, `jobs_state`, `lanes` | `PauseJobSpec` |
| `ReprioritizeJob` | `IJobs.ReprioritizeAsync` | `POST /jobs/{jobRef}/reprioritize` (`reprioritizeJob`, `acta.control`) | · | inline | `events`, `jobs_state` | `ReprioritizeJobSpec` |
| `RescheduleJob` | `IJobs.RescheduleAsync` | `POST /jobs/{jobRef}/reschedule` (`rescheduleJob`, `acta.control`) | · | inline | `checkpoints`, `events`, `jobs_state`, `lanes` | `RescheduleJobSpec` |
| `ResetJobState` | · | · | · | inline | `checkpoints`, `events`, `jobs_state`, `steps` | `ResetJobStateSpec` |
| `RestartJob` | `IJobs.RestartAsync` | `POST /jobs/{jobRef}/restart` (`restartJob`, `acta.control`) | `restart` | inline | `checkpoints`, `events`, `jobs_state`, `lanes`, `schedules_state`, `steps` | `RestartJobScheduleWaitSpec`, `RestartJobSpec` |
| `ResumeJob` | `IJobs.ResumeAsync` | `POST /jobs/{jobRef}/resume` (`resumeJob`, `acta.control`) | `resume` | inline | `events`, `jobs_state`, `lanes`, `schedules_state` | `ResumeJobSpec` |
| `UpdateJobInput` | `IJobs.UpdateInputAsync` | `PUT /jobs/{jobRef}/input` (`updateJobInput`, `acta.control`) | · | inline | `events`, `jobs`, `jobs_state` | `UpdateJobInputSpec` |

`IJobs.CallAsync` runs `EnqueueJob`, `EnqueueJobs`, `GetJob`, `GetJobResult`.

`IJobs.GetHandleAsync` runs `GetJobId`.

`IJobs.GetProgressOrDefaultAsync` runs `GetJobCheckpointValue`.

`IJobs.GetSignalValueOrDefaultAsync` runs `GetJobCheckpointValue`.

`IJobs.TryGetInputAsync` runs `GetJobInput`.

`IJobs.TryGetProgressAsync` runs `GetJobCheckpointValue`.

`IJobs.TryGetResultAsync` runs `GetJobResult`.

`IJobs.TryGetSignalValueAsync` runs `GetJobCheckpointValue`.

`IJobs.TryGetStepResultAsync` runs `GetJobStepResultOrDefault`.

`IJobs.TryGetVariableAsync` runs `GetJobVariableOrDefault`.

`IJobs.WaitAsync` runs `GetJob`, `GetJobId`, `GetJobResult`.

## Ledger

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `GetLedger` | `ILedger.GetAsync` | · | · | inline | · | `GetLedgerSpec` |
| `GetOverview` | `ILedger.GetOverviewAsync` | `GET /overview` (`getOverview`, `acta.read`) | · | inline | · | `GetOverviewSpec` |
| `ListEvents` | `ILedger.ListEventsAsync` | `GET /events` (`listEvents`, `acta.read`)<br>`GET /jobs/{jobRef}/events` (`listJobEvents`, `acta.read`)<br>`GET /definitions/{jobNamespace}/{jobName}/events` (`listDefinitionEvents`, `acta.read`) | `events` | inline | · | `ListEventsFilterMatrixSpec`, `ListEventsSpec`, `ListEventsSubjectSpec`, `ListEventsWorkerSpec` |
| `ListJobs` | `IJobs.ListAsync` | `GET /jobs` (`listJobs`, `acta.read`) | · | inline | · | `ListJobsFilterMatrixSpec`, `ListJobsSpec` |
| `ListLedgers` | `ILedger.ListAsync` | `GET /ledgers` (`listLedgers`, `acta.read`) | · | · | · | `ListLedgersSpec` |
| `RegisterLedger` | · | · | · | inline | `ledgers` | `RegisterLedgerSpec` |

## Locks

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `AcquireLock` | · | · | · | inline | `locks`, `sequences` | `AcquireLockSpec` |
| `AcquireLockSlot` | · | · | · | inline | `locks` | `AcquireLockSlotSpec` |
| `ReleaseLock` | · | · | · | inline | `locks` | `ReleaseLockSpec` |
| `ReserveRate` | · | · | · | routine | `locks` | `ReserveRateSpec` |

## Maintenance

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `PurgeExpiredAlerts` | · | · | · | inline | `alerts` | `PurgeExpiredAlertsSpec` |
| `PurgeExpiredEvents` | · | · | · | inline | `events` | `PurgeExpiredEventsSpec` |
| `PurgeExpiredJobs` | · | · | · | inline | `alerts`, `checkpoints`, `jobs`, `jobs_state`, `schedules`, `schedules_state`, `steps`, `tags` | `PurgeExpiredJobsRaceSpec`, `PurgeExpiredJobsRootSpec`, `PurgeExpiredJobsScheduleLockSpec`, `PurgeExpiredJobsSpec`, `PurgeExpiredJobsWalkSpec` |
| `PurgeExpiredLocks` | · | · | · | inline | `locks` | `PurgeExpiredLocksSpec` |
| `PurgeExpiredWorkers` | · | · | · | inline | `workers` | `PurgeExpiredWorkersSpec` |
| `PurgeOrphanedSchedules` | · | · | · | inline | `events`, `schedules`, `schedules_state` | `PurgeOrphanedSchedulesSpec` |
| `PurgeUnusedLanes` | · | · | · | inline | `lanes` | `PurgeUnusedLanesSpec` |

## Namespaces

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `GetNamespace` | `INamespaces.GetAsync` | `GET /namespaces/{jobNamespace}` (`getNamespace`, `acta.read`) | · | inline | · | `GetNamespaceSpec` |
| `ListNamespaces` | `INamespaces.ListAsync` | `GET /namespaces` (`listNamespaces`, `acta.read`) | · | inline | · | `ListNamespacesSpec` |
| `ResumeNamespace` | `INamespaces.ResumeAsync` | `POST /namespaces/{jobNamespace}/resume` (`resumeNamespace`, `acta.admin`) | · | inline | `events`, `namespaces` | `ResumeNamespaceSpec` |
| `SuspendNamespace` | `INamespaces.SuspendAsync` | `POST /namespaces/{jobNamespace}/suspend` (`suspendNamespace`, `acta.admin`) | · | inline | `events`, `namespaces` | `SuspendNamespaceReachSpec`, `SuspendNamespaceSpec` |
| `UpdateNamespace` | `INamespaces.UpdateAsync` | `PUT /namespaces/{jobNamespace}` (`updateNamespace`, `acta.admin`) | · | inline | `events`, `namespaces` | `UpdateNamespaceSpec` |

## Outbox

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `ClaimOutbox` | · | · | · | inline | · | `ClaimOutboxLeaseRecoverySpec`, `ClaimOutboxSpec` |
| `ConsumeOutboxSignal` | · | · | · | inline | `checkpoints`, `events` | `ConsumeOutboxSignalSpec` |
| `CountOutboxBacklog` | · | · | · | inline | · | `CountOutboxBacklogSpec` |
| `CountQuarantinedOutbox` | · | · | · | inline | · | `CountQuarantinedOutboxSpec` |
| `DiscardOutbox` | `IOutbox.DiscardAsync` | `POST /outbox/{jobNamespace}/discard` (`discardOutbox`, `acta.admin`) | · | · | · | `DiscardOutboxSpec` |
| `DiscardQuarantinedOutbox` | · | · | · | inline | · | `DiscardQuarantinedOutboxSpec` |
| `GetOutboxSignal` | · | · | · | inline | · | `GetOutboxSignalSpec` |
| `ListOutboxSources` | `IOutbox.ListSourcesAsync` | `GET /outbox/sources` (`listOutboxSources`, `acta.read`) | · | · | · | `ListOutboxSourcesSpec`, `ListOutboxSourcesStatusSpec` |
| `ListQuarantinedOutbox` | `IOutbox.ListQuarantinedAsync` | `GET /outbox/{jobNamespace}/quarantined` (`listQuarantinedOutbox`, `acta.read`) | · | · | · | `ListQuarantinedOutboxSpec` |
| `ListQuarantinedOutboxIds` | · | · | · | inline | · | `ListQuarantinedOutboxIdsSpec` |
| `ListQuarantinedOutboxRows` | · | · | · | inline | · | `ListQuarantinedOutboxRowsPagingSpec`, `ListQuarantinedOutboxRowsSpec` |
| `ParkOutboxSignal` | · | · | · | inline | `checkpoints` | `ParkOutboxSignalSpec` |
| `PlanOutboxSignal` | · | · | · | inline | `checkpoints` | `PlanOutboxSignalSpec` |
| `QuarantineOutbox` | · | · | · | inline | · | `QuarantineOutboxSpec` |
| `ReleaseClaimedOutbox` | · | · | · | inline | · | `ReleaseClaimedOutboxSpec` |
| `RemoveClaimedOutbox` | · | · | · | inline | · | `RemoveClaimedOutboxSpec` |
| `RequeueOutbox` | `IOutbox.RequeueAsync` | `POST /outbox/{jobNamespace}/requeue` (`requeueOutbox`, `acta.control`) | · | · | · | `RequeueOutboxSpec` |
| `RequeueQuarantinedOutbox` | · | · | · | inline | · | `RequeueQuarantinedOutboxSpec` |
| `RescheduleOutbox` | · | · | · | inline | · | `RescheduleOutboxSpec` |

## Schedules

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `AdmitScheduleFirings` | · | · | · | inline | `checkpoints`, `events`, `jobs`, `jobs_state`, `schedules`, `schedules_state` | `AdmitScheduleFiringsSpec` |
| `GetSchedule` | `ISchedules.GetAsync` | `GET /schedules/{jobNamespace}/{jobName}/{scheduleName}` (`getSchedule`, `acta.read`) | `schedule get` | inline | · | `GetScheduleSpec` |
| `GetScheduleHorizon` | · | · | · | inline | · | `GetScheduleHorizonSpec` |
| `GetScheduleTarget` | · | · | · | inline | · | `GetScheduleTargetSpec` |
| `GetScheduleUpsertTarget` | · | · | · | inline | · | `GetScheduleUpsertTargetSpec` |
| `ListDueSchedules` | · | · | · | inline | · | `ListDueSchedulesSpec` |
| `ListScheduleStates` | · | · | · | inline | · | `ListScheduleStatesSpec` |
| `ListSchedules` | `ISchedules.ListAsync` | `GET /schedules` (`listSchedules`, `acta.read`) | `schedule list` | inline | · | `ListSchedulesFilterMatrixSpec`, `ListSchedulesSpec` |
| `PauseSchedule` | `ISchedules.PauseAsync` | `POST /schedules/{jobNamespace}/{jobName}/{scheduleName}/pause` (`pauseSchedule`, `acta.control`) | · | inline | `events`, `jobs_state`, `schedules`, `schedules_state` | `PauseScheduleSpec` |
| `PreviewSchedule` | `ISchedules.PreviewAsync` | `GET /schedules/{jobNamespace}/{jobName}/{scheduleName}/preview` (`previewSchedule`, `acta.read`) | `schedule preview` | · | · | `PreviewScheduleSpec`, `PreviewScheduleSysNameSpec` |
| `RegisterSchedules` | · | · | · | inline | `events`, `jobs`, `jobs_state`, `schedules`, `schedules_state` | `RegisterSchedulesBoundsSpec`, `RegisterSchedulesCursorSpec`, `RegisterSchedulesNoteSpec`, `RegisterSchedulesPerOccurrenceSpec`, `RegisterSchedulesSpec` |
| `RemoveSchedule` | `ISchedules.RemoveAsync` | `DELETE /schedules/{jobNamespace}/{jobName}/{scheduleName}` (`removeSchedule`, `acta.control`) | `schedule remove` | inline | `events`, `schedules`, `schedules_state` | `RemoveScheduleSpec` |
| `ResumeSchedule` | `ISchedules.ResumeAsync` | `POST /schedules/{jobNamespace}/{jobName}/{scheduleName}/resume` (`resumeSchedule`, `acta.control`) | · | inline | `events`, `jobs_state`, `schedules`, `schedules_state` | `ResumeScheduleSpec` |
| `TriggerSchedule` | `ISchedules.TriggerAsync` | `POST /schedules/{jobNamespace}/{jobName}/{scheduleName}/trigger` (`triggerSchedule`, `acta.control`) | `schedule trigger` | inline | `checkpoints`, `events`, `jobs_state` | `TriggerScheduleSpec` |
| `UpsertSchedule` | `ISchedules.UpsertAsync` | `PUT /schedules/{jobNamespace}/{jobName}/{scheduleName}` (`upsertSchedule`, `acta.control`) | `schedule upsert` | inline | `events`, `jobs`, `jobs_state`, `schedules`, `schedules_state` | `UpsertScheduleRuntimeSpec`, `UpsertScheduleSpec` |

`ISchedules.PreviewFromAsync` runs `PreviewSchedule`.

## Schema

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `AcquireSchemaLock` | · | · | · | inline | · | `AcquireSchemaLockSpec` |
| `EnsureMigrations` | · | · | · | inline | · | `EnsureMigrationsSpec` |
| `GetOutboxTable` | · | · | · | inline | · | `GetOutboxTableSpec` |
| `ListAppliedMigrations` | · | · | · | inline | · | `ListAppliedMigrationsSpec` |

## Sequences

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `EnsureSequence` | `ISequences.EnsureAsync` | · | `sequence ensure` | inline | `sequences` | `EnsureSequenceSpec` |
| `GetCurrentSequence` | `ISequences.GetCurrentAsync` | · | `sequence get` | inline | · | `GetCurrentSequenceSpec` |
| `ListSequences` | `ISequences.ListAsync` | · | `sequence list` | inline | · | `ListSequencesSpec` |
| `NextSequence` | `ISequences.NextAsync` | · | · | inline | `sequences` | `NextSequenceSpec`, `NextSequenceStepSpec` |

## Signals

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `ClearJobSignal` | `IJobs.ClearSignalAsync` | `DELETE /jobs/{jobRef}/signals/{signalName}` (`clearJobSignal`, `acta.control`) | `clear-signal` | inline | `checkpoints`, `events` | `ClearJobSignalSpec` |
| `RaiseJobSignal` | `IJobs.RaiseSignalAsync` | `POST /jobs/{jobRef}/signals/{signalName}` (`raiseJobSignal`, `acta.control`) | `signal` | routine | `checkpoints`, `events`, `jobs_state` | `RaiseJobSignalSpec` |
| `WaitJobSignal` | · | · | · | routine | `checkpoints`, `events` | `WaitJobSignalSpec` |

## Tags

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `GetTagTarget` | · | · | · | · | · | `GetTagTargetSpec` |
| `ListTags` | `ITags.ListAsync` | `GET /definitions/{jobNamespace}/{jobName}/tags` (`listDefinitionTags`, `acta.read`)<br>`GET /jobs/{jobRef}/tags` (`listJobTags`, `acta.read`)<br>`GET /namespaces/{jobNamespace}/tags` (`listNamespaceTags`, `acta.read`)<br>`GET /tenants/{tenantName}/tags` (`listTenantTags`, `acta.read`) | · | inline | · | `ListTagsSpec` |
| `RemoveTag` | `ITags.RemoveAsync` | `DELETE /definitions/{jobNamespace}/{jobName}/tags/{tagName}` (`removeDefinitionTag`, `acta.admin`)<br>`DELETE /jobs/{jobRef}/tags/{tagName}` (`removeJobTag`, `acta.control`)<br>`DELETE /namespaces/{jobNamespace}/tags/{tagName}` (`removeNamespaceTag`, `acta.admin`)<br>`DELETE /tenants/{tenantName}/tags/{tagName}` (`removeTenantTag`, `acta.admin`) | · | inline | `tags` | `RemoveTagSpec` |
| `ReplaceTags` | `ITags.ReplaceAsync` | · | · | inline | `tags` | `ReplaceTagsSpec` |
| `UpsertTag` | `ITags.UpsertAsync` | `PUT /definitions/{jobNamespace}/{jobName}/tags/{tagName}` (`upsertDefinitionTag`, `acta.admin`)<br>`PUT /jobs/{jobRef}/tags/{tagName}` (`upsertJobTag`, `acta.control`)<br>`PUT /namespaces/{jobNamespace}/tags/{tagName}` (`upsertNamespaceTag`, `acta.admin`)<br>`PUT /tenants/{tenantName}/tags/{tagName}` (`upsertTenantTag`, `acta.admin`) | · | inline | `tags` | `UpsertTagSpec` |

## Tenants

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `GetTenant` | `ITenants.GetAsync` | `GET /tenants/{tenantName}` (`getTenant`, `acta.read`) | · | inline | · | `GetTenantSpec` |
| `GetTenantName` | · | · | · | inline | · | `GetTenantNameSpec` |
| `ListTenants` | `ITenants.ListAsync` | `GET /tenants` (`listTenants`, `acta.read`) | · | inline | · | `ListTenantsSpec` |
| `RegisterTenant` | `ITenants.RegisterAsync` | `POST /tenants` (`registerTenant`, `acta.admin`) | · | inline | `tenants` | `RegisterTenantSpec` |
| `ResumeTenant` | `ITenants.ResumeAsync` | `POST /tenants/{tenantName}/resume` (`resumeTenant`, `acta.admin`) | · | inline | `events`, `schedules_state`, `tenants` | `ResumeTenantSpec` |
| `SuspendTenant` | `ITenants.SuspendAsync` | `POST /tenants/{tenantName}/suspend` (`suspendTenant`, `acta.admin`) | · | inline | `events`, `schedules_state`, `tenants` | `SuspendTenantSpec` |
| `UpdateTenant` | `ITenants.UpdateAsync` | `PUT /tenants/{tenantName}` (`updateTenant`, `acta.admin`) | · | inline | `events`, `tenants` | `UpdateTenantSpec` |

## Workers

| Operation | Facade | HTTP | CLI | SQL | Writes | Specs |
| --- | --- | --- | --- | --- | --- | --- |
| `ExtendJobLease` | · | · | · | inline | `jobs_state` | `ExtendJobLeaseSpec` |
| `ExtendWorkerLeases` | · | · | · | routine | `events`, `jobs_state`, `locks`, `namespaces`, `workers` | `ExtendWorkerLeasesRaceSpec`, `ExtendWorkerLeasesReviveSpec`, `ExtendWorkerLeasesSpec` |
| `GetWorker` | `IWorkers.GetAsync` | `GET /workers/{workerRef}` (`getWorker`, `acta.read`) | · | inline | · | `GetWorkerSpec` |
| `ListWorkers` | `IWorkers.ListAsync` | `GET /workers` (`listWorkers`, `acta.read`) | · | inline | · | `ListWorkersFilterMatrixSpec`, `ListWorkersSpec`, `ListWorkersStaleSpec` |
| `MarkDeadWorkers` | · | · | · | inline | `events`, `workers` | `MarkDeadWorkersSpec` |
| `ReleaseGoneWorkers` | · | · | · | inline | `events`, `jobs_state`, `locks`, `workers` | `ReleaseGoneWorkersSpec` |
| `StartWorker` | · | · | · | inline | `events`, `workers` | `StartWorkerIdAllocationSpec`, `StartWorkerSpec` |
| `StopWorker` | · | · | · | inline | `events`, `workers` | `StopWorkerSpec` |

