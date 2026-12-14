using System.Diagnostics;
using Acta.Tests.Context;
using Acta.Tests.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Acta.Tests.Alerts;

/// <summary>How far one delivery pass reads: one page of alerts settled, and on past the alerts a dead channel left due.</summary>
public sealed class AlertDeliveryPassTests
{
    private const string DeadChannel = "ch-dead";
    private const string LiveChannel = "ch-live";
    private const int Page = AlertDelivery.DeliverBatchSize;

    [Fact]
    public async Task A_page_of_alerts_on_a_dead_channel_does_not_hide_the_alert_of_another_channel()
    {
        var pass = new Pass(Enumerable.Repeat(DeadChannel, Page).Append(LiveChannel));

        await pass.RunAsync();

        // The dead channel is asked once and that alert is charged; the rest of its page stays due as it was.
        Assert.Equal(2, pass.Settled.Count);
        Assert.Equal(AlertDeliveryStatusCode.Retrying, pass.Settled[1]);
        Assert.Equal(AlertDeliveryStatusCode.Delivered, pass.Settled[Page + 1]);
    }

    [Fact]
    public async Task A_pass_reads_one_page_when_every_alert_of_it_settles()
    {
        var pass = new Pass(Enumerable.Repeat(LiveChannel, Page + 1));

        await pass.RunAsync();

        Assert.Equal(1, pass.Reads);
        Assert.Equal(Page, pass.Settled.Count);
    }

    [Fact]
    public async Task A_pass_that_read_past_a_dead_channel_still_settles_one_page_at_most()
    {
        var pass = new Pass(Enumerable.Repeat(DeadChannel, 2).Concat(Enumerable.Repeat(LiveChannel, 2 * Page)));

        await pass.RunAsync();

        Assert.Equal(2, pass.Reads);
        Assert.Equal(Page, pass.Settled.Count);
    }

    /// <summary>One pass over alerts raised a second apart, oldest first, each on the channel named for it.</summary>
    private sealed class Pass(IEnumerable<string> channels)
    {
        private static readonly DateTime StartUtc = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        private readonly DeliverableAlert[] _alerts =
        [
            .. channels.Select(
                (channel, index) =>
                    new DeliverableAlert(
                        AlertId: index + 1,
                        AlertSeverityCode.Error,
                        AlertKindCode.FinalFailure,
                        Title: "title",
                        Message: "message",
                        RunbookUrl: null,
                        OccurrenceCount: 1,
                        CreatedAtUtc: StartUtc.AddSeconds(index),
                        RetryCount: 0,
                        channel,
                        new AlertRef(Guid.CreateVersion7()),
                        JobRef: null,
                        Version: 1
                    )
            ),
        ];

        /// <summary>The delivery status each settled alert was written with, by alert id.</summary>
        public Dictionary<long, AlertDeliveryStatusCode> Settled { get; } = [];

        public int Reads { get; private set; }

        public async Task RunAsync()
        {
            var session = new ScriptedSession(call =>
                call.Stem switch
                {
                    "ListDeliverableAlerts" => Due(call),
                    "UpdateAlertDelivery" => Settle(call),
                    _ => throw new NotSupportedException(call.Stem),
                }
            );
            var ctx = new RecordingJobContext();
            var delivery = new AlertDelivery(
                session.Services().GetRequiredService<AlertsOperations>(),
                new AlertChannelRegistry([
                    new WorkerRegistration(
                        ctx.JobNamespace,
                        OwnerTeam: null,
                        Description: null,
                        new JobDescriptorManifest(ctx.JobNamespace, []),
                        [Channel(DeadChannel), Channel(LiveChannel)]
                    ),
                ]),
                new AlertTransportRegistry([
                    new Transport(DeadChannel, new TaskCompletionSource<AlertSendStatus>().Task),
                    new Transport(LiveChannel, Task.FromResult(AlertSendStatus.Delivered)),
                ]),
                maxDeliveryRetries: 5,
                reminderInterval: TimeSpan.FromMinutes(30),
                NullLogger.Instance
            );

            await delivery.DeliverAsync(
                ctx,
                new AlertsCursor(DateTime.MinValue, 0L, 0L),
                new AlertSettlementClock(StartUtc, Stopwatch.GetTimestamp()),
                new AlertDeliveryBudget(Send: TimeSpan.FromMilliseconds(20), Pass: TimeSpan.FromMinutes(1)),
                TestContext.Current.CancellationToken
            );
        }

        // The read's own rule: unsettled alerts after the one the page before ended on, oldest first, up to the batch size.
        private DeliverableAlert[] Due(BoundCall call)
        {
            Reads++;
            var after = (call.Get(ActaSchema.Sql.AlertAfterCreatedAtUtc), call.Get(ActaSchema.Sql.AlertAfterId));
            return
            [
                .. _alerts
                    .Where(a => !Settled.ContainsKey(a.AlertId) && (a.CreatedAtUtc, a.AlertId).CompareTo(after) > 0)
                    .Take(call.Get(ActaSchema.Sql.AlertBatchSize)),
            ];
        }

        private bool Settle(BoundCall call)
        {
            Settled.Add(call.Get(ActaSchema.Alert.AlertId), (AlertDeliveryStatusCode)call.Get(ActaSchema.Alert.DeliveryStatusCode));
            return true;
        }

        // A channel's transport kind is its own name, so each channel has the transport that answers as it does.
        private static AlertChannelDeclaration Channel(string name) =>
            new(name, name, Endpoint: "endpoint", Enabled: true, AlertSeverityCode.Info);
    }

    private sealed class Transport(string kind, Task<AlertSendStatus> answer) : IAlertTransport
    {
        public string TransportKind => kind;

        public Task<AlertSendStatus> SendAsync(AlertNotification notification, AlertTarget target, CancellationToken ct) => answer;
    }
}
