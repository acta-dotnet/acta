using Xunit;

namespace Acta.Tests.Context;

public class JobContextDeadlineTests
{
    private sealed class FakeCtx(DateTime? deadline) : JobContext
    {
        public override long JobId => 1;
        public override string JobNamespace => "ns";
        public override int NamespaceId => 1;
        public override string JobName => "j";
        public override CancellationToken CancellationToken => default;
        public override DateTime? DeadlineAtUtc { get; } = deadline;

        private protected override Task SetProgressCoreAsync<T>(T value, CancellationToken ct) => Task.CompletedTask;

        private protected override Task SetVariableCoreAsync<T>(string name, T value, CancellationToken ct) =>
            throw new NotSupportedException();

        private protected override Task SetVariableCoreAsync(string name, JobPayload payload, CancellationToken ct) =>
            throw new NotSupportedException();

        private protected override Task<(bool Found, T? Value)> TryGetVariableCoreAsync<T>(string name, CancellationToken ct)
            where T : default => throw new NotSupportedException();

        private protected override Task<T> GetOrSetVariableCoreAsync<T>(
            string name,
            Func<CancellationToken, Task<T>> valueFactory,
            CancellationToken ct
        ) => throw new NotSupportedException();

        private protected override Task<bool> ResolveAlertCoreAsync(string deduplicationKey, string? reasonMessage, CancellationToken ct) =>
            throw new NotSupportedException();

        private protected override Task<bool> ExistsVariableCoreAsync(string name, CancellationToken ct) =>
            throw new NotSupportedException();

        private protected override Task<bool> DeleteVariableCoreAsync(string name, CancellationToken ct) =>
            throw new NotSupportedException();

        private protected override Task ResetStateCoreAsync(CancellationToken ct) => throw new NotSupportedException();

        private protected override Task SleepCoreAsync(
            string name,
            TimeSpan? delay,
            DateTime? resumeAtUtc,
            string? reason,
            CancellationToken ct
        ) => throw new NotSupportedException();

        private protected override Task<SignalCheckpointState> WaitSignalCoreAsync(string name, CancellationToken ct) =>
            throw new NotSupportedException();

        private protected override T? DeserializeSignalPayload<T>(byte valueFormatId, byte[] value)
            where T : default => throw new NotSupportedException();

        private protected override Task<EnqueueJobResponse> EnqueueChildCoreAsync<TInput>(
            TInput input,
            JobEnqueueOptions options,
            CancellationToken ct
        ) => throw new NotSupportedException();

        private protected override Task<EnqueueJobResponse> EnqueueChildCoreAsync(EnqueueJobRequest request, CancellationToken ct) =>
            throw new NotSupportedException();

        private protected override Task<EnqueueJobResponse> EnqueueChildCallCoreAsync<TInput>(
            Type? manifestType,
            string? jobName,
            TInput input,
            Type? resultType,
            JobEnqueueOptions options,
            CancellationToken ct
        ) => throw new NotSupportedException();

        private protected override Task<(bool Stored, TResult? Value)> ReadChildResultCoreAsync<TResult>(
            JobLookup child,
            long? executionNumber,
            CancellationToken ct
        )
            where TResult : default => throw new NotSupportedException();

        private protected override Task RunStepCoreAsync(
            string name,
            Func<StepContext, CancellationToken, Task> body,
            StepOptions options,
            Func<StepContext, CancellationToken, Task<bool>>? check,
            CancellationToken ct
        ) => throw new NotSupportedException();

        private protected override Task<TResult> RunStepCoreAsync<TResult>(
            string name,
            Func<StepContext, CancellationToken, Task<TResult>> body,
            StepOptions options,
            Func<StepContext, CancellationToken, Task<(bool Found, TResult Value)>>? check,
            CancellationToken ct
        ) => throw new NotSupportedException();

        private protected override Task<Guid?> AcquireLockCoreAsync(string key, CancellationToken ct) => throw new NotSupportedException();

        private protected override Task ReleaseLockCoreAsync(string key, Guid holdToken, CancellationToken ct) =>
            throw new NotSupportedException();

        private protected override Task WriteNoteCoreAsync<T>(string message, T? detail, CancellationToken ct)
            where T : default => throw new NotSupportedException();

        private protected override Task<AlertRef> RaiseAlertCoreAsync(
            AlertSeverityCode severityCode,
            string title,
            string message,
            string? channelName,
            string? deduplicationKey,
            CancellationToken ct
        ) => throw new NotSupportedException();
    }

    [Fact]
    public void No_deadline_is_never_overdue()
    {
        var ctx = new FakeCtx(null);
        Assert.False(ctx.IsOverdue);
        Assert.Null(ctx.TimeUntilDeadline);
    }

    [Fact]
    public void Past_deadline_is_overdue()
    {
        var ctx = new FakeCtx(DateTime.UtcNow.AddMinutes(-1));
        Assert.True(ctx.IsOverdue);
        Assert.True(ctx.TimeUntilDeadline < TimeSpan.Zero);
    }

    [Fact]
    public void Future_deadline_is_not_overdue()
    {
        var ctx = new FakeCtx(DateTime.UtcNow.AddMinutes(5));
        Assert.False(ctx.IsOverdue);
        Assert.True(ctx.TimeUntilDeadline > TimeSpan.Zero);
    }
}
