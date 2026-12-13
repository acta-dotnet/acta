using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Acta;

/// <summary>
/// The deliver phase of <c>sys.alerts</c>: for each row due in the firing namespace it resolves the channel and its
/// transport, sends or suppresses, and settles the row against the version it carried at selection on the pass's
/// settlement clock, at least once, so a crash after the send may resend. One batch settled per invocation, never a drain:
/// ten thousand webhooks in one tick would turn protecting the database into an outage on the operator's own channel.
/// Each send has a limit, a channel that misses it is not asked again in the pass, and the pass has a budget, so an
/// endpoint that never answers costs a pass one limit however many alerts it has queued.
/// </summary>
internal sealed class AlertDelivery(
    AlertsOperations alerts,
    AlertChannelRegistry channels,
    AlertTransportRegistry transports,
    int maxDeliveryRetries,
    TimeSpan reminderInterval,
    ILogger log
)
{
    internal const int DeliverBatchSize = 256;

    /// <summary>
    /// Delivery retry curve, independent of any job's backoff policy. 30s to 1h, doubling, 10%
    /// jitter (the ranged-expression defaults) - parsed once from the same DSL every definition uses.
    /// </summary>
    private static readonly Backoff RetryBackoff = Backoff.Parse("30s..1h");

    internal async Task DeliverAsync(
        JobContext ctx,
        AlertsCursor cursor,
        AlertSettlementClock settlement,
        AlertDeliveryBudget budget,
        CancellationToken ct
    )
    {
        var elapsed = Stopwatch.StartNew();
        HashSet<string>? unanswered = null;
        var settled = 0;
        DeliverableAlert? last = null;
        do
        {
            var due = (await alerts.ListDeliverableAlertsAsync(ctx.NamespaceId, DeliverBatchSize, cursor, last, ct)).Alerts;
            foreach (var a in due)
            {
                if (settled == DeliverBatchSize)
                {
                    return;
                }

                // A pass that spent its budget leaves the rest due for the next one, a minute on.
                if (elapsed.Elapsed >= budget.Pass)
                {
                    if (log.IsEnabled(LogLevel.Warning))
                    {
                        ActaLog.AlertDeliveryStoppedAtBudget(log, ctx.JobNamespace, elapsed.ElapsedMilliseconds);
                    }

                    return;
                }

                var channel = channels.Resolve(ctx.JobNamespace, a.ChannelName);
                var transport = channel is null ? null : transports.Resolve(channel.TransportKind);
                var decision = Decide(a, channel, transport);

                switch (decision)
                {
                    case AlertChannelVerdict.MissingChannel:
                    case AlertChannelVerdict.MissingTransport:
                        LogFailedDecision(ctx, a, channel, decision);
                        await SettleAsync(a, AlertSendStatus.Permanent, settlement, ct);
                        settled++;
                        continue;

                    case AlertChannelVerdict.DisabledChannel:
                    case AlertChannelVerdict.BelowMinSeverity:
                        LogSuppressedDecision(ctx, a, channel!, decision);
                        await SuppressAsync(a, ct);
                        settled++;
                        continue;
                }

                // A channel that missed its limit once is not asked again this pass: its other alerts stay due, uncharged,
                // and the alerts of every other channel are reached.
                if (unanswered?.Contains(channel!.Name) == true)
                {
                    continue;
                }

                var (outcome, answered) = await SendAsync(ctx, a, channel!, transport!, budget.Send, ct);
                if (!answered)
                {
                    (unanswered ??= new HashSet<string>(StringComparer.Ordinal)).Add(channel!.Name);
                }

                await SettleAsync(a, outcome, settlement, ct);
                settled++;
            }

            // The alerts a pass left due are the oldest, so the next pass reads them first: a full page that settled less
            // than a page is followed by the page after it, or a backlog on one dead channel would hide every other's.
            last = due.Count == DeliverBatchSize ? due[^1] : null;
        } while (last is not null && settled < DeliverBatchSize);
    }

    internal static AlertChannelVerdict Decide(DeliverableAlert alert, AlertChannelDeclaration? channel, IAlertTransport? transport) =>
        channel is null ? AlertChannelVerdict.MissingChannel
        : !channel.Enabled ? AlertChannelVerdict.DisabledChannel
        : alert.Severity < channel.MinSeverity ? AlertChannelVerdict.BelowMinSeverity
        : transport is null ? AlertChannelVerdict.MissingTransport
        : AlertChannelVerdict.Deliver;

    private async Task<(AlertSendStatus Outcome, bool Answered)> SendAsync(
        JobContext ctx,
        DeliverableAlert a,
        AlertChannelDeclaration channel,
        IAlertTransport transport,
        TimeSpan limit,
        CancellationToken ct
    )
    {
        var notification = new AlertNotification(
            a.AlertRef,
            ctx.JobNamespace,
            a.JobRef,
            a.Severity,
            a.Kind,
            a.Title,
            a.Message,
            a.RunbookUrl,
            a.OccurrenceCount,
            a.CreatedAtUtc
        );
        var target = new AlertTarget(
            channel.Name,
            channel.TransportKind,
            channel.Endpoint,
            ConfigFormatId: 0,
            Config: ReadOnlyMemory<byte>.Empty
        );

        // A transport is anyone's code. The wait for a send ends at its limit, since a transport that ignores its token
        // would otherwise hold every alert behind it; the pass waits on nothing else of the transport's.
        var send = SendWithinAsync(transport, notification, target, limit, ct);
        try
        {
            return (await send.WaitAsync(limit, ct), Answered: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (log.IsEnabled(LogLevel.Warning))
            {
                ActaLog.AlertTransportThrew(log, ex, channel.TransportKind, a.AlertRef.ToString());
            }

            // The limit reaches the pass as the wait's timeout or as the send's own cancellation, whichever comes first.
            return (AlertSendStatus.Retryable, Answered: ex is not (TimeoutException or OperationCanceledException));
        }
        finally
        {
            // A send given up at its limit may still fault; that fault is read here, so it is not left unobserved.
            _ = send.ContinueWith(
                static late => _ = late.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
        }
    }

    /// <summary>
    /// One send under a token its own timer cancels at <paramref name="limit"/>. The token lives as long as the send, so
    /// a send that outlives the wait for it still sees the cancellation, and whatever the transport registered on the
    /// token runs on the timer's thread, never on the pass.
    /// </summary>
    private static async Task<AlertSendStatus> SendWithinAsync(
        IAlertTransport transport,
        AlertNotification notification,
        AlertTarget target,
        TimeSpan limit,
        CancellationToken ct
    )
    {
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limited.CancelAfter(limit);
        return await transport.SendAsync(notification, target, limited.Token).ConfigureAwait(false);
    }

    private void LogFailedDecision(JobContext ctx, DeliverableAlert alert, AlertChannelDeclaration? channel, AlertChannelVerdict reason)
    {
        if (!log.IsEnabled(LogLevel.Warning))
        {
            return;
        }
        if (reason == AlertChannelVerdict.MissingChannel)
        {
            ActaLog.AlertChannelNotConfigured(log, alert.ChannelName, ctx.JobNamespace, alert.AlertRef.ToString());
            return;
        }

        ActaLog.AlertTransportMissing(log, $"kind '{channel!.TransportKind}' on channel '{channel.Name}'", alert.AlertRef.ToString());
    }

    private void LogSuppressedDecision(JobContext ctx, DeliverableAlert alert, AlertChannelDeclaration channel, AlertChannelVerdict reason)
    {
        if (!log.IsEnabled(LogLevel.Information))
        {
            return;
        }
        var alertRef = alert.AlertRef.ToString();
        if (reason is AlertChannelVerdict.DisabledChannel)
        {
            var status = $"{channel.Name} is disabled";
            ActaLog.AlertSuppressedByChannel(log, alertRef, ctx.JobNamespace, status);
            return;
        }

        var below = $"severity {alert.Severity} is below the {channel.MinSeverity} minimum on channel '{channel.Name}'";
        ActaLog.AlertSuppressedBySeverity(log, alertRef, below);
    }

    private Task SuppressAsync(DeliverableAlert a, CancellationToken ct) =>
        WriteSettlementAsync(a, AlertDeliveryStatusCode.Suppressed, a.RetryCount, retryAfterUtc: null, ct);

    private Task SettleAsync(DeliverableAlert a, AlertSendStatus outcome, AlertSettlementClock settlement, CancellationToken ct)
    {
        // Read once per settlement, so the status, the count and the instant this row lands with all
        // describe the same moment - the moment the attempt settled, not the moment the pass began.
        var nowUtc = settlement.UtcNow;
        switch (outcome)
        {
            // retry_count back to zero, because it is the budget for one send series and this series just
            // ended. A row that took four attempts to land would otherwise carry that four into its next
            // reminder, where one throw is enough to reach the cap - a reminder that goes terminal on its
            // first failure, having never once been retried. Each series starts with the whole curve.
            case AlertSendStatus.Delivered:
                return WriteSettlementAsync(a, AlertDeliveryStatusCode.Delivered, retryCount: 0, ReminderAfter(a, nowUtc), ct);

            case AlertSendStatus.Retryable:
                var nextRetryCount = a.RetryCount + 1;
                if (nextRetryCount >= maxDeliveryRetries)
                {
                    // Out of retries, but the incident is still open, so the row keeps a reminder instant:
                    // a transport that was down must not be the reason nobody hears about the outage
                    // again. True for a manual alert too - that send genuinely failed. The count stays at
                    // the cap on purpose: a Failed row's reminder gets one attempt per interval, because
                    // the retry curve belonged to the original send series and the transport already
                    // proved it needs more than a curve.
                    return WriteSettlementAsync(a, AlertDeliveryStatusCode.Failed, nextRetryCount, nowUtc + reminderInterval, ct);
                }
                var delaySeconds = BackoffSchedule.ComputeDelaySeconds(nextRetryCount, RetryBackoff);
                return WriteSettlementAsync(a, AlertDeliveryStatusCode.Retrying, nextRetryCount, nowUtc.AddSeconds(delaySeconds), ct);

            // Permanent: no channel, or no transport for its kind. Same reasoning as the exhausted arm -
            // the send failed, so the row stays on the reminder cadence until the incident closes.
            default:
                return WriteSettlementAsync(a, AlertDeliveryStatusCode.Failed, a.RetryCount, nowUtc + reminderInterval, ct);
        }
    }

    /// <summary>
    /// When a delivered send should be repeated, written into retry_after_utc as the row's one
    /// "not before" instant. An alert the engine raised tracks a condition Acta watches, so while the
    /// incident stays open the operator is re-notified on the interval. A manual alert is one handler's
    /// statement at one moment: nothing in Acta knows whether it still holds, and the caller owns
    /// resolving it, so turning every ctx.AlertAsync into an unbounded daily nag would be Acta
    /// inventing a lifecycle it cannot see.
    /// </summary>
    private DateTime? ReminderAfter(DeliverableAlert a, DateTime nowUtc) =>
        a.Kind != AlertKindCode.Manual ? nowUtc + reminderInterval : null;

    /// <summary>
    /// Every settlement writes against the version the row carried at selection, and losing that compare-and-swap is
    /// correct: the row moved on and the newer state stands, settled by an operator resolve or a competing worker. The
    /// frequent partner is the raise path's collapse arm, which bumps the version when a repeat of the same condition
    /// lands inside the send window, so this settle loses and the row keeps the state the read found (Pending, a
    /// due Retrying, or a settled row past its reminder), which the next pass selects again: a re-send, allowed
    /// at least once, carrying the count the repeat wrote. No retry and no log line.
    /// </summary>
    private async Task WriteSettlementAsync(
        DeliverableAlert a,
        AlertDeliveryStatusCode status,
        int retryCount,
        DateTime? retryAfterUtc,
        CancellationToken ct
    ) => await alerts.UpdateAlertDeliveryAsync(a.AlertId, a.Version, status, retryCount, retryAfterUtc, ct);
}

internal enum AlertChannelVerdict : byte
{
    Deliver = 1,
    MissingChannel = 2,
    DisabledChannel = 3,
    BelowMinSeverity = 4,
    MissingTransport = 5,
}
