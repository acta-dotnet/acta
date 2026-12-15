using System.Text;
using Acta;

namespace TestJobs;

public sealed record VariableLifecycleResult(
    bool ExistsBefore,
    bool ExistsAfterSet,
    string? AbsentValue,
    string DefaultValue,
    string RequiredValue,
    string RequiredAbsentMessage,
    int InsertedRetryCount,
    int ExistingRetryCount,
    int FactoryCalls,
    bool DeleteFirst,
    bool DeleteSecond,
    string? DeletedValue,
    int DefaultIntAbsent,
    bool RequiredAbsentValueTypeThrew
);

public sealed record VariablePersistenceResult(string EmptyString, int EmptyBytesLength);

public sealed record VariableVersioningResult(
    string OverwrittenValue,
    int GetOrSetInsertedValue,
    int GetOrSetExistingValue,
    int FactoryCalls
);

public sealed record VariableValidationResult(
    bool InvalidNamesRejected,
    bool ReservedSetRejected,
    bool ReservedDeleteRejected,
    bool NonePayloadRejected,
    bool UnregisteredPayloadRejected,
    bool JsonNullPayloadRejected,
    bool JsonNullProgressRejected,
    int EmptyBytesLength,
    bool NullSetRemoved,
    bool JsonNullSetRemoved,
    bool NullSetOverNothingStoresNone,
    bool NullFactoryRejected
);

public sealed record VariableRaceResult(int StoredValue, int DistinctObservedValues, int[] ObservedValues, int FactoryCalls);

public sealed record VariableComplexObject(string Data);

public sealed record VariableSomeRecord(string Data, int Number);

public sealed record VariableRoundTripResult(
    bool PrimitiveValues,
    bool StringValues,
    bool ObjectValues,
    string OverwrittenValue,
    int LargeValueLength
);

public sealed record VariableCorruptReadResult(bool Rejected, bool FactoryRan);

public static class JobVariableProbes
{
    [Job("job-variable-lifecycle")]
    public static async Task<VariableLifecycleResult> Lifecycle(JobContext ctx, CancellationToken ct)
    {
        var absent = await ctx.GetVariableOrDefaultAsync<string>("fetch.status");
        var existsBefore = await ctx.ExistsVariableAsync("fetch.status");
        var defaultValue = await ctx.GetVariableOrDefaultAsync("missing.value", "fallback");
        // Value-type default: an absent int must return the supplied default, not default(int) == 0.
        var defaultIntAbsent = await ctx.GetVariableOrDefaultAsync("missing.count", -1);

        var requiredAbsentValueTypeThrew = false;
        try
        {
            await ctx.GetVariableAsync<int>("never.set.count");
        }
        catch (InvalidOperationException)
        {
            requiredAbsentValueTypeThrew = true;
        }

        var requiredAbsentMessage = "";
        try
        {
            await ctx.GetVariableAsync<string>("never.set");
        }
        catch (InvalidOperationException ex)
        {
            requiredAbsentMessage = ex.Message;
        }

        await ctx.SetVariableAsync("fetch.status", "done");
        var existsAfterSet = await ctx.ExistsVariableAsync("fetch.status");
        var required = await ctx.GetVariableAsync<string>("fetch.status");

        var (inserted, existing, factoryCalls) = await GetOrSetRetryCountTwiceAsync(ctx, ct);

        await ctx.SetVariableAsync("cleanup.target", "remove-me");
        var deleteFirst = await ctx.DeleteVariableAsync("cleanup.target");
        var deleteSecond = await ctx.DeleteVariableAsync("cleanup.target");
        var deleted = await ctx.GetVariableOrDefaultAsync<string>("cleanup.target");

        return new VariableLifecycleResult(
            existsBefore,
            existsAfterSet,
            absent,
            defaultValue,
            required,
            requiredAbsentMessage,
            inserted,
            existing,
            factoryCalls,
            deleteFirst,
            deleteSecond,
            deleted,
            defaultIntAbsent,
            requiredAbsentValueTypeThrew
        );
    }

    [Job("job-variable-persistence")]
    public static async Task<VariablePersistenceResult> Persistence(JobContext ctx, CancellationToken ct)
    {
        await ctx.SetVariableAsync("fetch.status", "done");

        await ctx.SetVariableAsync("payload.empty-string", JobPayload.Json(string.Empty));
        var emptyString = await ctx.GetVariableAsync<string>("payload.empty-string");

        await ctx.SetVariableAsync("payload.empty-bytes", JobPayload.Bytes([]));
        var emptyBytes = await ctx.GetVariableAsync<byte[]>("payload.empty-bytes");

        await ctx.SetProgressAsync("stage-two");

        return new VariablePersistenceResult(emptyString, emptyBytes.Length);
    }

    [Job("job-variable-versioning")]
    public static async Task<VariableVersioningResult> Versioning(JobContext ctx, CancellationToken ct)
    {
        await ctx.SetVariableAsync("fetch.status", "v1");
        await ctx.SetVariableAsync("fetch.status", "v2");
        var overwritten = await ctx.GetVariableAsync<string>("fetch.status");

        var (inserted, existing, factoryCalls) = await GetOrSetRetryCountTwiceAsync(ctx, ct);

        return new VariableVersioningResult(overwritten, inserted, existing, factoryCalls);
    }

    [Job("job-variable-validation")]
    public static async Task<VariableValidationResult> Validation(JobContext ctx, CancellationToken ct)
    {
        var invalidNames = new[]
        {
            "",
            "_cursor",
            "cursor_",
            "-cursor",
            "cursor-",
            ".cursor",
            "cursor.",
            "cursor..id",
            new string('a', 129),
        };

        var invalidNamesRejected = true;
        foreach (var name in invalidNames)
        {
            // A name a handler records that breaks the rule is an ActaException, which fails the job at once.
            invalidNamesRejected &= await ThrowsAsync<ActaException>(() => ctx.ExistsVariableAsync(name));
        }

        // Relaxed data-name reads (digit-leading segments and interior underscores) pass validation without throwing.
        foreach (var validName in new[] { "cursor_id", "charge.1042", "1042", "item.0", "audit.job_019a4f", "customer_42" })
        {
            invalidNamesRejected &= !await ctx.ExistsVariableAsync(validName);
        }

        // A local, since the build itself refuses a reserved constant (ACTA0152).
        var reserved = "sys.progress";
        var reservedSetRejected = await ThrowsAsync<ActaException>(() => ctx.SetVariableAsync(reserved, "bad"));
        var reservedDeleteRejected = await ThrowsAsync<ActaException>(() => ctx.DeleteVariableAsync(reserved));
        var nonePayloadRejected = await ThrowsAsync<ArgumentException>(() => ctx.SetVariableAsync("payload.none", JobPayload.None));
        var unregisteredPayloadRejected = await ThrowsAsync<InvalidOperationException>(() =>
            ctx.SetVariableAsync("payload.custom", JobPayload.CopyBytes(JobPayloadFormat.Custom(128, "test-custom"), [1]))
        );
        var jsonNullPayloadRejected = await ThrowsAsync<ArgumentException>(() =>
            ctx.SetVariableAsync("payload.json-null", JobPayload.CopyBytes(JobPayloadFormat.Json, Encoding.UTF8.GetBytes("null")))
        );
        // Progress is a value: one whose JSON is null is refused, where a variable's would remove it.
        var jsonNullProgressRejected = await ThrowsAsync<ArgumentException>(() => ctx.SetProgressAsync(new JsonNullValue(1)));
        // Null stores nothing: setting null, or a value whose JSON is null, over a value removes the variable, and setting
        // null where there is none stores none.
        await ctx.SetVariableAsync("null.value", "present");
        await ctx.SetVariableAsync<string?>("null.value", null);
        var nullSetRemoved = !await ctx.ExistsVariableAsync("null.value");
        await ctx.SetVariableAsync("json-null.value", "present");
        await ctx.SetVariableAsync("json-null.value", new JsonNullValue(1));
        var jsonNullSetRemoved = !await ctx.ExistsVariableAsync("json-null.value");
        await ctx.SetVariableAsync<string?>("null.never-set", null);
        var nullSetOverNothingStoresNone = !await ctx.ExistsVariableAsync("null.never-set");
        var nullFactoryRejected = await ThrowsAsync<InvalidOperationException>(() =>
            ctx.GetOrSetVariableAsync<string>("null.factory", () => (string)null!)
        );

        await ctx.SetVariableAsync("payload.empty-bytes", JobPayload.Bytes([]));
        var emptyBytes = await ctx.GetVariableAsync<byte[]>("payload.empty-bytes");

        return new VariableValidationResult(
            invalidNamesRejected,
            reservedSetRejected,
            reservedDeleteRejected,
            nonePayloadRejected,
            unregisteredPayloadRejected,
            jsonNullPayloadRejected,
            jsonNullProgressRejected,
            emptyBytes.Length,
            nullSetRemoved,
            jsonNullSetRemoved,
            nullSetOverNothingStoresNone,
            nullFactoryRejected
        );
    }

    // The first execution sets a variable and then sets it to null; the execution after the raise reads it as absent.
    [Job("job-variable-null-next-execution")]
    public static async Task<bool> NullNextExecution(JobContext ctx, CancellationToken ct)
    {
        if (ctx.ExecutionNumber == 1)
        {
            await ctx.SetVariableAsync("stage", "packed");
            await ctx.SetVariableAsync<string?>("stage", null);
            await ctx.WaitSignalAsync("proceed");
        }

        return !await ctx.ExistsVariableAsync("stage") && await ctx.GetVariableOrDefaultAsync<string>("stage") is null;
    }

    [Job("job-variable-race")]
    public static async Task<VariableRaceResult> Race(JobContext ctx, CancellationToken ct)
    {
        var factoryCalls = 0;
        var tasks = Enumerable
            .Range(0, 16)
            .Select(i => ctx.GetOrSetVariableAsync("race.winner", async () =>
                {
                    Interlocked.Increment(ref factoryCalls);
                    await Task.Delay(10, ct);
                    return i;
                }))
            .ToArray();

        var observed = await Task.WhenAll(tasks);
        var stored = await ctx.GetVariableAsync<int>("race.winner");
        return new VariableRaceResult(stored, observed.Distinct().Count(), observed, factoryCalls);
    }

    private static readonly string[] value = new[] { "apple", "banana", "cherry" };

    [Job("job-variable-roundtrip")]
    public static async Task<VariableRoundTripResult> RoundTrip(JobContext ctx, CancellationToken ct)
    {
        await ctx.SetVariableAsync("primitive.true", true);
        await ctx.SetVariableAsync("primitive.false", false);
        await ctx.SetVariableAsync("primitive.int-max", int.MaxValue);
        await ctx.SetVariableAsync("primitive.int-min", int.MinValue);
        await ctx.SetVariableAsync("primitive.long-max", long.MaxValue);
        await ctx.SetVariableAsync("primitive.long-min", long.MinValue);
        await ctx.SetVariableAsync("primitive.decimal", 12345.67m);
        await ctx.SetVariableAsync("primitive.double", 123.456d);
        await ctx.SetVariableAsync("primitive.float", 123.456f);
        await ctx.SetVariableAsync("primitive.datetime", new DateTime(2025, 1, 1, 12, 30, 0, DateTimeKind.Unspecified));

        await ctx.SetVariableAsync("string.empty", string.Empty);
        await ctx.SetVariableAsync("string.whitespace", "    ");
        await ctx.SetVariableAsync("string.special", "!@#$%^&*()_+-={}[]:\";'<>?,./");
        await ctx.SetVariableAsync("string.unicode", "你好世界");
        await ctx.SetVariableAsync("string.emoji", "🔥❤️🚀 Individuals and interactions 福");

        await ctx.SetVariableAsync("object.complex", new VariableComplexObject("complex test"));
        await ctx.SetVariableAsync("object.record", new VariableSomeRecord("record test", 123));
        await ctx.SetVariableAsync("object.list", new List<int> { 1, 2, 3, 4, 5 });
        await ctx.SetVariableAsync("object.array", value);
        await ctx.SetVariableAsync("object.dictionary", new Dictionary<string, int> { { "key1", 100 }, { "key2", 200 } });

        await ctx.SetVariableAsync("overwrite.value", "initial");
        await ctx.SetVariableAsync("overwrite.value", "updated");

        await ctx.SetVariableAsync("large.value", new string('A', 10_000));

        var primitiveValues =
            await ctx.GetVariableAsync<bool>("primitive.true")
            && !await ctx.GetVariableAsync<bool>("primitive.false")
            && await ctx.GetVariableAsync<int>("primitive.int-max") == int.MaxValue
            && await ctx.GetVariableAsync<int>("primitive.int-min") == int.MinValue
            && await ctx.GetVariableAsync<long>("primitive.long-max") == long.MaxValue
            && await ctx.GetVariableAsync<long>("primitive.long-min") == long.MinValue
            && await ctx.GetVariableAsync<decimal>("primitive.decimal") == 12345.67m
            && await ctx.GetVariableAsync<double>("primitive.double") == 123.456d
            && await ctx.GetVariableAsync<float>("primitive.float") == 123.456f
            && await ctx.GetVariableAsync<DateTime>("primitive.datetime") == new DateTime(2025, 1, 1, 12, 30, 0, DateTimeKind.Unspecified);

        var stringValues =
            await ctx.GetVariableAsync<string>("string.empty") == string.Empty
            && await ctx.GetVariableAsync<string>("string.whitespace") == "    "
            && await ctx.GetVariableAsync<string>("string.special") == "!@#$%^&*()_+-={}[]:\";'<>?,./"
            && await ctx.GetVariableAsync<string>("string.unicode") == "你好世界"
            && await ctx.GetVariableAsync<string>("string.emoji") == "🔥❤️🚀 Individuals and interactions 福";

        var list = await ctx.GetVariableAsync<List<int>>("object.list");
        var array = await ctx.GetVariableAsync<string[]>("object.array");
        var dictionary = await ctx.GetVariableAsync<Dictionary<string, int>>("object.dictionary");
        var objectValues =
            await ctx.GetVariableAsync<VariableComplexObject>("object.complex") == new VariableComplexObject("complex test")
            && await ctx.GetVariableAsync<VariableSomeRecord>("object.record") == new VariableSomeRecord("record test", 123)
            && list.SequenceEqual([1, 2, 3, 4, 5])
            && array.SequenceEqual(["apple", "banana", "cherry"])
            && dictionary.Count == 2
            && dictionary["key1"] == 100
            && dictionary["key2"] == 200;

        var overwritten = await ctx.GetVariableAsync<string>("overwrite.value");
        var large = await ctx.GetVariableAsync<string>("large.value");

        return new VariableRoundTripResult(primitiveValues, stringValues, objectValues, overwritten, large.Length);
    }

    [Job("job-variable-corrupt-reader")]
    public static async Task<VariableCorruptReadResult> CorruptReader(JobContext ctx, CancellationToken ct)
    {
        var factoryRan = false;
        var rejected = await ThrowsAnyAsync(() => ctx.GetOrSetVariableAsync("corrupt.value", () =>
            {
                factoryRan = true;
                return new VariableComplexObject("fallback");
            }));
        return new VariableCorruptReadResult(rejected, factoryRan);
    }

    // First call inserts "retry-count" = 7; the second must return the stored 7 and never run its
    // factory (so factoryCalls stays 1). Shared by the lifecycle (first-wins) and versioning
    // (no version bump) probes.
    private static async Task<(int Inserted, int Existing, int FactoryCalls)> GetOrSetRetryCountTwiceAsync(
        JobContext ctx,
        CancellationToken ct
    )
    {
        var factoryCalls = 0;
        var inserted = await ctx.GetOrSetVariableAsync("retry-count", () =>
        {
            factoryCalls++;
            return 7;
        });
        var existing = await ctx.GetOrSetVariableAsync("retry-count", () =>
        {
            factoryCalls++;
            return 99;
        });
        return (inserted, existing, factoryCalls);
    }

    private static async Task<bool> ThrowsAsync<TException>(Func<Task> action)
        where TException : Exception
    {
        try
        {
            await action();
            return false;
        }
        catch (TException)
        {
            return true;
        }
    }

    private static async Task<bool> ThrowsAnyAsync(Func<Task> action)
    {
        try
        {
            await action();
            return false;
        }
        catch
        {
            return true;
        }
    }
}
