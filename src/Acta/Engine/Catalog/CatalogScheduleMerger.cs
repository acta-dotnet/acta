using System.Collections.Immutable;
using Cronos;

namespace Acta;

/// <summary>
/// Resolves code-first schedules declared on <see cref="IWorkerBuilder"/> against a worker's user manifest descriptors
/// and folds them onto each target <see cref="JobDescriptor.Schedules"/> before catalog validation runs.
/// </summary>
internal static class CatalogScheduleMerger
{
    /// <summary>
    /// Merges <paramref name="declarations"/> into <paramref name="descriptors"/>, targeting only non-system jobs from
    /// this worker's manifest. Fails fast when a target job name or input type is missing or ambiguous, or when a
    /// schedule name collides with an existing <c>[Schedule]</c> attribute or another <c>AddSchedule</c> call on the
    /// same job.
    /// </summary>
    internal static ImmutableArray<JobDescriptor> Merge(
        string namespaceName,
        ImmutableArray<JobDescriptor> descriptors,
        IReadOnlyList<WorkerScheduleDeclaration>? declarations
    )
    {
        if (declarations is null || declarations.Count == 0)
        {
            return descriptors;
        }

        // System jobs (`sys.*`) are framework-owned and cannot be targeted by user AddSchedule registrations.
        var userIndices = new List<int>(descriptors.Length);
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < descriptors.Length; i++)
        {
            var name = descriptors[i].JobName;
            if (NameSyntax.StartsWithSystemPrefix(name))
            {
                continue;
            }

            userIndices.Add(i);
            byName[name] = i;
        }

        var addedByIndex = new Dictionary<int, List<ScheduleDescriptor>>();
        foreach (var declaration in declarations)
        {
            int targetIndex;
            if (declaration.JobName is { } jobName)
            {
                if (!byName.TryGetValue(jobName, out targetIndex))
                {
                    throw new InvalidOperationException(
                        $"Worker namespace '{namespaceName}' declares schedule '{declaration.ScheduleName}' for job "
                            + $"'{jobName}', which is not in this worker's manifest."
                    );
                }
            }
            else if (declaration.InputType is { } inputType)
            {
                List<int>? matches = null;
                foreach (var index in userIndices)
                {
                    if (descriptors[index].InputType == inputType)
                    {
                        (matches ??= []).Add(index);
                    }
                }

                if (matches is null)
                {
                    throw new InvalidOperationException(
                        $"Worker namespace '{namespaceName}' declares schedule '{declaration.ScheduleName}' for input "
                            + $"type '{inputType.FullName}', which matches no job in this worker's manifest."
                    );
                }

                if (matches.Count > 1)
                {
                    var matchingNames = string.Join(", ", matches.Select(i => $"'{descriptors[i].JobName}'"));
                    throw new InvalidOperationException(
                        $"Worker namespace '{namespaceName}' declares schedule '{declaration.ScheduleName}' for input "
                            + $"type '{inputType.FullName}', which matches multiple jobs ({matchingNames}); use the "
                            + "job-name overload AddSchedule(jobName, ...)."
                    );
                }

                targetIndex = matches[0];
            }
            else
            {
                throw new InvalidOperationException(
                    $"Worker namespace '{namespaceName}' schedule '{declaration.ScheduleName}' specifies neither a job name nor an input type."
                );
            }

            var descriptor = descriptors[targetIndex];
            if (!addedByIndex.TryGetValue(targetIndex, out var added))
            {
                added = [];
                addedByIndex[targetIndex] = added;
            }

            var duplicate =
                (
                    !descriptor.Schedules.IsDefaultOrEmpty
                    && descriptor.Schedules.Any(s => string.Equals(s.ScheduleName, declaration.ScheduleName, StringComparison.Ordinal))
                ) || added.Any(s => string.Equals(s.ScheduleName, declaration.ScheduleName, StringComparison.Ordinal));
            if (duplicate)
            {
                throw new InvalidOperationException(
                    $"Job '{descriptor.JobName}' in namespace '{namespaceName}' declares duplicate schedule "
                        + $"'{declaration.ScheduleName}'. Schedule names must be unique per job across [Schedule] "
                        + "attributes and AddSchedule registrations."
                );
            }

            added.Add(declaration.ToDescriptor(descriptor.JobName));
        }

        var builder = descriptors.ToBuilder();
        foreach (var (index, added) in addedByIndex)
        {
            var existing = builder[index].Schedules;
            builder[index] = builder[index] with { Schedules = existing.IsDefaultOrEmpty ? [.. added] : [.. existing, .. added] };
        }

        return builder.MoveToImmutable();
    }

    /// <summary>
    /// Validates every declared schedule (from <c>[Schedule]</c>, <c>IWorkerBuilder.AddSchedule</c>, or a hand-built
    /// descriptor): lane exclusivity, default-input constructibility, enum families, capacity, expiry pairing, and
    /// cron/interval syntax.
    /// </summary>
    internal static void ValidateDeclarations(ImmutableArray<JobDescriptor> descriptors)
    {
        foreach (var descriptor in descriptors)
        {
            if (descriptor.Schedules.IsDefaultOrEmpty)
            {
                continue;
            }

            if (descriptor.Lane is not null)
            {
                throw new InvalidOperationException(
                    $"Job '{descriptor.JobName}' declares Lane '{descriptor.Lane}' together with a schedule. "
                        + "Scheduled jobs run on the default lane; remove the lane or the schedule."
                );
            }

            if (!descriptor.InputPayloadFormat.IsNone && (descriptor.CreateDefaultInput is null || descriptor.SerializeInput is null))
            {
                throw new InvalidOperationException(
                    $"Job '{descriptor.JobName}' declares a schedule, but its input type '{descriptor.InputType.FullName}' "
                        + "cannot be default-constructed (no accessible parameterless constructor, unsatisfied required "
                        + "members, or multi-parameter argument signature). Give the input type a parameterless constructor "
                        + "or use a zero-input handler."
                );
            }

            foreach (var schedule in descriptor.Schedules)
            {
                RequireKnown(descriptor, schedule, nameof(ScheduleDescriptor.ExpressionKind), schedule.ExpressionKind);
                RequireKnown(descriptor, schedule, nameof(ScheduleDescriptor.MisfireStrategy), schedule.MisfireStrategy);
                RequireKnown(descriptor, schedule, nameof(ScheduleDescriptor.FullBehavior), schedule.FullBehavior);
                if (schedule.MaxOutstanding < 1)
                {
                    throw new InvalidOperationException(
                        $"Job '{descriptor.JobName}' schedule '{schedule.ScheduleName}' declares MaxOutstanding "
                            + $"{schedule.MaxOutstanding}, which must be at least 1."
                    );
                }
                if (schedule.MaxOutstanding != 1 && descriptor.ScheduledDelivery == ScheduledDeliveryCode.Permanent)
                {
                    throw new InvalidOperationException(
                        $"Job '{descriptor.JobName}' schedule '{schedule.ScheduleName}' declares MaxOutstanding "
                            + $"{schedule.MaxOutstanding}, which requires ScheduledDelivery = ScheduledDeliveryCode.PerOccurrence "
                            + "(permanent delivery allows only MaxOutstanding = 1)."
                    );
                }
                // Without an expiry the action is not stored, so only a schedule that expires must name one.
                if (schedule.ExpireAfterSeconds is { } expireAfter)
                {
                    if (expireAfter <= 0)
                    {
                        throw new InvalidOperationException(
                            $"Job '{descriptor.JobName}' schedule '{schedule.ScheduleName}' declares ExpireAfterSeconds "
                                + $"{expireAfter}, which must be positive."
                        );
                    }

                    RequireKnown(descriptor, schedule, nameof(ScheduleDescriptor.ExpireAction), schedule.ExpireAction);
                }
                else if (schedule.ExpireAction != ScheduleExpireActionCode.Unspecified)
                {
                    throw new InvalidOperationException(
                        $"Job '{descriptor.JobName}' schedule '{schedule.ScheduleName}' declares ExpireAction "
                            + $"{schedule.ExpireAction} without ExpireAfterSeconds."
                    );
                }

                if (schedule.ExpressionKind == ScheduleExpressionKindCode.Interval)
                {
                    TimeSpan span;
                    try
                    {
                        span = NextOccurrenceCalculator.ParseInterval(schedule.Expression);
                    }
                    catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
                    {
                        throw new InvalidOperationException(
                            $"Job '{descriptor.JobName}' schedule '{schedule.ScheduleName}' declares the interval "
                                + $"'{schedule.Expression}', which does not parse: {ex.Message}",
                            ex
                        );
                    }

                    if (span < TimeSpan.FromSeconds(1))
                    {
                        throw new InvalidOperationException(
                            $"Job '{descriptor.JobName}' schedule '{schedule.ScheduleName}' declares the interval "
                                + $"'{schedule.Expression}', which must be at least 1 second."
                        );
                    }
                }
                else if (schedule.ExpressionKind == ScheduleExpressionKindCode.Cron)
                {
                    try
                    {
                        _ = NextOccurrenceCalculator.ParseCron(schedule.Expression);
                    }
                    catch (CronFormatException ex)
                    {
                        throw new InvalidOperationException(
                            $"Job '{descriptor.JobName}' schedule '{schedule.ScheduleName}' declares the cron "
                                + $"'{schedule.Expression}', which does not parse: {ex.Message}",
                            ex
                        );
                    }
                }
            }
        }

        static void RequireKnown<T>(JobDescriptor descriptor, ScheduleDescriptor schedule, string member, T code)
            where T : struct, Enum
        {
            if (!code.IsSpecified)
            {
                throw new InvalidOperationException(
                    $"Job '{descriptor.JobName}' schedule '{schedule.ScheduleName}' declares {member} {code}, which is "
                        + $"no {typeof(T).Name} a schedule can run under."
                );
            }
        }
    }
}
