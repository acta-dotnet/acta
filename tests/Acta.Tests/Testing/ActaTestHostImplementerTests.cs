using Acta.Testing;
using Xunit;

namespace Acta.Tests.Testing;

/// <summary>
/// A class of an application's own that implements <see cref="IActaTestHost"/> as 1.1.0 declared it compiles against every
/// later 1.x: a member added since has a default body, which throws and names the member to forward.
/// </summary>
public sealed class ActaTestHostImplementerTests
{
    [Fact]
    public async Task A_member_added_since_names_itself_when_it_is_not_forwarded()
    {
        IActaTestHost host = new WrappingHost();

        await AssertNamedAsync("ForceJobAgeAsync", () => host.ForceJobAgeAsync(JobRef.New(), TimeSpan.FromHours(1)));
        await AssertNamedAsync("RunScheduleOnceAsync", () =>
            host.RunScheduleOnceAsync(new ScheduleLookup("shop", "import-invoices", "hourly"))
        );
        await AssertNamedAsync("SetVariableAsync", () => host.SetVariableAsync(JobRef.New(), "last-invoice", 1041L));

        static async Task AssertNamedAsync(string member, Func<Task> call) =>
            Assert.StartsWith(
                $"WrappingHost does not implement IActaTestHost.{member}: ",
                (await Assert.ThrowsAsync<NotSupportedException>(call)).Message,
                StringComparison.Ordinal
            );
    }

    /// <summary>The members 1.1.0 declared, and no others: the build of this class is the proof.</summary>
    private sealed class WrappingHost : IActaTestHost
    {
        public string Schema => throw new NotImplementedException();

        public IServiceProvider Services => throw new NotImplementedException();

        public IJobs Jobs => throw new NotImplementedException();

        public Task<ActaRunStatus> RunOnceAsync(string jobNamespace, CancellationToken ct) => throw new NotImplementedException();

        public Task<ActaRunStatus> RunOnceAsync(JobLookup job, CancellationToken ct) => throw new NotImplementedException();

        public Task<int> DrainAsync(int maxTicks, CancellationToken ct) => throw new NotImplementedException();

        public Task<GetJobResponse> RunToCompletionAsync(JobLookup job, int maxTicks, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<ActaRecoveryReport> RunRecoveryOnceAsync(string jobNamespace, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task ForceDueAsync(JobLookup job, CancellationToken ct) => throw new NotImplementedException();

        public Task ForceJobDueAsync(JobLookup job, CancellationToken ct) => throw new NotImplementedException();

        public Task ForceTimerDueAsync(JobLookup job, string? name, CancellationToken ct) => throw new NotImplementedException();

        public Task ForceWaitTimeoutDueAsync(JobLookup job, string? name, CancellationToken ct) => throw new NotImplementedException();

        public Task ForceGroupWaitTimeoutDueAsync(JobLookup job, CancellationToken ct) => throw new NotImplementedException();

        public Task ExpireExecutionLeaseAsync(JobLookup job, CancellationToken ct) => throw new NotImplementedException();

        public Task ForceScheduleDueAsync(ScheduleLookup schedule, CancellationToken ct) => throw new NotImplementedException();

        public Task<ActaAdmissionReport> AdmitOnceAsync(string jobNamespace, CancellationToken ct) => throw new NotImplementedException();

        public ValueTask DisposeAsync() => throw new NotImplementedException();
    }
}
