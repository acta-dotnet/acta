using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Xunit;
using static Acta.Tests.Generators.ManifestGeneratorDiagnosticTests;

namespace Acta.Tests.Generators;

/// <summary>
/// The whole of what a manifest diagnostic says: its id, severity and message, and the file and span it points at, for one
/// diagnostic of each place the generator reports from.
/// </summary>
public sealed class ManifestDiagnosticReportTests
{
    /// <summary>
    /// <paramref name="marked"/> stands each span a diagnostic points at between <c>[|</c> and <c>|]</c>, and
    /// <paramref name="messages"/> holds the message of each in the same order.
    /// </summary>
    [Theory]
    // A [Schedule] with no [Job], which has a source output of its own.
    [InlineData(
        "ACTA0121",
        DiagnosticSeverity.Error,
        GenTestsNamespace,
        """
            using Acta;
            public static class Handler { [Schedule("nightly", "1h")] public static void [|Run|]() { } }
            """,
        "Method `Run` declares `[Schedule]` without `[Job]`. A schedule rides a job definition; add `[Job(\"...\")]` to the method."
    )]
    // The handler's signature.
    [InlineData(
        "ACTA0103",
        DiagnosticSeverity.Error,
        GenTestsNamespace,
        """
            using Acta;
            public static class Handler { [Job("sync")] public static void [|Run|](System.IServiceProvider input) { } }
            """,
        "`[Job]` method `Run` declares its input as `System.IServiceProvider`, which is a forbidden framework type. The first parameter is `TIn` (use a parameterless record, e.g. `record Reconcile;`, for payload-less jobs); `JobContext`, `CancellationToken`, `IServiceProvider`, `Task`/`ValueTask`, and ref-like types are reserved."
    )]
    // The [Job] arguments.
    [InlineData(
        "ACTA0105",
        DiagnosticSeverity.Error,
        GenTestsNamespace,
        """
            using Acta;
            public static class Handler { [Job("sync", MaxAttempts = 0)] public static void [|Run|]() { } }
            """,
        "`[Job]` argument `MaxAttempts` value `0` is invalid. The failure budget is from 1 to 32767; a job that must not give up reschedules with ctx.RescheduleAsync, which charges no failure. The framework default is used until corrected."
    )]
    // The handler's signature against its schedules.
    [InlineData(
        "ACTA0123",
        DiagnosticSeverity.Error,
        GenTestsNamespace,
        """
            using Acta;
            public static class Orders { public sealed record Line(int Id); }
            public static class Handler { [Job("sync")] [Schedule("nightly", "1h")] public static void [|Run|](Orders.Line input) { } }
            """,
        "`[Job]` method `Run` declares one or more `[Schedule]` but its input `Orders.Line` has no accessible parameterless constructor. A scheduled job, permanent or per-occurrence, seeds its payload from `new Line()`; give the input a parameterless constructor or use a parameterless record (e.g. `record Reconcile;`)."
    )]
    // The job's name.
    [InlineData(
        "ACTA0102",
        DiagnosticSeverity.Error,
        GenTestsNamespace,
        """
            using Acta;
            public static class Handler { [Job("Sync")] public static void [|Run|]() { } }
            """,
        "`[Job(\"Sync\")]` is not a valid JobName. Names are dotted kebab-case (`[a-z][a-z0-9-]*` segments joined by `.`, no trailing dash), at most 128 chars; the `sys.` prefix is reserved for system jobs."
    )]
    // A schedule of the job.
    [InlineData(
        "ACTA0122",
        DiagnosticSeverity.Error,
        GenTestsNamespace,
        """
            using Acta;
            public static class Handler { [Job("sync")] [Schedule("nightly", "soon")] public static void [|Run|]() { } }
            """,
        "`[Schedule(\"nightly\")]` on `[Job(\"sync\")]` expression `\"soon\"` is not a valid cron expression (Cronos dialect, 5 or 6 fields) or an interval of whole milliseconds, at least one second, and no years or months (e.g. `\"5m\"`, `\"PT5M\"`, or `\"P1D\"`)."
    )]
    // The jobs of one manifest against each other: their names, their input types, their generated members.
    [InlineData(
        "ACTA0101",
        DiagnosticSeverity.Error,
        GenTestsNamespace,
        """
            using Acta;
            namespace Shop;
            public static class Cards
            {
                public static class Billing { [Job("sync")] public static void [|Charge|]() { } }
                [Job("sync")] public static void [|Refund|]() { }
            }
            """,
        "Duplicate `[Job(\"sync\")]` name on `Shop.Cards.Billing.Charge`. Job names are unique within the manifest.",
        "Duplicate `[Job(\"sync\")]` name on `Shop.Cards.Refund`. Job names are unique within the manifest."
    )]
    [InlineData(
        "ACTA0104",
        DiagnosticSeverity.Warning,
        GenTestsNamespace,
        """
            using Acta;
            namespace Shop;
            public sealed record Order(int Id);
            public static class Cards
            {
                [Job("charge")] public static void [|Charge|](Order input) { }
                [Job("refund")] public static void [|Refund|](Order input) { }
            }
            """,
        "Input type `Shop.Order` is declared by multiple `[Job]` handlers in this manifest; typed enqueue cannot resolve a unique route from it. Give the jobs distinct input types, or enqueue them through the generated call, which names the job: `Charge(...)` on the manifest.",
        "Input type `Shop.Order` is declared by multiple `[Job]` handlers in this manifest; typed enqueue cannot resolve a unique route from it. Give the jobs distinct input types, or enqueue them through the generated call, which names the job: `Refund(...)` on the manifest."
    )]
    [InlineData(
        "ACTA0106",
        DiagnosticSeverity.Warning,
        GenTestsNamespace,
        """
            using Acta;
            public static class Handler { [Job("descriptors")] public static void [|Run|]() { } }
            """,
        "`[Job(\"descriptors\")]` produces generated member `Descriptors`, which collides with another job's in this manifest, or with `Descriptors`, the manifest type name, or an `object` member, once separators are removed and case is ignored (e.g. `send-mail` and `sendmail`, or `descriptors`). Rename the job for a call factory; the colliding members are omitted (`Descriptors` and the typed/raw enqueue paths are unaffected)."
    )]
    // How often the job's schedules fire.
    [InlineData(
        "ACTA0108",
        DiagnosticSeverity.Warning,
        GenTestsNamespace,
        """
            using Acta;
            public static class Handler { [Job("sync")] [Schedule("tick", "5s")] public static void [|Run|]() { } }
            """,
        "`[Schedule(\"tick\")]` on `[Job(\"sync\")]` fires every `5s`, 6,307,200 times a year, and every firing makes a new job, kept for its `Retention`, and writes events, kept for `JobsOptions.Retention`. State both on the job, for example `EventRecording = EventRecording.Failures, Retention = \"1d\"`: `Failures` keeps failed attempts and control actions, `EventRecording.Audit` keeps every event."
    )]
    // A namespace declared on the assembly, and one declared on a class.
    [InlineData(
        "ACTA0153",
        DiagnosticSeverity.Error,
        null,
        """
            using Acta;
            [assembly: [|JobNamespace("bad_name")|]]
            """,
        "`[assembly: JobNamespace(\"bad_name\")]` is not a valid namespace name. Names are dotted kebab-case (`[a-z][a-z0-9-]*` segments joined by `.`, no trailing dash), at most 64 chars; `sys` and the `sys.` prefix are reserved for the system namespace."
    )]
    [InlineData(
        "ACTA0153",
        DiagnosticSeverity.Error,
        GenTestsNamespace,
        """
            using Acta;
            [[|JobNamespace("bad_name")|]] public static class Handler { }
            """,
        "`[JobNamespace(\"bad_name\")]` is not a valid namespace name. Names are dotted kebab-case (`[a-z][a-z0-9-]*` segments joined by `.`, no trailing dash), at most 64 chars; `sys` and the `sys.` prefix are reserved for the system namespace."
    )]
    // A job with no namespace, in a project that declares none and in one that declares one on another class.
    [InlineData(
        "ACTA0154",
        DiagnosticSeverity.Error,
        null,
        """
            using Acta;
            public static class Handler { [Job("sync")] public static void [|Run|]() { } }
            """,
        "This project has jobs and declares no namespace. Add [assembly: JobNamespace(\"...\")] with the name its jobs are stored under. The name also names the class generated for the worker: \"shipping\" gives ShippingJobs, for AddWorker<ShippingJobs>()."
    )]
    [InlineData(
        "ACTA0155",
        DiagnosticSeverity.Error,
        null,
        """
            using Acta;
            [JobNamespace("cards")] public static class Cards { [Job("charge")] public static void Charge() { } }
            public static class Payouts { [Job("pay")] public static void [|Pay|]() { } [Job("hold")] public static void Hold() { } }
            """,
        "This job's class declares no namespace and the project has no default. Add [JobNamespace(\"...\")] to the class, or [assembly: JobNamespace(\"...\")] for the classes that declare none."
    )]
    // Two namespaces with one manifest name, and a type of the project with a manifest's name.
    [InlineData(
        "ACTA0156",
        DiagnosticSeverity.Error,
        null,
        """
            using Acta;
            [[|JobNamespace("a-b")|]] public static class Cards { [Job("charge")] public static void Charge() { } }
            [[|JobNamespace("a.b")|]] public static class Payouts { [Job("pay")] public static void Pay() { } }
            """,
        "Namespaces \"a-b\" and \"a.b\" cannot share a project: their manifests would be named alike (ABJobs). Rename one of them.",
        "Namespaces \"a-b\" and \"a.b\" cannot share a project: their manifests would be named alike (ABJobs). Rename one of them."
    )]
    [InlineData(
        "ACTA0159",
        DiagnosticSeverity.Error,
        GenTestsNamespace,
        """
            using Acta;
            namespace GenTests;
            public static class [|GenTestsJobs|] { [Job("sync")] public static void Run() { } }
            """,
        "`GenTestsJobs` is the name of the class Acta generates for the namespace \"gen-tests\", the one `AddWorker<GenTestsJobs>()` takes. Rename this type, for example to `GenTestsHandlers`."
    )]
    // A payload format's declaration.
    [InlineData(
        "ACTA0131",
        DiagnosticSeverity.Error,
        GenTestsNamespace,
        """
            using Acta;
            [JobPayloadFormatDeclaration(200, "packed")] public sealed class [|Packed|] { }
            """,
        "`[JobPayloadFormatDeclaration(200, \"packed\")]` decorates a class that does not implement `IJobPayloadSerializer`. The attributed class is the serializer for the format."
    )]
    public void A_diagnostic_states_its_problem_at_its_place(
        string id,
        DiagnosticSeverity severity,
        string? jobNamespace,
        string marked,
        params string[] messages
    )
    {
        var (source, spans) = ReadMarks(marked);

        var result = RunGenerator(source, "GenTests", jobNamespace: jobNamespace);

        Assert.Equal(spans.Length, messages.Length);
        Assert.Equal(
            spans.Zip(messages, (span, message) => (id, severity, message, "Source.cs", span)),
            result.Diagnostics.Select(d =>
                (d.Id, d.Severity, d.GetMessage(CultureInfo.InvariantCulture), d.Location.GetLineSpan().Path, d.Location.SourceSpan)
            )
        );
    }

    // A #pragma reaches only a diagnostic whose location is in a syntax tree, not one placed by path and span alone. The
    // driver keeps the diagnostic it silences, marked as suppressed, and the compiler leaves it out of the build.
    [Theory]
    [InlineData("", "", false)]
    [InlineData("#pragma warning disable ACTA0108", "#pragma warning restore ACTA0108", true)]
    public void A_pragma_around_a_job_suppresses_its_ACTA0108(string before, string after, bool suppressed)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
            {{before}}
                [Job("sync")]
                [Schedule("tick", "5s")]
                public static void Run() { }
            {{after}}
            }
            """
        );

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(("ACTA0108", suppressed), (diagnostic.Id, diagnostic.IsSuppressed));
    }

    /// <summary><paramref name="marked"/> without its marks, and the spans they stood around, in order.</summary>
    private static (string Source, TextSpan[] Spans) ReadMarks(string marked)
    {
        var parts = marked.Split(["[|", "|]"], StringSplitOptions.None);
        var spans = new List<TextSpan>();
        for (var i = 1; i < parts.Length; i += 2)
        {
            spans.Add(new TextSpan(parts.Take(i).Sum(part => part.Length), parts[i].Length));
        }
        return (string.Concat(parts), [.. spans]);
    }
}
