using System.Text;

namespace Acta;

internal sealed partial class CliCommandRunner
{
    private async Task<int> RunScheduleAsync(CliCommand command, CancellationToken ct)
    {
        ledgers?.Check(await jobs.Ledger.GetAsync(ct));

        var opts = command.Schedule ?? new CliScheduleOptions();
        var actor = command.Actor ?? Environment.UserName;

        try
        {
            switch (command.Verb)
            {
                case CliVerb.ScheduleList:
                {
                    var page = await jobs.Schedules.ListAsync(
                        new ListSchedulesQuery(
                            JobNamespace: command.Namespace,
                            JobName: opts.JobName,
                            LiveOnly: !opts.All,
                            PageSize: command.Take,
                            Cursor: command.Cursor,
                            Origin: opts.Origin,
                            TenantName: opts.TenantName
                        ),
                        ct
                    );
                    CliOutput.WriteScheduleList(output, page, command.Json);
                    return ExitOk;
                }
                case CliVerb.ScheduleGet:
                {
                    if (!TryParseScheduleLookup(command.Target!, out var target, out var pathError))
                    {
                        await error.WriteLineAsync(pathError);
                        return ExitUsage;
                    }

                    var detail = await jobs.Schedules.GetAsync(target, ct);
                    if (detail is null)
                    {
                        return await ScheduleNotFoundAsync(target);
                    }

                    CliOutput.WriteScheduleDetail(output, detail, command.Json);
                    return ExitOk;
                }
                case CliVerb.ScheduleUpsert:
                {
                    if (!TryParseScheduleLookup(command.Target!, out var target, out var pathError))
                    {
                        await error.WriteLineAsync(pathError);
                        return ExitUsage;
                    }

                    JobPayload? input = null;
                    if (opts.InputJson is { } rawJson)
                    {
                        var maxDepth = JobPayload.MaxJsonDepth(serializers);
                        input = JobPayload.CopyBytes(JobPayloadFormat.Json, Encoding.UTF8.GetBytes(rawJson), maxDepth);
                    }

                    var request = new UpsertScheduleRequest(
                        Expression: opts.Expression,
                        Calendar: opts.Calendar,
                        TimeZoneId: opts.TimeZoneId,
                        MisfireStrategy: opts.MisfireStrategy,
                        MaxOutstanding: opts.MaxOutstanding,
                        FullBehavior: opts.FullBehavior,
                        ExpireAfter: opts.ExpireAfter,
                        ExpireAction: opts.ExpireAction,
                        Availability: opts.Availability,
                        StartAtUtc: opts.StartAtUtc,
                        EndBeforeUtc: opts.EndBeforeUtc,
                        Description: opts.Description,
                        TenantName: opts.TenantName,
                        Input: input,
                        ReasonMessage: command.Reason
                    );
                    var result = await jobs.As(actor).Schedules.UpsertAsync(target, request, ct);
                    CliOutput.WriteScheduleUpsert(output, target, result, command.Json);
                    return ExitCode(result.Action);
                }
                case CliVerb.ScheduleRemove:
                {
                    if (!TryParseScheduleLookup(command.Target!, out var target, out var pathError))
                    {
                        await error.WriteLineAsync(pathError);
                        return ExitUsage;
                    }

                    var result = await jobs.As(actor).Schedules.RemoveAsync(target, command.Reason, ct);
                    CliOutput.WriteScheduleRemove(output, target, result, command.Json);
                    return ExitCode(result.Action);
                }
                case CliVerb.ScheduleTrigger:
                {
                    if (!TryParseScheduleLookup(command.Target!, out var target, out var pathError))
                    {
                        await error.WriteLineAsync(pathError);
                        return ExitUsage;
                    }

                    var result = await jobs.As(actor).Schedules.TriggerAsync(target, command.Reason, ct);
                    CliOutput.WriteScheduleTrigger(output, target, result, command.Json);
                    return ExitCode(result.Action);
                }
                case CliVerb.SchedulePreview:
                {
                    if (!TryParseScheduleLookup(command.Target!, out var target, out var pathError))
                    {
                        await error.WriteLineAsync(pathError);
                        return ExitUsage;
                    }

                    var preview = opts.FromUtc is { } from
                        ? await jobs.Schedules.PreviewFromAsync(target, from, opts.Count, ct)
                        : await jobs.Schedules.PreviewAsync(target, opts.Count, ct);
                    if (preview is null)
                    {
                        return await ScheduleNotFoundAsync(target);
                    }

                    CliOutput.WriteSchedulePreview(output, target, preview, opts.FromUtc, command.Json);
                    return ExitOk;
                }
                default:
                    return ExitUsage;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidQueryException or InvalidPageCursorException)
        {
            await error.WriteLineAsync(ex.Message);
            return ExitUsage;
        }
    }

    private async Task<int> ScheduleNotFoundAsync(ScheduleLookup target)
    {
        await error.WriteLineAsync($"schedule '{target.JobNamespace}/{target.JobName}/{target.ScheduleName}' not found.");
        return ExitNotFound;
    }

    private static bool TryParseScheduleLookup(string raw, out ScheduleLookup lookup, out string? error)
    {
        if (!CliScheduleParser.TrySplitSchedulePath(raw, out var ns, out var job, out var name))
        {
            lookup = default!;
            error = $"'{raw}' is not a valid schedule path. Expected '<namespace>/<job>/<schedule>'.";
            return false;
        }

        lookup = new ScheduleLookup(ns, job, name);
        error = null;
        return true;
    }
}
