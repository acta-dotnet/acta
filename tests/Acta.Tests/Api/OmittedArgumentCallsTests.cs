using System.Data.Common;
using TestJobs;
using Xunit;

namespace Acta.Tests.Api;

/// <summary>
/// The calls a consumer writes first, with every optional argument left out, resolve to one overload. The body never
/// runs: the test is that this file compiles.
/// </summary>
public sealed class OmittedArgumentCallsTests
{
    [Fact]
    public void Ordinary_calls_with_omitted_optional_arguments_compile() => Assert.NotNull((Func<IJobs, DbTransaction, Task>)CallsAsync);

    private static async Task CallsAsync(IJobs jobs, DbTransaction transaction)
    {
        await jobs.EnqueueAsync(new EnqueueJobRequest("probe", "noop"));
        await jobs.EnqueueAsync(transaction, new EnqueueJobRequest("probe", "noop"));
        await jobs.EnqueueAsync(new AddNumbers(1, 2));
        await jobs.EnqueueAsync(new AddNumbers(1, 2), o => o.IdempotencyKey("k"));
        await jobs.EnqueueAsync(transaction, new AddNumbers(1, 2));
        await jobs.EnqueueAsync(TestJobsManifest.AddNumbers(new AddNumbers(1, 2)));
        await jobs.EnqueueAsync(transaction, TestJobsManifest.AddNumbers(new AddNumbers(1, 2)));
        await jobs.ScheduleAsync(TestJobsManifest.AddNumbers(new AddNumbers(1, 2)), TimeSpan.FromMinutes(1));
        await jobs.ScheduleAsync(new AddNumbers(1, 2), TimeSpan.FromMinutes(1));
        await jobs.CallAsync(new AddNumbers(1, 2));
        await jobs.CallAsync(new AddNumbers(1, 2), TimeSpan.FromSeconds(5));
        await jobs.CallAsync(new AddNumbers(1, 2), configure: o => o.IdempotencyKey("k"));
        await jobs.CallAsync(TestJobsManifest.Cancellable());
        await jobs.CallAsync(TestJobsManifest.AddNumbers(new AddNumbers(1, 2)));
        await jobs.WaitAsync(JobLookup.ById(1));
        await jobs.WaitAsync<AddNumbersResult>(JobLookup.ById(1));
        await jobs.TryGetInputAsync<AddNumbers>(JobLookup.ById(1));
        await jobs.TryGetVariableAsync<int>(JobLookup.ById(1), "v");
        await jobs.TryGetProgressAsync<int>(JobLookup.ById(1));
        await jobs.TryGetSignalValueAsync<int>(JobLookup.ById(1), "s");
        await jobs.TryGetStepResultAsync<int>(JobLookup.ById(1), "s");
        await jobs.ListAsync();
        await jobs.Schedules.ListAsync();
        await jobs.Definitions.ListAsync();
        await jobs.Workers.ListAsync();
        await jobs.Alerts.ListAsync();
        await jobs.Tenants.ListAsync();
        await jobs.Namespaces.ListAsync();
        await jobs.Calendars.ListAsync();
        await jobs.Ledger.ListEventsAsync();
        await jobs.Ledger.GetOverviewAsync();
        await jobs.Ledger.ListAsync();
        await jobs.Outbox.ListSourcesAsync();
        await jobs.EnqueueJobsAsync([new EnqueueJobRequest("probe", "noop")]);
        await jobs.EnqueueJobsAsync([
            jobs.CreateRequest(new AddNumbers(1, 2)),
            jobs.CreateRequest(TestJobsManifest.Cancellable()),
            jobs.CreateRequest(TestJobsManifest.AddNumbers(new AddNumbers(1, 2))),
        ]);
    }
}
