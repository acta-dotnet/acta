using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Acta.Tests.AspNetCore.Fakes;
using Xunit;

namespace Acta.Tests.Cli;

/// <summary>
/// <c>jobs enqueue</c> reads the input through the job's own deserializer with an unknown name refused, enqueues the text
/// as it was given, and says so when it could not read it. The shapes are the ones whose JSON names differ from their
/// settable properties' names, where a check by any list of names would refuse correct input.
/// </summary>
public sealed class CliEnqueueTests
{
    private const string Job = "shop/process-order";
    private const string Good = """{"orderId":"A-1042","lines":3}""";

    // A null typo is a shape that takes any name: what it does with one is the type's own business.
    [Theory]
    [InlineData(nameof(Order), Good, """{"orderID2":"A-1042","lines":3}""", "orderID2")]
    [InlineData(nameof(IgnoredWhenNull), """{"orderId":"A-1","note":"gift"}""", """{"orderId":"A-1","nota":"gift"}""", "nota")]
    [InlineData(nameof(ConstructorBound), Good, """{"orderId":"A-1","line":3}""", "line")]
    [InlineData(nameof(PrivateSetter), Good, """{"orderId":"A-1","line":3}""", "line")]
    [InlineData(nameof(ExtensionData), """{"orderId":"A-1","campaign":"summer"}""", null, null)]
    [InlineData(nameof(Payment), """{"$type":"card","amount":5,"last4":"4242"}""", """{"$type":"card","amount":5,"last":"4242"}""", "last")]
    [InlineData(nameof(Money), """{"value":5,"currency":"EUR"}""", null, null)]
    [InlineData(nameof(SnakeCase), """{"order_id":"A-1","line_count":3}""", """{"order_id":"A-1","lineCount":3}""", "lineCount")]
    [InlineData(nameof(WithField), Good, """{"orderId":"A-1","line":3}""", "line")]
    [InlineData(nameof(Nested), """{"order":{"orderId":"A-1","lines":3}}""", """{"order":{"orderId":"A-1","line":3}}""", "line")]
    public async Task An_input_the_type_reads_is_enqueued_and_a_name_it_does_not_have_is_refused(
        string shape,
        string accepted,
        string? mistyped,
        string? name
    )
    {
        foreach (var reflection in (bool[])[true, false])
        {
            // The source generator writes no metadata for a private setter, so a host without reflection has no such input.
            if (!reflection && shape == nameof(PrivateSetter))
            {
                continue;
            }

            var (descriptor, options) = Shape(shape, reflection);

            var good = await EnqueueAsync(descriptor, options, accepted);
            Assert.Equal((0, ""), (good.Exit, good.Error));
            Assert.Equal(accepted, Text(Assert.Single(good.Jobs.EnqueueRequests)));

            if (mistyped is not null)
            {
                var bad = await EnqueueAsync(descriptor, options, mistyped);
                Assert.Equal(64, bad.Exit);
                Assert.StartsWith($"--input: The JSON property '{name}' could not be mapped", bad.Error, StringComparison.Ordinal);
                Assert.Empty(bad.Jobs.EnqueueRequests);
            }
        }
    }

    [Theory]
    [InlineData("{orderId", "A json payload must be exactly one JSON value")]
    [InlineData("""{"orderId":"A-1","lines":3} {}""", "A json payload must be exactly one JSON value")]
    [InlineData("""{"orderId":"A-1","lines":"three"}""", "The JSON value could not be converted to System.Int32. Path: $.lines")]
    [InlineData("""{"lines":3}""", "was missing required properties including: 'orderId'")]
    [InlineData("[]", "The JSON value could not be converted")]
    [InlineData("null", "A null input cannot be stored.")]
    public async Task An_input_the_type_cannot_read_is_refused_with_what_the_reader_says(string input, string says)
    {
        var (exit, output, error, jobs) = await EnqueueAsync(Descriptor<RequiredOrder>(), Web, input);

        Assert.Equal((64, ""), (exit, output));
        Assert.StartsWith("--input: ", error, StringComparison.Ordinal);
        Assert.Contains(says, error, StringComparison.Ordinal);
        Assert.Empty(jobs.EnqueueRequests);
    }

    /// <summary>A handler of several parameters has a generated reader, which on a worker skips a name it does not know.</summary>
    [Theory]
    [InlineData("format-invoice", """{"INVOICEID":7,"customer":"north"}""", """{"invoiceId":7,"custmer":"north"}""", "custmer")]
    [InlineData("format-invoice-complex", """{"line":{"text":"a"},"note":null}""", """{"line":{"text":"a"},"cuont":3}""", "cuont")]
    [InlineData("format-invoice-complex", """{"line":{"text":"a"},"count":3}""", """{"line":{"txt":"a"},"count":3}""", "txt")]
    public async Task A_name_no_parameter_of_the_handler_has_is_refused(string job, string accepted, string mistyped, string name)
    {
        var descriptor = TestJobs.TestJobsManifest.Descriptors.Descriptors.Single(d => d.JobName == job) with { JobName = "process-order" };

        var good = await EnqueueAsync(descriptor, Web, accepted);
        Assert.Equal((0, ""), (good.Exit, good.Error));
        Assert.Equal(accepted, Text(Assert.Single(good.Jobs.EnqueueRequests)));

        var bad = await EnqueueAsync(descriptor, Web, mistyped);
        Assert.Equal(64, bad.Exit);
        Assert.StartsWith($"--input: The JSON property '{name}' could not be mapped", bad.Error, StringComparison.Ordinal);
        Assert.Empty(bad.Jobs.EnqueueRequests);
    }

    /// <summary>Where the options ignore case, the generated reader takes a parameter's own name beside the naming policy's.</summary>
    [Theory]
    [InlineData("""{"invoice_id":7,"customer":"north"}""")]
    [InlineData("""{"invoiceId":7,"CUSTOMER":"north"}""")]
    public async Task A_parameters_own_name_is_taken_beside_the_naming_policys(string input)
    {
        var descriptor = TestJobs.TestJobsManifest.Descriptors.Descriptors.Single(d => d.JobName == "format-invoice") with
        {
            JobName = "process-order",
        };
        var snake = new JsonSerializerOptions(Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

        var good = await EnqueueAsync(descriptor, snake, input);
        Assert.Equal((0, ""), (good.Exit, good.Error));
        Assert.Equal(input, Text(Assert.Single(good.Jobs.EnqueueRequests)));

        var bad = await EnqueueAsync(descriptor, snake, """{"invoice_id":7,"invoiceNo":7}""");
        Assert.Equal(64, bad.Exit);
        Assert.StartsWith("--input: The JSON property 'invoiceNo' could not be mapped", bad.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_job_whose_input_is_not_json_is_refused()
    {
        var packed = Descriptor<Order>() with { InputPayloadFormat = JobPayloadFormat.Custom(200, "msgpack") };

        var (exit, _, error, jobs) = await EnqueueAsync(packed, Web, Good);

        Assert.Equal(64, exit);
        Assert.Equal($"--input: {Job} reads its input as msgpack, and --input is JSON." + Environment.NewLine, error);
        Assert.Empty(jobs.EnqueueRequests);
    }

    /// <summary>The text goes in as it was typed: its spacing, its numbers' digits, and the case of its names.</summary>
    [Fact]
    public async Task The_input_is_stored_as_given_under_the_key_and_the_tenant()
    {
        const string typed = """{ "ORDERID": "A-1042",  "lines": 3 }""";

        var (exit, output, error, jobs) = await EnqueueAsync(Descriptor<Order>(), Web, typed, "--tenant", "acme");

        Assert.Equal((0, ""), (exit, error));
        var request = Assert.Single(jobs.EnqueueRequests);
        Assert.Equal(("shop", "process-order"), (request.JobNamespace, request.JobName));
        Assert.Equal(("process-order:A-1042", "acme"), (request.IdempotencyKey, request.TenantName));
        Assert.Equal(typed, Text(request));
        Assert.EndsWith("action: inserted" + Environment.NewLine, output, StringComparison.Ordinal);
        Assert.Equal([null], jobs.EnqueueActors);
    }

    [Fact]
    public async Task A_key_a_job_already_has_answers_that_job_and_exits_0()
    {
        var jobs = new FakeJobs();

        var first = await RunAsync(jobs, Descriptor<Order>(), Web, ["enqueue", Job, "--input", Good, "--key", "k-1", "--json"]);
        var second = await RunAsync(jobs, Descriptor<Order>(), Web, ["enqueue", Job, "--input", Good, "--key", "k-1", "--json"]);

        Assert.Equal((0, 0), (first.Exit, second.Exit));
        var (inserted, matched) = (JsonElement.Parse(first.Output), JsonElement.Parse(second.Output));
        Assert.Equal("inserted", inserted.GetProperty("action").GetString());
        Assert.Equal("deduplicated", matched.GetProperty("action").GetString());
        Assert.Equal(inserted.GetProperty("jobRef").GetString(), matched.GetProperty("jobRef").GetString());
    }

    [Fact]
    public async Task An_input_this_process_cannot_read_goes_in_unchecked_and_stderr_says_why()
    {
        const string mistyped = """{"orderID2":"A-1042"}""";

        var unknown = await EnqueueAsync(descriptor: null, Web, mistyped);
        Assert.Equal(0, unknown.Exit);
        Assert.Equal($"The input was not checked: this process has no job {Job} to read it by." + Environment.NewLine, unknown.Error);
        Assert.Equal(mistyped, Text(Assert.Single(unknown.Jobs.EnqueueRequests)));

        var own = new FakeJobs();
        var foreign = await RunAsync(
            own,
            Descriptor<Order>(),
            new JobPayloadSerializerRegistry([new HostJson()]),
            ["enqueue", Job, "--input", mistyped, "--key", "k-1"]
        );
        Assert.Equal(0, foreign.Exit);
        Assert.StartsWith(
            "The input was not checked: this application registers a JSON serializer of its own",
            foreign.Error,
            StringComparison.Ordinal
        );
        Assert.Equal(mistyped, Text(Assert.Single(own.EnqueueRequests)));

        // Text that is no JSON is no input of any job.
        Assert.Equal(64, (await EnqueueAsync(descriptor: null, Web, "{orderId")).Exit);
    }

    /// <summary>
    /// A job that takes no input is enqueued without one, and one given is stored as the API stores it, though its handler
    /// never sees it. A job that takes one is refused without it, since its every attempt would fail.
    /// </summary>
    [Fact]
    public async Task A_job_without_an_input_type_needs_no_input_and_a_job_with_one_does()
    {
        var noInput = Descriptor<NoInput>() with { InputPayloadFormat = JobPayloadFormat.None };

        var without = await EnqueueAsync(noInput, Web, input: null);
        Assert.Equal((0, ""), (without.Exit, without.Error));
        Assert.True(Assert.Single(without.Jobs.EnqueueRequests).Input.IsNone);

        var with = await EnqueueAsync(noInput, Web, Good);
        Assert.Equal(0, with.Exit);
        Assert.Equal(
            $"The input was not checked: {Job} takes none, and its handler does not see this one." + Environment.NewLine,
            with.Error
        );
        Assert.Equal(Good, Text(Assert.Single(with.Jobs.EnqueueRequests)));

        var missing = await EnqueueAsync(Descriptor<Order>(), Web, input: null);
        Assert.Equal(64, missing.Exit);
        Assert.Equal($"--input: {Job} takes an input, {typeof(Order).FullName}." + Environment.NewLine, missing.Error);
        Assert.Empty(missing.Jobs.EnqueueRequests);
    }

    [Theory]
    [InlineData("process-order")]
    [InlineData("shop/process-order/x")]
    [InlineData("shop/Process Order")]
    public async Task A_target_that_is_no_path_is_a_usage_error(string target)
    {
        var jobs = new FakeJobs();

        var (exit, _, error, _) = await RunAsync(jobs, Descriptor<Order>(), Web, ["enqueue", target, "--input", Good, "--key", "k-1"]);

        Assert.Equal((64, $"'{target}' is not a job. Expected '<namespace>/<job>'." + Environment.NewLine), (exit, error));
        Assert.Empty(jobs.EnqueueRequests);
    }

    private const string Required =
        "Verb 'enqueue' requires a job '<ns>/<job>' and '--key', so that a repeated command enqueues nothing twice.";
    private const string OnlyEnqueue = "Flags '--input', '--key' and '--tenant' are only valid for verb 'enqueue'.";

    // An enqueue records no actor, so a named one is refused and not dropped.
    [Theory]
    [InlineData("Flag '--actor' is not valid for verb 'enqueue'.", "enqueue", Job, "--key", "k-1", "--actor", "ops-alice")]
    [InlineData("Flag '--reason' is not valid for verb 'enqueue'.", "enqueue", Job, "--key", "k-1", "--reason", "x")]
    [InlineData("Verb 'enqueue' takes no '--ns': the job's path names its namespace.", "enqueue", Job, "--key", "k-1", "--ns", "shop")]
    [InlineData(Required, "enqueue", Job, "--input", "{}")]
    [InlineData(Required, "enqueue", "--key", "k-1")]
    [InlineData("Flag '--key' requires a value.", "enqueue", Job, "--key")]
    [InlineData("Flag '--key' requires a value.", "enqueue", Job, "--key", "--json")]
    [InlineData(OnlyEnqueue, "info", "job_1", "--input", "{}")]
    [InlineData(OnlyEnqueue, "cancel", "job_1", "--key", "k-1")]
    [InlineData(OnlyEnqueue, "status", "job_1", "--tenant", "acme")]
    public void A_refused_enqueue_command_names_its_mistake(string expected, params string[] args)
    {
        Assert.False(CliCommandParser.TryParse(args, out _, out var error));
        Assert.Equal(expected, error);
    }

    [Fact]
    public void Enqueue_parses_its_flags_and_is_no_read()
    {
        Assert.True(
            CliCommandParser.TryParse(
                ["enqueue", Job, "--input", Good, "--key", "k-1", "--tenant", "acme", "--json"],
                out var command,
                out var error
            ),
            error
        );

        Assert.Equal((CliVerb.Enqueue, Job, Good), (command.Verb, command.Target, command.InputJson));
        Assert.Equal(("k-1", "acme", true), (command.IdempotencyKey, command.TenantName, command.Json));
        // A read's session opens the database read-only.
        Assert.False(command.IsRead);
    }

    private static readonly JsonSerializerOptions Web = JsonJobPayloadSerializer.DefaultJsonOptions;

    private static (JobDescriptor Descriptor, JsonSerializerOptions Options) Shape(string shape, bool reflection)
    {
        // Without reflection the options are the ones a Native AOT host runs on: the host's generated context, then Acta's.
        var options = reflection
            ? Web
            : new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                TypeInfoResolver = JsonJobPayloadSerializer.ReflectionFreeResolver(CliEnqueueJsonContext.Default),
            };
        return shape switch
        {
            nameof(Order) => (Descriptor<Order>(), options),
            nameof(IgnoredWhenNull) => (Descriptor<IgnoredWhenNull>(), options),
            nameof(ConstructorBound) => (Descriptor<ConstructorBound>(), options),
            nameof(PrivateSetter) => (Descriptor<PrivateSetter>(), options),
            nameof(ExtensionData) => (Descriptor<ExtensionData>(), options),
            nameof(Payment) => (Descriptor<Payment>(), options),
            nameof(Money) => (Descriptor<Money>(), options),
            nameof(SnakeCase) => (
                Descriptor<SnakeCase>(),
                new JsonSerializerOptions(options) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }
            ),
            nameof(WithField) => (Descriptor<WithField>(), new JsonSerializerOptions(options) { IncludeFields = true }),
            nameof(Nested) => (Descriptor<Nested>(), options),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
        };
    }

    // The deserializer is the one the generator writes for a job whose input is TInput.
    private static JobDescriptor Descriptor<TInput>()
        where TInput : notnull =>
        new(
            JobName: "process-order",
            HandlerType: typeof(CliEnqueueTests),
            MethodName: "Handle",
            InputType: typeof(TInput),
            ResultType: null,
            InputPayloadFormat: JobPayloadFormat.Json,
            ResultPayloadFormat: null,
            Priority: JobPriority.Normal,
            MaxAttempts: 1,
            EventRecording: EventRecording.Audit,
            AlertProfile: AlertProfile.None,
            FiringFailurePolicy: FiringFailurePolicy.Continue,
            ScheduledDelivery: ScheduledDelivery.Permanent,
            Invoker: null!,
            DeserializeInput: static (serializer, payload) => serializer.Deserialize<TInput>(payload),
            SerializeResult: null
        );

    private static async Task<(int Exit, string Output, string Error, FakeJobs Jobs)> EnqueueAsync(
        JobDescriptor? descriptor,
        JsonSerializerOptions options,
        string? input,
        params string[] flags
    )
    {
        string[] given = input is null ? [] : ["--input", input];
        return await RunAsync(new FakeJobs(), descriptor, options, ["enqueue", Job, .. given, "--key", "process-order:A-1042", .. flags]);
    }

    private static Task<(int Exit, string Output, string Error, FakeJobs Jobs)> RunAsync(
        FakeJobs jobs,
        JobDescriptor? descriptor,
        JsonSerializerOptions options,
        string[] args
    ) => RunAsync(jobs, descriptor, new JobPayloadSerializerRegistry([new JsonJobPayloadSerializer(options)]), args);

    private static async Task<(int Exit, string Output, string Error, FakeJobs Jobs)> RunAsync(
        FakeJobs jobs,
        JobDescriptor? descriptor,
        IJobPayloadSerializerRegistry serializers,
        string[] args
    )
    {
        Assert.True(CliCommandParser.TryParse(args, out var command, out var parseError), parseError);
        var manifest = new JobDescriptorManifest("shop", descriptor is null ? [] : [descriptor]);
        var routing = new JobRequestRouting(serializers, [(typeof(CliEnqueueTests), "shop", manifest)]);
        var (output, error) = (new StringWriter(), new StringWriter());
        var runner = new CliCommandRunner(jobs, [], ["shop"], output, error, serializers: serializers, routing: routing);

        var exit = await runner.RunAsync(command, TestContext.Current.CancellationToken);
        return (exit, output.ToString(), error.ToString(), jobs);
    }

    private static string Text(EnqueueJobRequest request) => Encoding.UTF8.GetString(request.Input.Data.Span);

    internal sealed record Order(string OrderId, int Lines);

    internal sealed record Nested(Order Order);

    internal sealed record SnakeCase(string OrderId, int LineCount);

    internal sealed class RequiredOrder
    {
        public required string OrderId { get; init; }
        public int Lines { get; init; }
    }

    internal sealed class IgnoredWhenNull
    {
        public string OrderId { get; set; } = "";

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Note { get; set; }
    }

    internal sealed class ConstructorBound(string orderId, int lines)
    {
        public string OrderId { get; } = orderId;
        public int Lines { get; } = lines;
        public string? Channel { get; set; }
    }

    internal sealed class PrivateSetter
    {
        public string OrderId { get; set; } = "";

        [JsonInclude]
        public int Lines { get; private set; }
    }

    internal sealed class ExtensionData
    {
        public string OrderId { get; set; } = "";

        [JsonExtensionData]
        public Dictionary<string, JsonElement> Extra { get; set; } = [];
    }

    [JsonDerivedType(typeof(Card), "card")]
    internal class Payment
    {
        public decimal Amount { get; set; }
    }

    internal sealed class Card : Payment
    {
        public string Last4 { get; set; } = "";
    }

    [JsonConverter(typeof(MoneyConverter))]
    internal sealed record Money(decimal Units, string Code);

    internal sealed class MoneyConverter : JsonConverter<Money>
    {
        public override Money Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var money = document.RootElement;
            return new Money(money.GetProperty("value").GetDecimal(), money.GetProperty("currency").GetString()!);
        }

        public override void Write(Utf8JsonWriter writer, Money value, JsonSerializerOptions options) => throw new NotSupportedException();
    }

    internal sealed class WithField
    {
        public string OrderId { get; set; } = "";
        public int Lines;
    }

    private sealed class HostJson : IJobPayloadSerializer
    {
        public JobPayloadFormat Format => JobPayloadFormat.Json;

        public JobPayload Serialize<T>(T value) => throw new NotSupportedException();

        public T Deserialize<T>(JobPayload payload) => throw new NotSupportedException();
    }
}

[JsonSerializable(typeof(CliEnqueueTests.ConstructorBound))]
[JsonSerializable(typeof(CliEnqueueTests.ExtensionData))]
[JsonSerializable(typeof(CliEnqueueTests.IgnoredWhenNull))]
[JsonSerializable(typeof(CliEnqueueTests.Money))]
[JsonSerializable(typeof(CliEnqueueTests.Nested))]
[JsonSerializable(typeof(CliEnqueueTests.Order))]
[JsonSerializable(typeof(CliEnqueueTests.Payment))]
[JsonSerializable(typeof(CliEnqueueTests.SnakeCase))]
[JsonSerializable(typeof(CliEnqueueTests.WithField))]
internal sealed partial class CliEnqueueJsonContext : JsonSerializerContext;
