using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// Validates <see cref="JobsOptions"/> at host startup (paired with <c>ValidateOnStart</c>) so a deployment cannot
/// boot with a dangerous configuration. Beyond the per-knob and retention checks it enforces the coordination
/// relationships between the lease window, the heartbeat cadence, and the dead-worker timeout: a lease at or below
/// twice the heartbeat lets a live worker's own jobs be reclaimed and re-executed mid-run, and a dead-after below the
/// lease retires a worker whose leases just lapsed but might still recover. Violations are aggregated, so one boot
/// surfaces every misconfiguration at once.
/// </summary>
internal sealed class JobsOptionsValidator : IValidateOptions<JobsOptions>
{
    public ValidateOptionsResult Validate(string? name, JobsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();

        CheckRetention(options, failures);
        CheckLowerBounds(options, failures);
        CheckCoordination(options, failures);
        CheckUpperBounds(options, failures);
        CheckDefinedValues(options, failures);

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>
    /// The retention window: whole hours from an hour to 24,855 days, the longest a definition's <c>retention_seconds</c>
    /// holds as int seconds.
    /// </summary>
    private static void CheckRetention(JobsOptions options, List<string> failures)
    {
        // A value off the hour is rejected rather than rounded, because either direction silently moves a destructive
        // boundary the operator wrote down in their own units.
        Fail(
            failures,
            options.Retention < TimeSpan.FromHours(1)
                || options.Retention > TimeSpan.FromDays(24_855)
                || options.Retention.Ticks % TimeSpan.TicksPerHour != 0,
            "JobsOptions.Retention must be a whole number of hours from 1 hour to 24855 days: retention is destructive, "
                + "and a definition stores it in int seconds."
        );
    }

    /// <summary>The per-knob floors of the claim loop, the executors, payloads, and alert delivery.</summary>
    private static void CheckLowerBounds(JobsOptions options, List<string> failures)
    {
        var adv = options.Advanced;
        Fail(
            failures,
            adv.SafetyPollInterval < TimeSpan.FromMilliseconds(100),
            "JobsOptions.Advanced.SafetyPollInterval must be >= 100ms: it is the idle claim loop's DB-traffic bound."
        );
        Fail(
            failures,
            options.MinPollFloor <= TimeSpan.Zero || options.MinPollFloor > adv.SafetyPollInterval,
            "JobsOptions.MinPollFloor must be > 0 and <= Advanced.SafetyPollInterval: it is the anti-spin clamp on idle sleep."
        );
        Fail(
            failures,
            options.ClaimIdleJitterMax < TimeSpan.Zero || options.ClaimIdleJitterMax > TimeSpan.FromSeconds(1),
            "JobsOptions.ClaimIdleJitterMax must be between 0 and 1s."
        );
        Fail(
            failures,
            options.MaxConcurrentExecutors < 1,
            "JobsOptions.MaxConcurrentExecutors must be >= 1: a worker with no executors claims nothing."
        );
        Fail(
            failures,
            options.MinConcurrentExecutors < 1,
            "JobsOptions.MinConcurrentExecutors must be >= 1: a worker with no executors claims nothing."
        );
        Fail(failures, options.RetirePassSize < 1, "JobsOptions.RetirePassSize must be >= 1: a retire pass of no jobs cancels none.");
        Fail(
            failures,
            options.ConcurrencyKeyBounceDelaySeconds < 0,
            "JobsOptions.ConcurrencyKeyBounceDelaySeconds must be >= 0: it is the re-arm delay for a keyed job whose key lock is held."
        );
        Fail(
            failures,
            adv.MaxInlinePayloadBytes < 1,
            "JobsOptions.Advanced.MaxInlinePayloadBytes must be >= 1: it is the hard cap on inline payload size."
        );
        Fail(
            failures,
            adv.PrefetchSlots < 0,
            "JobsOptions.Advanced.PrefetchSlots must be >= 0: set 0 to disable speculative prefetch beyond free executors."
        );
        Fail(
            failures,
            options.AlertDeliveryMaxRetries < 1,
            "JobsOptions.AlertDeliveryMaxRetries must be >= 1: at least one delivery attempt must be allowed."
        );
        Fail(
            failures,
            options.AlertFailureThreshold < 1,
            "JobsOptions.AlertFailureThreshold must be >= 1: it is the failure count that escalates severity."
        );
        Fail(
            failures,
            options.AlertReminderInterval <= TimeSpan.Zero,
            "JobsOptions.AlertReminderInterval must be > 0: it is the re-notification spacing for an unresolved alert."
        );
    }

    /// <summary>The lease, heartbeat, and dead-worker windows, alone and against each other.</summary>
    private static void CheckCoordination(JobsOptions options, List<string> failures)
    {
        // Coordination invariants. Each base value must be positive on its own before the cross-field
        // relationships are meaningful, so the relationship checks run only once the bases are valid to
        // avoid drowning the real cause in derived noise.
        // The three relationship rules below cannot fail for a deployment, because the lease and the
        // dead-worker window derive from the heartbeat at 4x and 7x. They are not dead: they guard the
        // internal decoupling the benchmark and the drain specs use, which is the only way the triple
        // can be set out of proportion. Deleting them would remove the check exactly where it still
        // applies.
        var adv = options.Advanced;
        var leaseTtl = TimeSpan.FromSeconds(adv.LeaseTtlSeconds);
        var heartbeat = adv.HeartbeatInterval;
        var leaseValid = adv.LeaseTtlSeconds > 0;
        var heartbeatValid = heartbeat > TimeSpan.Zero;

        Fail(
            failures,
            !leaseValid,
            "JobsOptions.Advanced.HeartbeatInterval must be at least 250 ms: the lease window, LeaseTtl, is four heartbeats in whole seconds and must be at least one."
        );
        Fail(failures, !heartbeatValid, "JobsOptions.Advanced.HeartbeatInterval must be > 0: it is the lease-refresh cadence.");
        Fail(
            failures,
            adv.WorkerDeadAfter <= TimeSpan.Zero,
            "JobsOptions.Advanced.WorkerDeadAfter must be > 0: it is the no-heartbeat window before a worker is marked Dead."
        );
        Fail(
            failures,
            leaseValid && heartbeatValid && leaseTtl < heartbeat * 2,
            "JobsOptions.Advanced.LeaseTtl must be >= 2x HeartbeatInterval: a lease at or below twice the heartbeat reclaims a live worker's own jobs mid-run (double execution); 4x is the recommended margin."
        );
        Fail(
            failures,
            heartbeatValid && adv.WorkerDeadAfter < heartbeat * 3,
            "JobsOptions.Advanced.WorkerDeadAfter must be >= 3x HeartbeatInterval: a smaller window retires a worker that has only missed a beat or two."
        );
        Fail(
            failures,
            leaseValid && adv.WorkerDeadAfter > TimeSpan.Zero && adv.WorkerDeadAfter <= leaseTtl,
            "JobsOptions.Advanced.WorkerDeadAfter must be > LeaseTtl: a worker whose leases just lapsed must not be retired while it might still recover."
        );
    }

    /// <summary>The plausibility ceilings on every sized knob.</summary>
    private static void CheckUpperBounds(JobsOptions options, List<string> failures)
    {
        // Upper bounds. Generous plausibility ceilings, not policy: they catch unit mistakes
        // (milliseconds bound where seconds were meant, ticks, ms-vs-days) before a huge value
        // overflows an int-second conversion or parks data for decades.
        var adv = options.Advanced;
        Fail(
            failures,
            adv.SafetyPollInterval > TimeSpan.FromHours(1),
            "JobsOptions.Advanced.SafetyPollInterval must be <= 1h: it bounds discovery of work with no delivered wake."
        );
        Fail(failures, options.MaxConcurrentExecutors > 1024, "JobsOptions.MaxConcurrentExecutors must be <= 1024.");
        Fail(failures, options.MinConcurrentExecutors > 1024, "JobsOptions.MinConcurrentExecutors must be <= 1024.");
        Fail(
            failures,
            options.ConcurrencyKeyBounceDelaySeconds > 3600,
            "JobsOptions.ConcurrencyKeyBounceDelaySeconds must be <= 3600 (1 hour)."
        );
        Fail(
            failures,
            adv.MaxInlinePayloadBytes > 256 * 1024 * 1024,
            "JobsOptions.Advanced.MaxInlinePayloadBytes must be <= 256 MB: larger payloads belong behind a blob reference."
        );
        Fail(
            failures,
            adv.PrefetchSlots > 64,
            "JobsOptions.Advanced.PrefetchSlots must be <= 64: higher prefetch increases unstarted attempts exposed on crash."
        );

        // The heartbeat cap is the lease-day ceiling seen from the derived side; the message names
        // the knob a deployment can actually assign.
        Fail(
            failures,
            adv.HeartbeatInterval > TimeSpan.FromHours(6),
            "JobsOptions.Advanced.HeartbeatInterval must be <= 6 hours: the lease window derives from it at 4x and is capped at one day."
        );
        Fail(
            failures,
            adv.LeaseTtlSeconds > 86_400,
            "JobsOptions.Advanced.LeaseTtl must be <= 86400 seconds (1 day): long-running handlers stay alive through heartbeating, not a giant lease."
        );
        Fail(failures, adv.WorkerDeadAfter > TimeSpan.FromDays(30), "JobsOptions.Advanced.WorkerDeadAfter must be <= 30 days.");
    }

    /// <summary>The enum knobs hold a defined member.</summary>
    private static void CheckDefinedValues(JobsOptions options, List<string> failures)
    {
        // Config binding accepts any numeric literal for an enum; an undefined value would otherwise
        // flow into switches as a silent no-match.
        Fail(
            failures,
            !Enum.IsDefined(options.AlertChannelValidationMode),
            $"JobsOptions.AlertChannelValidationMode has undefined value {(byte)options.AlertChannelValidationMode}."
        );
        Fail(
            failures,
            options.ContractDriftMode == ContractDriftMode.Unspecified || !Enum.IsDefined(options.ContractDriftMode),
            $"JobsOptions.ContractDriftMode has invalid value {(byte)options.ContractDriftMode} (use Warn or Fail)."
        );
    }

    private static void Fail(List<string> failures, bool failed, string message)
    {
        if (failed)
        {
            failures.Add(message);
        }
    }
}
