namespace Acta;

public abstract partial class JobContext
{
    /// <summary>
    /// Reports progress as a typed value, JSON-serialized into the reserved <c>sys.progress</c> checkpoint. Last
    /// write wins. Silent: no event, no version bump. Its own write, not a step's checkpoint: written inside a step
    /// body, it can report work a crash then takes back.
    /// </summary>
    public async Task SetProgressAsync<T>(T value)
    {
        ThrowIfRefused(nameof(SetProgressAsync));
        ArgumentNullException.ThrowIfNull(value);

        await SetProgressCoreAsync(value, CancellationToken);
    }

    /// <summary>
    /// Subclass sink for <see cref="SetProgressAsync{T}"/>. The subclass serializes through its payload
    /// serializer (so source-gen JSON is honored under Native AOT) rather than the reflection-based
    /// static helper.
    /// </summary>
    private protected abstract Task SetProgressCoreAsync<T>(T value, CancellationToken ct);

    /// <summary>The reserved checkpoint name a job's progress is stored under.</summary>
    internal const string ProgressCheckpointName = "sys.progress";

    /// <summary>
    /// Set a durable per-job variable to a JSON value. Last write wins, and null removes the variable: null stores nothing.
    /// <para>
    /// Use this rather than a field or a static: a job can be resumed by a different process, so
    /// state that must survive a retry or a crash belongs in the ledger, not in memory.
    /// </para>
    /// </summary>
    public async Task SetVariableAsync<T>(string name, T value)
    {
        ThrowIfRefused(nameof(SetVariableAsync));
        name = ValidateUserVariableName(name);

        if (value is null)
        {
            await DeleteVariableCoreAsync(name, CancellationToken);
            return;
        }

        await SetVariableCoreAsync(name, value, CancellationToken);
    }

    /// <summary>
    /// Set a durable per-job variable using an exact payload format and byte buffer.
    /// </summary>
    public async Task SetVariableAsync(string name, JobPayload payload)
    {
        ThrowIfRefused(nameof(SetVariableAsync));
        name = ValidateUserVariableName(name);
        if (payload.IsNone)
        {
            throw new ArgumentException("Variable payload cannot be None.", nameof(payload));
        }

        await SetVariableCoreAsync(name, payload, CancellationToken);
    }

    /// <summary>
    /// Get a durable per-job variable and whether it exists, distinguishing an absent variable from a stored default value.
    /// </summary>
    public async Task<(bool Found, T? Value)> TryGetVariableAsync<T>(string name)
    {
        ThrowIfRefused(nameof(TryGetVariableAsync));
        name = ValidateUserVariableName(name);
        return await TryGetVariableCoreAsync<T>(name, CancellationToken);
    }

    /// <summary>
    /// Get a durable per-job variable, or <c>default</c> when the variable is absent.
    /// </summary>
    public async Task<T?> GetVariableOrDefaultAsync<T>(string name)
    {
        ThrowIfRefused(nameof(GetVariableOrDefaultAsync));
        name = ValidateUserVariableName(name);
        var (found, value) = await TryGetVariableCoreAsync<T>(name, CancellationToken);
        return found ? value : default;
    }

    /// <summary>
    /// Get a durable per-job variable, or <paramref name="defaultValue"/> when the variable is absent.
    /// </summary>
    public async Task<T> GetVariableOrDefaultAsync<T>(string name, T defaultValue)
        where T : notnull
    {
        ThrowIfRefused(nameof(GetVariableOrDefaultAsync));
        ArgumentNullException.ThrowIfNull(defaultValue);
        name = ValidateUserVariableName(name);
        // One read that reports existence: a value-type T cannot carry "absent" as null, so a stored
        // value-type default (e.g. 0) must not be mistaken for an absent variable.
        var (found, value) = await TryGetVariableCoreAsync<T>(name, CancellationToken);
        return found ? value! : defaultValue;
    }

    /// <summary>
    /// Get a durable per-job variable, or throw when the variable is absent.
    /// </summary>
    public async Task<T> GetVariableAsync<T>(string name)
        where T : notnull
    {
        ThrowIfRefused(nameof(GetVariableAsync));
        name = ValidateUserVariableName(name);
        var (found, value) = await TryGetVariableCoreAsync<T>(name, CancellationToken);
        return found
            ? value!
            : throw new InvalidOperationException(
                $"Job {JobRef.Bare} ('{JobName}') has no variable '{name}'. GetVariableOrDefaultAsync reads a variable that may not exist."
            );
    }

    /// <summary>
    /// Convenience overload of
    /// <see cref="GetOrSetVariableAsync{T}(string, Func{Task{T}})"/>
    /// taking a synchronous factory.
    /// </summary>
    public Task<T> GetOrSetVariableAsync<T>(string name, Func<T> valueFactory)
        where T : notnull
    {
        ThrowIfRefused(nameof(GetOrSetVariableAsync));
        ArgumentNullException.ThrowIfNull(valueFactory);
        return GetOrSetVariableAsync<T>(name, () => Task.FromResult(valueFactory()));
    }

    /// <summary>
    /// Get a durable per-job variable, or compute and store a non-null JSON value when absent.
    /// </summary>
    public async Task<T> GetOrSetVariableAsync<T>(string name, Func<Task<T>> valueFactory)
        where T : notnull
    {
        ThrowIfRefused(nameof(GetOrSetVariableAsync));
        name = ValidateUserVariableName(name);
        ArgumentNullException.ThrowIfNull(valueFactory);

        return await GetOrSetVariableCoreAsync(name, valueFactory, CancellationToken);
    }

    /// <summary>
    /// True when a durable per-job variable exists.
    /// </summary>
    public async Task<bool> ExistsVariableAsync(string name)
    {
        ThrowIfRefused(nameof(ExistsVariableAsync));
        name = ValidateUserVariableName(name);
        return await ExistsVariableCoreAsync(name, CancellationToken);
    }

    /// <summary>
    /// Delete a durable per-job variable. Returns <c>true</c> when a row was removed.
    /// </summary>
    public async Task<bool> DeleteVariableAsync(string name)
    {
        ThrowIfRefused(nameof(DeleteVariableAsync));
        name = ValidateUserVariableName(name);
        return await DeleteVariableCoreAsync(name, CancellationToken);
    }

    private static string ValidateUserVariableName(string name) => NameSyntax.CanonicalizeDurable(name, nameof(name));

    /// <summary>
    /// Subclass sink: set a user variable using the default JSON format.
    /// </summary>
    private protected abstract Task SetVariableCoreAsync<T>(string name, T value, CancellationToken ct);

    /// <summary>
    /// Subclass sink: set a user variable using an exact payload.
    /// </summary>
    private protected abstract Task SetVariableCoreAsync(string name, JobPayload payload, CancellationToken ct);

    /// <summary>
    /// Subclass sink: get a user variable in one read, reporting whether it was found. The found flag is
    /// what distinguishes an absent variable from a stored value-type default (e.g. <c>0</c> for int).
    /// </summary>
    private protected abstract Task<(bool Found, T? Value)> TryGetVariableCoreAsync<T>(string name, CancellationToken ct);

    /// <summary>
    /// Subclass sink: get a user variable, or compute and store it when absent.
    /// </summary>
    private protected abstract Task<T> GetOrSetVariableCoreAsync<T>(string name, Func<Task<T>> valueFactory, CancellationToken ct)
        where T : notnull;

    /// <summary>
    /// Subclass sink: check whether a user variable exists.
    /// </summary>
    private protected abstract Task<bool> ExistsVariableCoreAsync(string name, CancellationToken ct);

    /// <summary>
    /// Subclass sink: delete a user variable.
    /// </summary>
    private protected abstract Task<bool> DeleteVariableCoreAsync(string name, CancellationToken ct);

    /// <summary>
    /// For advanced use: most jobs never need it, and a recurring job puts the firing or the period in a step's name instead.
    /// Clears the job's durable state, every step, variable, signal and other checkpoint but the scheduler's firing envelope,
    /// so the next execution starts as new; status, lease, failure budget and schedule stay, and <c>job.state-reset</c> is
    /// emitted. Call it last: mid-handler it discards what the rest of the attempt reads, a finished child still dedupes by
    /// name and is raised again only by the next recovery pass, an at-most-once step can run twice if the attempt aborts, and
    /// a value written after it is lost if the attempt ends in between. Once a wait or sleep has suspended the attempt it throws.
    /// </summary>
    public async Task ResetStateAsync()
    {
        ThrowIfRefused(nameof(ResetStateAsync));
        await ResetStateCoreAsync(CancellationToken);
    }

    /// <summary>
    /// Subclass sink: clear the Job's durable state (variables, timers, steps, signals, results).
    /// </summary>
    private protected abstract Task ResetStateCoreAsync(CancellationToken ct);
}
