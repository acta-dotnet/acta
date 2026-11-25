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
            public static Task Record(this JobContext context) => context.RunStepAsync("hidden", (step, ct) => Task.CompletedTask);
        }
        """;

    private static readonly MetadataReference[] References =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Append(typeof(JobContext).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => MetadataReference.CreateFromFile(path)),
    ];

    [Fact]
    public void Each_kind_is_collected_with_its_guard_in_ordinal_order()
    {
        var text = NamesOf(
            """
            await ctx.RunStepAsync("charge-card", (step, ct) => Task.CompletedTask, o => o.AtMostOnce(), ct);
            await ctx.RunStepWithCheckAsync("ship", (step, ct) => Task.CompletedTask, (step, ct) => Task.FromResult(false), ct);
            await ctx.WaitSignalAsync("approved", ct);
            await ctx.SleepAsync("cool-down", TimeSpan.FromMinutes(1), ct: ct);
            await ctx.SetVariableAsync("stage", 1, ct);
            await ctx.CallChildAsync("audit", new Audit(), ct);
            await ctx.MapAsync("orders", new[] { 1, 2 }, i => i, i => new Audit(), ct);
            """
        );

        Assert.Equal(
            "{\"manifest\":1,\"names\":["
                + "{\"kind\":\"child\",\"name\":\"audit\"},"
                + "{\"kind\":\"child\",\"name\":\"orders/{}\"},"
                + "{\"kind\":\"signal\",\"name\":\"approved\"},"
                + "{\"guard\":\"at-most-once\",\"kind\":\"step\",\"name\":\"charge-card\"},"
                + "{\"guard\":\"check\",\"kind\":\"step\",\"name\":\"ship\"},"
                + "{\"kind\":\"timer\",\"name\":\"cool-down\"},"
                + "{\"kind\":\"variable\",\"name\":\"stage\"}"
                + "],\"unknown\":[]}",
            text
        );
    }

    // A name is canonical as the run stores it, and each interpolation hole is written {}.
    [Theory]
    [InlineData(
        "await ctx.RunStepAsync($\"item-{id}\", (step, ct) => Task.CompletedTask, ct);",
        "{\"kind\":\"step\",\"name\":\"item-{}\"}"
    )]
    [InlineData("await ctx.SetVariableAsync($\"Batch-{n}.part-{id:x}\", 1, ct);", "{\"kind\":\"variable\",\"name\":\"batch-{}.part-{}\"}")]
    [InlineData(
        "await ctx.MapAsync($\"shard-{n}\", new[] { 1 }, i => i, i => new Audit(), ct);",
        "{\"kind\":\"child\",\"name\":\"shard-{}/{}\"}"
    )]
    [InlineData(
        "await ctx.RunStepAsync(\" Charge-Card \", (step, ct) => Task.CompletedTask, ct);",
        "{\"kind\":\"step\",\"name\":\"charge-card\"}"
    )]
    [InlineData(
        "const string signal = \"approved\"; await ctx.WaitSignalAsync(signal, ct);",
        "{\"kind\":\"signal\",\"name\":\"approved\"}"
    )]
    public void A_constant_or_an_interpolation_is_a_name(string body, string entry) =>
        Assert.Equal($"{{\"manifest\":1,\"names\":[{entry}],\"unknown\":[]}}", NamesOf(body));

    [Theory]
    [InlineData("o => o.AtMostOnce()", "{\"guard\":\"at-most-once\",\"kind\":\"step\",\"name\":\"pay\"}")]
    [InlineData("o => { o.AtMostOnce(); }", "{\"guard\":\"at-most-once\",\"kind\":\"step\",\"name\":\"pay\"}")]
    [InlineData("null", "{\"kind\":\"step\",\"name\":\"pay\"}")]
    [InlineData("_ => { }", "{\"kind\":\"step\",\"name\":\"pay\"}")]
    [InlineData("o => { if (n > 0) o.AtMostOnce(); }", "{\"guard\":\"unknown\",\"kind\":\"step\",\"name\":\"pay\"}")]
    [InlineData("configure", "{\"guard\":\"unknown\",\"kind\":\"step\",\"name\":\"pay\"}")]
    public void A_step_guard_is_read_from_its_options(string configure, string entry) =>
        Assert.Equal(
            $"{{\"manifest\":1,\"names\":[{entry}],\"unknown\":[]}}",
            NamesOf($"await ctx.RunStepAsync(\"pay\", (step, ct) => Task.CompletedTask, {configure}, ct);")
        );

    [Theory]
    [InlineData("await ctx.WaitSignalAsync(name, ct);", "signal")]
    [InlineData("await ctx.RunStepAsync($\"{id}\", (step, ct) => Task.CompletedTask, ct);", "step")]
    [InlineData("await ctx.SleepAsync(name.ToUpperInvariant(), TimeSpan.Zero, ct: ct);", "timer")]
    [InlineData("await ctx.MapAsync(name, new[] { 1 }, i => i, i => new Audit(), ct);", "child")]
    public void A_name_built_wholly_at_run_time_makes_its_kind_unknown(string body, string kind) =>
        Assert.Equal($"{{\"manifest\":1,\"names\":[],\"unknown\":[\"{kind}\"]}}", NamesOf(body));

    [Theory]
    [InlineData("await ctx.SetVariableAsync(\"sys.progress\", 1, ct);")]
    [InlineData("await ctx.RunStepAsync($\"SYS.{id}\", (step, ct) => Task.CompletedTask, ct);")]
    [InlineData("await ctx.WaitSignalAsync(\" Sys \", ct);")]
    [InlineData("await ctx.MapAsync(\"sys\", new[] { 1 }, i => i, i => new Audit(), ct);")]
    public void A_system_name_is_not_collected(string body) => Assert.Equal(Empty, NamesOf(body));

    [Fact]
    public void A_name_in_a_lambda_or_a_local_function_is_collected()
    {
        var text = NamesOf(
            """
            await ctx.RunStepAsync("outer", async (step, ct) => await ctx.SetVariableAsync("inner", 1));
            await Local(ctx);

            static Task Local(JobContext context) => context.WaitSignalAsync("local");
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
            private static Task Charge(JobContext context, CancellationToken ct) =>
                context.RunStepAsync("charge", (step, ct) => Task.CompletedTask, ct);

            private static async Task Loop(JobContext context, int left)
            {
                await context.SetVariableAsync("left", left);
                if (left > 0)
                {
                    await Loop(context, left - 1);
                }
            }
            """,
            """
            using System.Threading.Tasks;
            using Acta;

            namespace GeneratorTests;

            public sealed class Shipping
            {
                public Task ShipAsync(JobContext context) => context.WaitSignalAsync("shipped");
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

    [Theory]
    [InlineData(8, "{\"manifest\":1,\"names\":[{\"kind\":\"signal\",\"name\":\"deepest\"}],\"unknown\":[]}")]
    [InlineData(9, AllUnknown)]
    public void A_helper_more_than_eight_calls_deep_makes_every_kind_unknown(int depth, string expected)
    {
        var helpers = Enumerable
            .Range(1, depth)
            .Select(i =>
                i < depth
                    ? $"private static Task Helper{i}(JobContext context) => Helper{i + 1}(context);"
                    : $"private static Task Helper{i}(JobContext context) => context.WaitSignalAsync(\"deepest\");"
            );

        Assert.Equal(expected, NamesOf("await Helper1(ctx);", string.Join("\n", helpers)));
    }

    [Theory]
    [InlineData("await ((Func<JobContext, Task>)(context => Task.CompletedTask))(ctx);")]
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
    [InlineData("Func<string, CancellationToken, Task> wait = ctx.WaitSignalAsync;")]
    [InlineData("await new Steps().RunAsync(ctx);")]
    public void A_context_that_escapes_makes_every_kind_unknown(string body) => Assert.Equal(AllUnknown, NamesOf(body));

    [Theory]
    [InlineData("ArgumentNullException.ThrowIfNull(ctx);")]
    [InlineData("if (ctx is null) { return; }")]
    [InlineData("if (ctx is not null) { await ctx.WaitSignalAsync(\"sys.none\", ct); }")]
    [InlineData("if (ctx == null) { return; }")]
    public void A_null_check_on_the_context_is_not_an_escape(string body) => Assert.Equal(Empty, NamesOf(body));

    // NotGenerated stands for a generated job call: another generator's output, absent from the compilation a generator
    // reads, so the context call does not bind and its name is read from the methods it may name.
    [Theory]
    [InlineData("await ctx.CallChildAsync(\"echo\", NotGenerated.Echo(), ct);", "{\"kind\":\"child\",\"name\":\"echo\"}", "")]
    [InlineData("await ctx.CallChildAsync(name: \"echo\", NotGenerated.Echo(), ct);", "{\"kind\":\"child\",\"name\":\"echo\"}", "")]
    [InlineData("await ctx.CallChildAsync($\"echo-{id}\", NotGenerated.Echo(), ct);", "{\"kind\":\"child\",\"name\":\"echo-{}\"}", "")]
    [InlineData("await ctx.CallChildAsync(name, NotGenerated.Echo(), ct);", "", "\"child\"")]
    [InlineData("await ctx.WaitChildAsync(NotGenerated.Child(), ct);", "", "")]
    [InlineData(
        "await ctx.MapAsync(\"orders\", new[] { 1 }, i => i, i => NotGenerated.Echo(i), ct);",
        "{\"kind\":\"child\",\"name\":\"orders/{}\"}",
        ""
    )]
    [InlineData(
        "await ctx.RunStepAsync(\"pay\", NotGenerated.Body, ct);",
        "{\"guard\":\"unknown\",\"kind\":\"step\",\"name\":\"pay\"}",
        ""
    )]
    [InlineData(
        "await ctx.RunStepWithCheckAsync(\"ship\", NotGenerated.Body, NotGenerated.Check, ct);",
        "{\"guard\":\"check\",\"kind\":\"step\",\"name\":\"ship\"}",
        ""
    )]
    public void A_context_call_that_does_not_bind_is_read_from_its_candidates(string body, string entry, string unknown) =>
        Assert.Equal($"{{\"manifest\":1,\"names\":[{entry}],\"unknown\":[{unknown}]}}", UnboundNamesOf(body));

    [Theory]
    [InlineData("", "{\"manifest\":1,\"names\":[{\"kind\":\"step\",\"name\":\"charge\"}],\"unknown\":[]}")]
    [InlineData("private static Task Charge(JobContext context, string amount) => Task.CompletedTask;", AllUnknown)]
    public void A_helper_call_that_does_not_bind_is_followed_only_to_its_one_candidate(string overload, string expected) =>
        Assert.Equal(
            expected,
            UnboundNamesOf(
                "await Charge(ctx, NotGenerated.Amount());",
                "private static Task Charge(JobContext context, int amount) => context.RunStepAsync(\"charge\", (step, ct) => Task.CompletedTask);\n"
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
                    extension(JobContext context)
                    {
                        public Task Record() => context.RunStepAsync("hidden", (step, ct) => Task.CompletedTask);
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
    [InlineData("public static Task Record(this JobContext context, string value) => Task.CompletedTask;")]
    public void An_extension_call_that_does_not_bind_makes_every_kind_unknown(string overload) =>
        Assert.Equal(
            AllUnknown,
            UnboundNamesOf(
                "await ctx.Record(NotGenerated.Value());",
                "public static Task Record(this JobContext context, int value) => context.RunStepAsync(\"hidden\", (step, ct) => Task.CompletedTask);\n"
                    + overload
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
            await either.RunStepAsync("aliased", (step, ct) => Task.CompletedTask, ct);
            """
        );

        Assert.Equal("{\"manifest\":1,\"names\":[{\"kind\":\"step\",\"name\":\"aliased\"}],\"unknown\":[]}", text);
    }

    [Fact]
    public void The_text_does_not_depend_on_declaration_order()
    {
        const string Helpers = """
            private static Task Variable(JobContext context) => context.SetVariableAsync("z", 1);
            private static Task Nothing(JobContext context) => Task.CompletedTask;
            """;
        var forward = NamesOf(
            """
            await ctx.WaitSignalAsync("b", ct);
            await Variable(ctx);
            await Nothing(ctx);
            await ctx.RunStepAsync("a", (step, ct) => Task.CompletedTask, o => o.AtMostOnce(), ct);
            await ctx.RunStepAsync("a", (step, ct) => Task.CompletedTask, ct);
            """,
            Helpers
        );
        var reversed = NamesOf(
            """
            await ctx.RunStepAsync("a", (step, ct) => Task.CompletedTask, ct);
            await ctx.RunStepAsync("a", (step, ct) => Task.CompletedTask, o => o.AtMostOnce(), ct);
            await Nothing(ctx);
            await Variable(ctx);
            await ctx.WaitSignalAsync("b", ct);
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
        var handler = CSharpSyntaxTree.ParseText(Source("await ctx.WaitSignalAsync(\"go\", ct);"), cancellationToken: ct);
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
                public static Task WaitAsync(JobContext context) => context.WaitSignalAsync("before");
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
                Task RunAsync(JobContext context);
            }

            public class Steps
            {
                public virtual Task RunAsync(JobContext context) => context.WaitSignalAsync("virtual");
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
                    Action<StepOptionsBuilder> configure,
                    IStep step,
                    CancellationToken ct
                )
                {
                    {{body}}
                }

                private sealed class Holder(JobContext context)
                {
                    public JobContext Context { get; } = context;
                }

                private sealed class Box
                {
                    public JobContext Context { get; set; }
                }

                private static void Keep(ref JobContext context) { }

                private static void Pass<T>(T value) { }

                private static void Many(params object[] values) { }

                private static JobContext Back(JobContext context) => context;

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
