# How to test a recurring synchronization job

Tests for the permanent synchronization job of [109-continuous-synchronization](/learn/109-continuous-synchronization.md): a schedule forced due and one firing driven at a time, and a lost attempt reclaimed with the next execution continuing at the watermark. Run it with `dotnet test learn/800-testing/804-continuous-synchronization-tests`.

## 1. Make the schedule due and admit one firing

The test waits for no clock: it makes the schedule due, and one admission pass fires the permanent job.

The lines that matter:

```csharp
await _host.ForceScheduleDueAsync(Schedule, Ct);
Assert.Equal(1, (await _host.AdmitOnceAsync(Namespace, Ct)).Admitted);
```

In `ContinuousSynchronizationTests.cs` (excerpt):

```csharp
private async Task AdmitAsync()
{
    await _host.ForceScheduleDueAsync(Schedule, Ct);
    Assert.Equal(1, (await _host.AdmitOnceAsync(Namespace, Ct)).Admitted);
}
```

## 2. Drive the firing as one run

The lines that matter:

```csharp
await AdmitAsync();
return await _host.RunOnceAsync(_slot, Ct);
```

In `ContinuousSynchronizationTests.cs` (excerpt):

```csharp
private async Task<ActaRunStatus> FireAsync()
{
    await AdmitAsync();
    return await _host.RunOnceAsync(_slot, Ct);
}

private async Task<GetJobResponse> JobAsync() => (await _host.Jobs.GetAsync(_slot, Ct))!;

/// <summary>The watermark as the operator sees it, 0 before the first batch: the job's one variable.</summary>
private async Task<long> WatermarkAsync() => await _host.Jobs.GetVariableOrDefaultAsync<long>(_slot, "watermark", Ct);
```

## 3. Lose an attempt, and let recovery reclaim it

The lease lapses and recovery reclaims the firing: the job is Ready again, the attempt charged.

`ContinuousSynchronizationTests.cs` (excerpt):

```csharp
await _host.ExpireExecutionLeaseAsync(_slot, Ct);
Assert.Equal(1, (await _host.RunRecoveryOnceAsync(Namespace, Ct)).ReclaimedJobs);
Assert.Equal(JobStatusCode.Ready, (await JobAsync()).Status);
```

## 4. Run it

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet test learn/800-testing/804-continuous-synchronization-tests
```

Runs as a test. This program is a test project: it passes or fails with the test suite.

## Remember

- `"sync-orders"` and the variable `"watermark"` are the strings the job stores its work under, and this test reads them by name. They are permanent once jobs exist under them. A renamed variable reads as absent, so renaming it in the job and in the test together keeps the test green while the stored job no longer knows how far it had read.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/800-testing/804-continuous-synchronization-tests/ContinuousSynchronizationTests.cs)

Verified with every Acta release

## Next

- [How to enqueue from a process that runs no worker](/learn/701-enqueue-only-reference.md)
