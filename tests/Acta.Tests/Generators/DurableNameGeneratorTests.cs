using System.Reflection;
using Acta.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TestJobs;
using Xunit;

namespace Acta.Tests.Generators;

/// <summary>
/// <see cref="DurableNameGenerator"/> writes, per handler, the canonical text of the durable names it records, in its
/// body and in the helpers it hands the context to, and the kinds it could not read in full; the manifest's descriptor
/// carries it as <see cref="JobDescriptor.DurableNames"/>.
/// </summary>
public sealed class DurableNameGeneratorTests
{
    private const string Empty = "{\"manifest\":1,\"names\":[],\"unknown\":[]}";

    // The runtime constant, so the text the generator emits and the one a deploy stores for an unread handler stay one.
    private const string AllUnknown = DurableNameManifest.AllUnknown;
    private const string Hidden = "{\"manifest\":1,\"names\":[{\"kind\":\"step\",\"name\":\"hidden\"}],\"unknown\":[]}";

    private const string Recording = """
        using System.Threading.Tasks;
        using Acta;

        namespace GeneratorTests;

        public static class Recording
        {
            public static Task Record(this JobContext ctx) => ctx.RunStepAsync("hidden", step => Task.CompletedTask);
        }
        """;

    private static readonly MetadataReference[] References =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Append(typeof(JobContext).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => TestReferences.FromFile(path)),
    ];

    [Fact]
    public void Each_kind_is_collected_with_its_guard_in_ordinal_order()
    {
        var text = NamesOf(
            """
            await ctx.RunStepAsync("charge-card", step => Task.CompletedTask, atMostOnce: true);
            await ctx.RunStepAsync("ship", step => Task.CompletedTask);
            await ctx.WaitSignalAsync("approved");
            await ctx.SleepAsync("cool-down", TimeSpan.FromMinutes(1));
            await ctx.SetVariableAsync("stage", 1);
            await ctx.CallChildAsync("audit", new Audit());
            await ctx.MapAsync("orders", new[] { 1, 2 }, i => i, i => new Audit());
            """
        );

        Assert.Equal(
            "{\"manifest\":1,\"names\":["
                + "{\"kind\":\"child\",\"name\":\"audit\"},"
                + "{\"kind\":\"child\",\"name\":\"orders/{}\"},"
                + "{\"kind\":\"signal\",\"name\":\"approved\"},"
                + "{\"guard\":\"at-most-once\",\"kind\":\"step\",\"name\":\"charge-card\"},"
                + "{\"kind\":\"step\",\"name\":\"ship\"},"
                + "{\"kind\":\"timer\",\"name\":\"cool-down\"},"
                + "{\"kind\":\"variable\",\"name\":\"stage\"}"
                + "],\"unknown\":[]}",
            text
        );
    }

    // A name is canonical as the run stores it, and each interpolation hole is written {}.
    [Theory]
    [InlineData("await ctx.RunStepAsync($\"item-{id}\", step => Task.CompletedTask);", "{\"kind\":\"step\",\"name\":\"item-{}\"}")]
    [InlineData("await ctx.SetVariableAsync($\"Batch-{n}.part-{id:x}\", 1);", "{\"kind\":\"variable\",\"name\":\"batch-{}.part-{}\"}")]
    [InlineData(
        "await ctx.MapAsync($\"shard-{n}\", new[] { 1 }, i => i, i => new Audit());",
        "{\"kind\":\"child\",\"name\":\"shard-{}/{}\"}"
    )]
    [InlineData("await ctx.RunStepAsync(\" Charge-Card \", step => Task.CompletedTask);", "{\"kind\":\"step\",\"name\":\"charge-card\"}")]
    [InlineData("const string signal = \"approved\"; await ctx.WaitSignalAsync(signal);", "{\"kind\":\"signal\",\"name\":\"approved\"}")]
    public void A_constant_or_an_interpolation_is_a_name(string body, string entry) =>
        Assert.Equal($"{{\"manifest\":1,\"names\":[{entry}],\"unknown\":[]}}", NamesOf(body));

    [Theory]
    [InlineData("true", "{\"guard\":\"at-most-once\",\"kind\":\"step\",\"name\":\"pay\"}")]
    [InlineData("atMostOnce: true", "{\"guard\":\"at-most-once\",\"kind\":\"step\",\"name\":\"pay\"}")]
    [InlineData("false", "{\"kind\":\"step\",\"name\":\"pay\"}")]
    [InlineData("atMostOnce: false", "{\"kind\":\"step\",\"name\":\"pay\"}")]
    [InlineData("atMostOnce: n > 0", "{\"guard\":\"unknown\",\"kind\":\"step\",\"name\":\"pay\"}")]
    [InlineData("once", "{\"guard\":\"unknown\",\"kind\":\"step\",\"name\":\"pay\"}")]
    public void A_step_guard_is_read_from_its_flag(string atMostOnce, string entry) =>
        Assert.Equal(
            $"{{\"manifest\":1,\"names\":[{entry}],\"unknown\":[]}}",
            NamesOf($"await ctx.RunStepAsync(\"pay\", step => Task.CompletedTask, {atMostOnce});")
        );

    [Theory]
    [InlineData("await ctx.WaitSignalAsync(name);", "signal")]
    [InlineData("await ctx.RunStepAsync($\"{id}\", step => Task.CompletedTask);", "step")]
    [InlineData("await ctx.SleepAsync(name.ToUpperInvariant(), TimeSpan.Zero);", "timer")]
    [InlineData("await ctx.MapAsync(name, new[] { 1 }, i => i, i => new Audit());", "child")]
    public void A_name_built_wholly_at_run_time_makes_its_kind_unknown(string body, string kind) =>
        Assert.Equal($"{{\"manifest\":1,\"names\":[],\"unknown\":[\"{kind}\"]}}", NamesOf(body));

    [Theory]
    [InlineData("await ctx.SetVariableAsync(\"sys.progress\", 1);")]
    [InlineData("await ctx.RunStepAsync($\"SYS.{id}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.WaitSignalAsync(\" Sys \");")]
    [InlineData("await ctx.MapAsync(\"sys\", new[] { 1 }, i => i, i => new Audit());")]
    public void A_system_name_is_not_collected(string body) => Assert.Equal(Empty, NamesOf(body));

    [Fact]
    public void A_name_in_a_lambda_or_a_local_function_is_collected()
    {
        var text = NamesOf(
            """
            await ctx.RunStepAsync("outer", async step => await ctx.SetVariableAsync("inner", 1));
            await Local(ctx);

            static Task Local(JobContext ctx) => ctx.WaitSignalAsync("local");
            """
        );

        Assert.Equal(
            "{\"manifest\":1,\"names\":["
                + "{\"kind\":\"signal\",\"name\":\"local\"},"
                + "{\"kind\":\"step\",\"name\":\"outer\"},"
                + "{\"kind\":\"variable\",\"name\":\"inner\"}"
                + "],\"unknown\":[]}",
            text
        );
    }

    // A recursive helper is read once and costs no depth.
    [Fact]
    public void A_helper_that_receives_the_context_is_followed()
    {
        var text = NamesOf(
            "await Charge(ctx, ct); await Loop(ctx, 3); await new Shipping().ShipAsync(ctx);",
            """
            private static Task Charge(JobContext ctx, CancellationToken ct) =>
                ctx.RunStepAsync("charge", step => Task.CompletedTask);

            private static async Task Loop(JobContext ctx, int left)
            {
                await ctx.SetVariableAsync("left", left);
                if (left > 0)
                {
                    await Loop(ctx, left - 1);
                }
            }
            """,
            """
            using System.Threading.Tasks;
            using Acta;

            namespace GeneratorTests;

            public sealed class Shipping
            {
                public Task ShipAsync(JobContext ctx) => ctx.WaitSignalAsync("shipped");
            }
            """
        );

        Assert.Equal(
            "{\"manifest\":1,\"names\":["
                + "{\"kind\":\"signal\",\"name\":\"shipped\"},"
                + "{\"kind\":\"step\",\"name\":\"charge\"},"
                + "{\"kind\":\"variable\",\"name\":\"left\"}"
                + "],\"unknown\":[]}",
            text
        );
    }

    // A handler may take the context in its constructor, and so may a helper it is given: their methods read it from
    // the object, handed nothing.
    [Fact]
    public void A_method_of_an_object_constructed_with_the_context_is_followed()
    {
        var ct = TestContext.Current.CancellationToken;
        var compilation = Compile(
            CSharpSyntaxTree.ParseText(
                """
                using System.Threading.Tasks;
                using Acta;

                namespace GeneratorTests;

                public sealed class Billing(JobContext ctx, Shipping shipping)
                {
                    private readonly JobContext _ctx = ctx;

                    [Job("bill")]
                    public async Task Handle()
                    {
                        await ChargeAsync();
                        await shipping.ShipAsync();
                        Shipping.Label();
                    }

                    private Task ChargeAsync() => _ctx.RunStepAsync("charge", step => Task.CompletedTask);
                }

                public sealed class Shipping(JobContext ctx)
                {
                    public Task ShipAsync() => ctx.WaitSignalAsync("shipped");

                    public static void Label() { }
                }
                """,
                cancellationToken: ct
            )
        );

        Assert.Equal(
            "{\"manifest\":1,\"names\":["
                + "{\"kind\":\"signal\",\"name\":\"shipped\"},"
                + "{\"kind\":\"step\",\"name\":\"charge\"}"
                + "],\"unknown\":[]}",
            ConstantText(CSharpGeneratorDriver.Create(new DurableNameGenerator()).RunGenerators(compilation, ct).GetRunResult())
        );
    }

    [Theory]
    [InlineData(8, "{\"manifest\":1,\"names\":[{\"kind\":\"signal\",\"name\":\"deepest\"}],\"unknown\":[]}")]
    [InlineData(9, AllUnknown)]
    public void A_helper_more_than_eight_calls_deep_makes_every_kind_unknown(int depth, string expected)
    {
        var helpers = Enumerable
            .Range(1, depth)
            .Select(i =>
                i < depth
                    ? $"private static Task Helper{i}(JobContext ctx) => Helper{i + 1}(ctx);"
                    : $"private static Task Helper{i}(JobContext ctx) => ctx.WaitSignalAsync(\"deepest\");"
            );

        Assert.Equal(expected, NamesOf("await Helper1(ctx);", string.Join("\n", helpers)));
    }

    [Theory]
    [InlineData("await ((Func<JobContext, Task>)(ctx => Task.CompletedTask))(ctx);")]
    [InlineData("_ = new Holder(ctx);")]
    [InlineData("await step.RunAsync(ctx);")]
    public void A_call_that_cannot_be_followed_makes_every_kind_unknown(string body) => Assert.Equal(AllUnknown, NamesOf(body));

    // Code this does not read could record names through a context kept, converted, returned, or dispatched at run time.
    [Theory]
    [InlineData("kept = ctx;")]
    [InlineData("new Box().Context = ctx;")]
    [InlineData("_ = new Box { Context = ctx };")]
    [InlineData("var all = new JobContext[1]; all[0] = ctx;")]
    [InlineData("_ = new[] { ctx };")]
    [InlineData("_ = new List<JobContext> { ctx };")]
    [InlineData("Keep(ref ctx);")]
    [InlineData("object boxed = ctx;")]
    [InlineData("dynamic later = ctx;")]
    [InlineData("Console.WriteLine(ctx);")]
    [InlineData("Pass(ctx);")]
    [InlineData("Many(ctx);")]
    [InlineData("_ = Back(ctx);")]
    [InlineData("Func<JobContext> later = () => ctx;")]
    [InlineData("Func<string, Task> wait = ctx.WaitSignalAsync;")]
    [InlineData("await new Steps().RunAsync(ctx);")]
    public void A_context_that_escapes_makes_every_kind_unknown(string body) => Assert.Equal(AllUnknown, NamesOf(body));

    [Theory]
    [InlineData("ArgumentNullException.ThrowIfNull(ctx);")]
    [InlineData("if (ctx is null) { return; }")]
    [InlineData("if (ctx is not null) { await ctx.WaitSignalAsync(\"sys.none\"); }")]
    [InlineData("if (ctx == null) { return; }")]
    public void A_null_check_on_the_context_is_not_an_escape(string body) => Assert.Equal(Empty, NamesOf(body));

    // NotGenerated stands for a generated job call: another generator's output, absent from the compilation a generator
    // reads, so the context call does not bind and its name is read from the methods it may name.
    [Theory]
    [InlineData("await ctx.CallChildAsync(\"echo\", NotGenerated.Echo());", "{\"kind\":\"child\",\"name\":\"echo\"}", "")]
    [InlineData("await ctx.CallChildAsync(name: \"echo\", NotGenerated.Echo());", "{\"kind\":\"child\",\"name\":\"echo\"}", "")]
    [InlineData("await ctx.CallChildAsync($\"echo-{id}\", NotGenerated.Echo());", "{\"kind\":\"child\",\"name\":\"echo-{}\"}", "")]
    [InlineData("await ctx.CallChildAsync(name, NotGenerated.Echo());", "", "\"child\"")]
    [InlineData("await ctx.WaitChildAsync(NotGenerated.Child());", "", "")]
    [InlineData(
        "await ctx.MapAsync(\"orders\", new[] { 1 }, i => i, i => NotGenerated.Echo(i));",
        "{\"kind\":\"child\",\"name\":\"orders/{}\"}",
        ""
    )]
    [InlineData("await ctx.RunStepAsync(\"pay\", NotGenerated.Body);", "{\"kind\":\"step\",\"name\":\"pay\"}", "")]
    [InlineData(
        "await ctx.RunStepAsync(\"pay\", NotGenerated.Body, atMostOnce: true);",
        "{\"guard\":\"at-most-once\",\"kind\":\"step\",\"name\":\"pay\"}",
        ""
    )]
    public void A_context_call_that_does_not_bind_is_read_from_its_candidates(string body, string entry, string unknown) =>
        Assert.Equal($"{{\"manifest\":1,\"names\":[{entry}],\"unknown\":[{unknown}]}}", UnboundNamesOf(body));

    // A call that does not bind and is handed no context, as one taking a generated call is, records nothing here.
    [Theory]
    [InlineData("new List<JobCall<Audit>>().Add(NotGenerated.Echo());")]
    [InlineData("_ = Task.FromResult(NotGenerated.Echo());")]
    public void A_call_that_does_not_bind_and_takes_no_context_is_not_followed(string body) => Assert.Equal(Empty, UnboundNamesOf(body));

    // A helper in this compilation that reads the context through an accessor is followed though it is handed none.
    [Fact]
    public void A_helper_that_reads_the_context_through_an_accessor_is_followed() =>
        Assert.Equal(
            "{\"manifest\":1,\"names\":[{\"kind\":\"step\",\"name\":\"charge\"}],\"unknown\":[]}",
            UnboundNamesOf(
                "await Record(NotGenerated.Amount());",
                "private static readonly IJobContextAccessor Accessor = null!;\n"
                    + "private static Task Record(int amount) => Accessor.JobContext!.RunStepAsync(\"charge\", step => Task.CompletedTask);"
            )
        );

    [Theory]
    [InlineData("", "{\"manifest\":1,\"names\":[{\"kind\":\"step\",\"name\":\"charge\"}],\"unknown\":[]}")]
    [InlineData("private static Task Charge(JobContext ctx, string amount) => Task.CompletedTask;", AllUnknown)]
    public void A_helper_call_that_does_not_bind_is_followed_only_to_its_one_candidate(string overload, string expected) =>
        Assert.Equal(
            expected,
            UnboundNamesOf(
                "await Charge(ctx, NotGenerated.Amount());",
                "private static Task Charge(JobContext ctx, int amount) => ctx.RunStepAsync(\"charge\", step => Task.CompletedTask);\n"
                    + overload
            )
        );

    [Theory]
    [InlineData("await ctx.Record();")]
    [InlineData("await Recording.Record(ctx);")]
    public void An_extension_method_on_the_context_is_followed(string body) => Assert.Equal(Hidden, NamesOf(body, "", Recording));

    [Fact]
    public void An_extension_block_member_on_the_context_is_followed() =>
        Assert.Equal(
            Hidden,
            NamesOf(
                "await ctx.Record();",
                "",
                """
                using System.Threading.Tasks;
                using Acta;

                namespace GeneratorTests;

                public static class Recording
                {
                    extension(JobContext ctx)
                    {
                        public Task Record() => ctx.RunStepAsync("hidden", step => Task.CompletedTask);
                    }
                }
                """
            )
        );

    // A project reference reaches a generator as a compilation of its own or as metadata; neither body is read here.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_extension_method_in_a_referenced_assembly_makes_every_kind_unknown(bool emitted)
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var library = CSharpCompilation.Create(
            "Recording",
            [CSharpSyntaxTree.ParseText(Recording, cancellationToken: ct)],
            References,
            options
        );
        MetadataReference reference = library.ToMetadataReference();
        if (emitted)
        {
            using var image = new MemoryStream();
            Assert.True(library.Emit(image, cancellationToken: ct).Success);
            reference = MetadataReference.CreateFromImage(image.ToArray());
        }

        var handler = CSharpSyntaxTree.ParseText(Source("await ctx.Record();"), cancellationToken: ct);
        var compilation = CSharpCompilation.Create("DurableNameGeneratorTests", [handler], [.. References, reference], options);
        Assert.Empty(compilation.GetDiagnostics(ct).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));

        Assert.Equal(
            AllUnknown,
            ConstantText(CSharpGeneratorDriver.Create(new DurableNameGenerator()).RunGenerators(compilation, ct).GetRunResult())
        );
    }

    // Its receiver is not one of the call's arguments, so the context is not seen handed over and every kind is unknown.
    [Theory]
    [InlineData("")]
    [InlineData("public static Task Record(this JobContext ctx, string value) => Task.CompletedTask;")]
    public void An_extension_call_that_does_not_bind_makes_every_kind_unknown(string overload) =>
        Assert.Equal(
            AllUnknown,
            UnboundNamesOf(
                "await ctx.Record(NotGenerated.Value());",
                "public static Task Record(this JobContext ctx, int value) => ctx.RunStepAsync(\"hidden\", step => Task.CompletedTask);\n"
                    + overload
            )
        );

    [Fact]
    public void An_extension_block_call_that_does_not_bind_makes_every_kind_unknown() =>
        Assert.Equal(
            AllUnknown,
            UnboundNamesOf(
                "await ctx.Record(NotGenerated.Value());",
                "extension(JobContext ctx) { public Task Record(int value) => ctx.RunStepAsync(\"hidden\", step => Task.CompletedTask); }"
            )
        );

    [Fact]
    public void A_local_alias_and_a_member_read_keep_the_context_in_view()
    {
        var text = NamesOf(
            """
            var alias = ctx;
            alias = ctx;
            var either = n > 0 ? ctx : alias;
            _ = ctx.JobId;
            _ = ctx?.JobName;
            await either.RunStepAsync("aliased", step => Task.CompletedTask);
            """
        );

        Assert.Equal("{\"manifest\":1,\"names\":[{\"kind\":\"step\",\"name\":\"aliased\"}],\"unknown\":[]}", text);
    }

    [Fact]
    public void The_text_does_not_depend_on_declaration_order()
    {
        const string Helpers = """
            private static Task Variable(JobContext ctx) => ctx.SetVariableAsync("z", 1);
            private static Task Nothing(JobContext ctx) => Task.CompletedTask;
            """;
        var forward = NamesOf(
            """
            await ctx.WaitSignalAsync("b");
            await Variable(ctx);
            await Nothing(ctx);
            await ctx.RunStepAsync("a", step => Task.CompletedTask, atMostOnce: true);
            await ctx.RunStepAsync("a", step => Task.CompletedTask);
            """,
            Helpers
        );
        var reversed = NamesOf(
            """
            await ctx.RunStepAsync("a", step => Task.CompletedTask);
            await ctx.RunStepAsync("a", step => Task.CompletedTask, atMostOnce: true);
            await Nothing(ctx);
            await Variable(ctx);
            await ctx.WaitSignalAsync("b");
            """,
            string.Join("\n", Helpers.Split('\n').Reverse())
        );

        Assert.Equal(forward, reversed);
        Assert.Equal(
            "{\"manifest\":1,\"names\":["
                + "{\"kind\":\"signal\",\"name\":\"b\"},"
                + "{\"kind\":\"step\",\"name\":\"a\"},"
                + "{\"guard\":\"at-most-once\",\"kind\":\"step\",\"name\":\"a\"},"
                + "{\"kind\":\"variable\",\"name\":\"z\"}"
                + "],\"unknown\":[]}",
            forward
        );
    }

    // The handler's model holds only strings, so the rerun an edit elsewhere causes finds it equal.
    [Fact]
    public void An_edit_to_another_file_leaves_the_handler_step_unchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        var unrelated = CSharpSyntaxTree.ParseText("namespace GeneratorTests; public static class Unrelated { }", cancellationToken: ct);
        var handler = CSharpSyntaxTree.ParseText(Source("await ctx.WaitSignalAsync(\"go\");"), cancellationToken: ct);
        var compilation = Compile(handler, unrelated);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new DurableNameGenerator().AsSourceGenerator()],
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true)
        );

        driver = driver.RunGenerators(compilation, ct);
        var edited = CSharpSyntaxTree.ParseText(
            "namespace GeneratorTests; public static class Unrelated { public const int Edited = 1; }",
            cancellationToken: ct
        );
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(unrelated, edited), ct);

        var outputs = driver.GetRunResult().Results.Single().TrackedSteps[nameof(DurableNameGenerator)].SelectMany(step => step.Outputs);
        Assert.Contains(Assert.Single(outputs).Reason, new[] { IncrementalStepRunReason.Cached, IncrementalStepRunReason.Unchanged });
    }

    [Fact]
    public void An_edit_to_one_handler_leaves_the_file_of_another_cached()
    {
        var ct = TestContext.Current.CancellationToken;
        var kept = CSharpSyntaxTree.ParseText(Source("await ctx.WaitSignalAsync(\"go\");"), cancellationToken: ct);
        var written = CSharpSyntaxTree.ParseText(OtherHandler("before"), cancellationToken: ct);
        var compilation = Compile(kept, written);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new DurableNameGenerator().AsSourceGenerator()],
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true)
        );

        driver = driver.RunGenerators(compilation, ct);
        var edited = CSharpSyntaxTree.ParseText(OtherHandler("after"), cancellationToken: ct);
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(written, edited), ct);

        var reasons = driver
            .GetRunResult()
            .Results.Single()
            .TrackedOutputSteps.SelectMany(steps => steps.Value)
            .SelectMany(step => step.Outputs)
            .Select(output => output.Reason);
        Assert.Equal([IncrementalStepRunReason.Modified, IncrementalStepRunReason.Cached], reasons.Order());

        static string OtherHandler(string signal) =>
            $$"""
                using System.Threading.Tasks;
                using Acta;

                namespace GeneratorTests;

                public static class Other
                {
                    [Job("other")]
                    public static Task Run(JobContext ctx) => ctx.WaitSignalAsync("{{signal}}");
                }
                """;
    }

    // A copy of a file in the project: the errors are the compiler's on the two files and ACTA0101 on both handlers.
    [Fact]
    public void A_handler_declared_twice_fails_no_generator_and_no_generated_file()
    {
        var ct = TestContext.Current.CancellationToken;
        const string Handler = """
            using System.Threading.Tasks;
            using Acta;

            namespace GenTests;

            public static class Handler
            {
                [Job("ship")]
                public static Task Run(JobContext ctx) => ctx.WaitSignalAsync("go");
            }
            """;
        var project = ManifestGeneratorDiagnosticTests
            .Compile(Handler)
            .AddSyntaxTrees(CSharpSyntaxTree.ParseText(Handler, path: "Source - Copy.cs", cancellationToken: ct));

        var driver = CSharpGeneratorDriver
            .Create(new ActaManifestGenerator(), new DurableNameGenerator(), new JobContractGenerator())
            .RunGeneratorsAndUpdateCompilation(project, out var output, out var reported, ct);

        Assert.All(driver.GetRunResult().Results, result => Assert.Null(result.Exception));
        Assert.Equal(["ACTA0101", "ACTA0101"], reported.Select(diagnostic => diagnostic.Id));
        var errors = output.GetDiagnostics(ct).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.NotEmpty(errors);
        Assert.All(errors, error => Assert.Contains(error.Location.SourceTree, project.SyntaxTrees));
    }

    // The handler's text is read again when only a helper's file changes.
    [Fact]
    public void An_edit_to_a_helper_in_another_file_changes_the_handler_text()
    {
        var ct = TestContext.Current.CancellationToken;
        const string Helper = """
            using System.Threading.Tasks;
            using Acta;

            namespace GeneratorTests;

            public static class Waiting
            {
                public static Task WaitAsync(JobContext ctx) => ctx.WaitSignalAsync("before");
            }
            """;
        var helper = CSharpSyntaxTree.ParseText(Helper, cancellationToken: ct);
        var compilation = Compile(CSharpSyntaxTree.ParseText(Source("await Waiting.WaitAsync(ctx);"), cancellationToken: ct), helper);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new DurableNameGenerator());

        driver = driver.RunGenerators(compilation, ct);
        var before = ConstantText(driver.GetRunResult());
        var edited = CSharpSyntaxTree.ParseText(Helper.Replace("\"before\"", "\"after\""), cancellationToken: ct);
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(helper, edited), ct);

        Assert.Equal("{\"manifest\":1,\"names\":[{\"kind\":\"signal\",\"name\":\"before\"}],\"unknown\":[]}", before);
        Assert.Equal(
            "{\"manifest\":1,\"names\":[{\"kind\":\"signal\",\"name\":\"after\"}],\"unknown\":[]}",
            ConstantText(driver.GetRunResult())
        );
    }

    [Fact]
    public void A_generated_descriptor_carries_its_handler_names()
    {
        var descriptors = TestJobsManifest.Descriptors.Descriptors;

        Assert.All(descriptors, descriptor => Assert.NotNull(descriptor.DurableNames));
        Assert.Equal(
            "{\"manifest\":1,\"names\":["
                + "{\"kind\":\"signal\",\"name\":\"go\"},"
                + "{\"kind\":\"variable\",\"name\":\"ran.after\"},"
                + "{\"kind\":\"variable\",\"name\":\"ran.before\"}"
                + "],\"unknown\":[]}",
            descriptors.Single(descriptor => descriptor.JobName == "job-wait-signal").DurableNames
        );
    }

    [Fact]
    public void Every_JobContext_method_that_takes_a_name_has_a_kind()
    {
        var methods = typeof(JobContext)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(method =>
                method
                    .GetParameters()
                    .Any(parameter => parameter.Name is "name" or "groupName" && parameter.ParameterType == typeof(string))
            )
            .Select(method => method.Name)
            .Distinct();

        Assert.All(methods, method => Assert.NotNull(DurableNameCollector.Kind(method)));
    }

    private static string Source(string body, string members = "") =>
        $$"""
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Acta;

            namespace GeneratorTests;

            public sealed record Audit;

            public interface IStep
            {
                Task RunAsync(JobContext ctx);
            }

            public class Steps
            {
                public virtual Task RunAsync(JobContext ctx) => ctx.WaitSignalAsync("virtual");
            }

            public static class Handler
            {
                private static JobContext kept;

                [Job("handler")]
                public static async Task Run(
                    JobContext ctx,
                    string id,
                    string name,
                    int n,
                    bool once,
                    IStep step,
                    CancellationToken ct
                )
                {
                    {{body}}
                }

                private sealed class Holder(JobContext ctx)
                {
                    public JobContext Context { get; } = ctx;
                }

                private sealed class Box
                {
                    public JobContext Context { get; set; }
                }

                private static void Keep(ref JobContext ctx) { }

                private static void Pass<T>(T value) { }

                private static void Many(params object[] values) { }

                private static JobContext Back(JobContext ctx) => ctx;

                {{members}}
            }
            """;

    private static Compilation Compile(params SyntaxTree[] trees)
    {
        var compilation = CSharpCompilation.Create(
            "DurableNameGeneratorTests",
            trees,
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        return compilation;
    }

    private static string NamesOf(string body, string members = "", params string[] files)
    {
        var compilation = Compile([
            CSharpSyntaxTree.ParseText(Source(body, members)),
            .. files.Select(file => CSharpSyntaxTree.ParseText(file)),
        ]);
        return ConstantText(CSharpGeneratorDriver.Create(new DurableNameGenerator()).RunGenerators(compilation).GetRunResult());
    }

    private static string UnboundNamesOf(string body, string members = "")
    {
        var compilation = CSharpCompilation.Create(
            "DurableNameGeneratorTests",
            [CSharpSyntaxTree.ParseText(Source(body, members))],
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        Assert.Contains(compilation.GetDiagnostics(), diagnostic => diagnostic.Id == "CS0103");
        return ConstantText(CSharpGeneratorDriver.Create(new DurableNameGenerator()).RunGenerators(compilation).GetRunResult());
    }

    /// <summary>The text the generator emitted for the one handler, read back from its constant's literal.</summary>
    private static string ConstantText(GeneratorDriverRunResult result) =>
        Assert.Single(result.GeneratedTrees).GetRoot().DescendantNodes().OfType<LiteralExpressionSyntax>().Single().Token.ValueText;
}
