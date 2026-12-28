using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Acta;

internal sealed partial class CliCommandRunner
{
    /// <summary>
    /// Enqueues one job of a definition, storing the input as it was typed. The input is read first, as the job's worker
    /// will read it but with an unknown name refused, so a mistyped one is an error here and not a default in the handler.
    /// An enqueue records no actor, so the verb takes none.
    /// </summary>
    private async Task<int> EnqueueAsync(CliCommand command, CancellationToken ct)
    {
        if (!TrySplitJobPath(command.Target!, out var jobNamespace, out var jobName))
        {
            await error.WriteLineAsync($"'{command.Target}' is not a job. Expected '<namespace>/<job>'.");
            return ExitUsage;
        }

        JobPayload input;
        string? notChecked;
        try
        {
            input = command.InputJson is { } json
                ? JobPayload.FromBytes(JobPayloadFormat.Json, Encoding.UTF8.GetBytes(json), JobPayload.MaxJsonDepth(serializers))
                : JobPayload.None;
            notChecked = CheckInput(jobNamespace, jobName, input);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An application's constructor or converter may throw any type, and the worker's read would meet the same one.
            await error.WriteLineAsync($"--input: {ex.Message}");
            return ExitUsage;
        }

        if (notChecked is not null)
        {
            await error.WriteLineAsync($"The input was not checked: {notChecked}");
        }

        ledgers?.Check(await jobs.Ledger.GetAsync(ct));
        try
        {
            var request = new EnqueueJobRequest(
                jobNamespace,
                jobName,
                input,
                IdempotencyKey: command.IdempotencyKey,
                TenantName: command.TenantName
            );
            CliOutput.WriteEnqueue(output, await jobs.EnqueueAsync(request, ct), command.Json);
            return ExitOk;
        }
        catch (Exception ex) when (ex is ArgumentException or PayloadTooLargeException)
        {
            await error.WriteLineAsync(ex.Message);
            return ExitUsage;
        }
    }

    /// <summary>
    /// Reads the input through the job's own deserializer, with a name its type does not have refused at any depth, and
    /// throws what the reader throws. Answers why the input could not be read here, or null once it was.
    /// </summary>
    private string? CheckInput(string jobNamespace, string jobName, JobPayload input)
    {
        if (input.IsJsonNull)
        {
            throw new ArgumentException("A null input cannot be stored. Leave --input out to enqueue the job without one.");
        }

        if (routing?.Routes.FindDescriptor(jobNamespace, jobName) is not { } descriptor)
        {
            return $"this process has no job {jobNamespace}/{jobName} to read it by.";
        }

        if (descriptor.InputPayloadFormat.IsNone)
        {
            return input.IsNone ? null : $"{jobNamespace}/{jobName} takes none, and its handler does not see this one.";
        }

        if (descriptor.InputPayloadFormat.Id != JobPayloadFormat.Json.Id)
        {
            throw new ArgumentException(
                $"{jobNamespace}/{jobName} reads its input as {descriptor.InputPayloadFormat.Name}, and --input is JSON."
            );
        }

        if (input.IsNone)
        {
            throw new ArgumentException($"{jobNamespace}/{jobName} takes an input, {descriptor.InputType.FullName}.");
        }

        if (serializers?.Resolve(JobPayloadFormat.Json.Id) is not JsonJobPayloadSerializer json)
        {
            return "this application registers a JSON serializer of its own, which has no strict reading.";
        }

        var strict = new JsonSerializerOptions(json.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        var read = descriptor.DeserializeInput(new JsonJobPayloadSerializer(strict), input);
        if (!descriptor.InputParameterTypes.IsEmpty)
        {
            RefuseUnknownParameter(strict, descriptor.InputType, read, input);
        }

        return null;
    }

    /// <summary>
    /// The generated reader of a handler with several parameters skips a name it does not know, whatever the options say.
    /// The writer beside it writes every parameter, so the names it writes are all there are. Where the options ignore
    /// case the reader also takes a parameter's own name, which is the name written under no naming policy.
    /// </summary>
    private static void RefuseUnknownParameter(JsonSerializerOptions options, Type type, object read, JobPayload input)
    {
        using var typed = JsonDocument.Parse(input.Data, new JsonDocumentOptions { MaxDepth = options.MaxDepth });
        var names = WrittenNames(options, type, read);
        if (options.PropertyNameCaseInsensitive && options.PropertyNamingPolicy is not null)
        {
            names.AddRange(WrittenNames(new JsonSerializerOptions(options) { PropertyNamingPolicy = null }, type, read));
        }

        var comparer = options.PropertyNameCaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (typed.RootElement.EnumerateObject().Select(property => property.Name).Except(names, comparer).FirstOrDefault() is { } unknown)
        {
            throw new JsonException($"The JSON property '{unknown}' could not be mapped to a parameter of the job's handler.");
        }
    }

    private static List<string> WrittenNames(JsonSerializerOptions options, Type type, object read)
    {
        using var written = JsonSerializer.SerializeToDocument(read, options.GetTypeInfo(type));
        return [.. written.RootElement.EnumerateObject().Select(parameter => parameter.Name)];
    }
}
