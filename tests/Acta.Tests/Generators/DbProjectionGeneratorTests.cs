using Acta.Generators.Internal;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Acta.Tests.Generators;

public sealed class DbProjectionGeneratorTests
{
    private const string Stubs = """
        #nullable enable

        namespace Acta
        {
            using System;
            using System.Data;

            [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
            internal sealed class DbProjectionAttribute : Attribute
            {
                public bool ByName { get; set; }
            }

            internal static class DbCellCoercion
            {
                public static DateTime GetDateTimeUtc(this IDataRecord reader, int ordinal) => default;
                public static bool GetBooleanCell(this IDataRecord reader, int ordinal) => default;
                public static byte GetByteFromNumeric(this IDataRecord reader, int ordinal) => default;
                public static int GetInt32Cell(this IDataRecord reader, int ordinal) => default;
                public static long GetInt64Cell(this IDataRecord reader, int ordinal) => default;
            }
        }

        """;

    [Fact]
    public void Record_projection_binds_by_position_by_default()
    {
        var (result, compilation) = RunGenerator(
            """
            namespace GenTests;
            using System;
            using Acta;

            internal enum ProjectionAction : byte
            {
                Inserted = 1,
            }

            [DbProjection]
            internal sealed record EnqueueOutcomeRow(int Ordinal, long JobId, Guid JobRef, ProjectionAction Action);
            """
        );

        AssertNoCompileErrors(compilation);
        var source = SingleGeneratedSource(result, "BindEnqueueOutcomeRow");
        Assert.Contains("internal static partial class DbProjectionBinder", source);
        Assert.Contains("public static global::GenTests.EnqueueOutcomeRow BindEnqueueOutcomeRow(DbDataReader r)", source);
        Assert.Contains("Ordinal: r.GetInt32Cell(0)", source);
        Assert.Contains("JobId: r.GetInt64Cell(1)", source);
        Assert.Contains("JobRef: r.GetGuid(2)", source);
        Assert.Contains("Action: (global::GenTests.ProjectionAction)r.GetByteFromNumeric(3)", source);
        Assert.Contains("internal static void __ActaTryResolveDbProjection<T>(ref Func<DbDataReader, T>? read, string? ledger)", source);
        Assert.Contains("if (typeof(T) == typeof(global::GenTests.EnqueueOutcomeRow))", source);
        Assert.Contains(
            "read = (Func<DbDataReader, T>)(object)(Func<DbDataReader, global::GenTests.EnqueueOutcomeRow>)BindEnqueueOutcomeRow;",
            source
        );

        var resolver = SingleGeneratedSource(result, "TryResolveGenerated");
        Assert.Contains("namespace Acta;", resolver);
        Assert.Contains("public static Func<DbDataReader, T> Resolve<T>(string? ledger = null)", resolver);
        Assert.Contains("global::GenTests.DbProjectionBinder.__ActaTryResolveDbProjection(ref read, ledger);", resolver);
    }

    [Fact]
    public void Code_member_decodes_through_FromId_and_a_plain_enum_casts()
    {
        var (result, compilation) = RunGenerator(
            """
            namespace GenTests;
            using System;
            using Acta;

            [AttributeUsage(AttributeTargets.Enum)]
            internal sealed class CodeKindAttribute(string kind) : Attribute
            {
                public string Kind { get; } = kind;
            }

            [CodeKind("open")]
            internal enum OpenCode : byte
            {
                Unspecified = 0,
                Known = 10,
            }

            internal static class OpenCodeExtensions
            {
                public static OpenCode FromId(byte id) => id == 10 ? OpenCode.Known : OpenCode.Unspecified;
            }

            internal enum PlainCode : byte
            {
                Known = 10,
            }

            [DbProjection]
            internal sealed record CodedRow(OpenCode Open, OpenCode? MaybeOpen, PlainCode Plain);
            """
        );

        AssertNoCompileErrors(compilation);
        var source = SingleGeneratedSource(result, "BindCodedRow");
        Assert.Contains("Open: global::GenTests.OpenCodeExtensions.FromId(r.GetByteFromNumeric(0))", source);
        Assert.Contains("MaybeOpen: r.IsDBNull(1) ? null : global::GenTests.OpenCodeExtensions.FromId(r.GetByteFromNumeric(1))", source);
        Assert.Contains("Plain: (global::GenTests.PlainCode)r.GetByteFromNumeric(2)", source);
    }

    [Fact]
    public void A_type_the_code_resolves_binds_by_name_without_an_attribute()
    {
        var (result, compilation) = RunGenerator(
            """
            namespace GenTests;
            using Acta;

            internal sealed record ExternalOutcome(int Id, string DisplayName);

            internal static class Caller
            {
                internal static object Read() => DbProjectionResolver.Resolve<ExternalOutcome>();
            }
            """
        );

        AssertNoCompileErrors(compilation);
        var source = SingleGeneratedSource(result, "BindExternalOutcome");
        Assert.Contains(
            "DbProjectionResolver.ByName<global::GenTests.ExternalOutcome>(\"ExternalOutcome\", \"id,display_name\", BindExternalOutcome, ledger);",
            source
        );
    }

    [Fact]
    public void A_declared_projection_keeps_its_binding_when_the_code_also_resolves_it()
    {
        var (result, compilation) = RunGenerator(
            """
            namespace GenTests;
            using Acta;

            [DbProjection]
            internal sealed record PositionalRow(int Id, string Name);

            internal static class Caller
            {
                internal static object Read() => DbProjectionResolver.Resolve<PositionalRow>();
            }
            """
        );

        AssertNoCompileErrors(compilation);
        var source = SingleGeneratedSource(result, "BindPositionalRow");
        Assert.Contains("(Func<DbDataReader, global::GenTests.PositionalRow>)BindPositionalRow;", source);
        Assert.DoesNotContain("DbProjectionResolver.ByName<global::GenTests.PositionalRow>", source);
    }

    [Fact]
    public void Class_projection_emits_nullable_bytes_and_utc_reads()
    {
        var (result, compilation) = RunGenerator(
            """
            namespace GenTests;
            using System;
            using Acta;

            [DbProjection]
            internal sealed class PayloadRow(
                int Id,
                string? Name,
                byte[] Payload,
                DateTime CreatedAtUtc,
                DateTime? AvailableAtUtc);
            """
        );

        AssertNoCompileErrors(compilation);
        var source = SingleGeneratedSource(result, "BindPayloadRow");
        Assert.Contains("Id: r.GetInt32Cell(0)", source);
        Assert.Contains("Name: r.IsDBNull(1) ? null : r.GetString(1)", source);
        Assert.Contains("Payload: (byte[])r.GetValue(2)", source);
        Assert.Contains("CreatedAtUtc: r.GetDateTimeUtc(3)", source);
        Assert.Contains("AvailableAtUtc: r.IsDBNull(4) ? null : r.GetDateTimeUtc(4)", source);
    }

    [Fact]
    public void Nested_projection_errors_ACTA0501()
    {
        var (result, _) = RunGenerator(
            """
            namespace GenTests;
            using Acta;

            internal static partial class Operation
            {
                [DbProjection]
                private sealed record PrivateRow(int Id);
            }
            """
        );

        var error = Assert.Single(result.Diagnostics, d => d.Id == "ACTA0501");
        Assert.Contains("top-level", error.GetMessage());
    }

    [Fact]
    public void ByName_projection_reads_each_parameter_from_its_snake_case_column()
    {
        var (result, compilation) = RunGenerator(
            """
            namespace GenTests;
            using System;
            using Acta;

            [DbProjection(ByName = true)]
            internal sealed record ListRow(long JobId, string JobNamespace, DateTime CreatedAtUtc);
            """
        );

        AssertNoCompileErrors(compilation);
        var source = SingleGeneratedSource(result, "BindListRow");
        Assert.Contains(
            "read = (Func<DbDataReader, T>)(object)global::Acta.DbProjectionResolver.ByName<global::GenTests.ListRow>(\"ListRow\", \"job_id,job_namespace,created_at_utc\", BindListRow, ledger);",
            source
        );
    }

    [Fact]
    public void An_init_property_the_constructor_does_not_take_is_read_from_its_own_column()
    {
        var (result, compilation) = RunGenerator(
            """
            namespace GenTests;
            using Acta;

            [DbProjection(ByName = true)]
            public sealed class InvoiceRow
            {
                public long InvoiceId { get; init; }
                public string? PrinterName { get; init; }
                public string? Internal { get; internal init; }
                public bool Printed => PrinterName is not null;

                public InvoiceRow(long InvoiceId) => this.InvoiceId = InvoiceId;
            }
            """
        );

        AssertNoCompileErrors(compilation);
        var source = SingleGeneratedSource(result, "BindInvoiceRow");
        Assert.Contains("InvoiceId: r.GetInt64Cell(o[0])", source);
        Assert.Contains("PrinterName = r.IsDBNull(o[1]) ? null : r.GetString(o[1])", source);
        Assert.Contains("\"invoice_id,printer_name\"", source);
    }

    [Fact]
    public void Ref_members_build_from_their_guid_column_and_the_resolved_ledger()
    {
        var (result, compilation) = RunGenerator(
            """
            namespace Acta
            {
                public readonly record struct JobRef(System.Guid Value, string? Ledger = null);
            }

            namespace GenTests
            {
                using Acta;

                [DbProjection(ByName = true)]
                internal sealed record DetailRow(JobRef JobRef, JobRef? ParentJobRef, System.Guid JobKey);
            }
            """
        );

        AssertNoCompileErrors(compilation);
        var source = SingleGeneratedSource(result, "BindDetailRow");
        Assert.Contains("\"DetailRow\", \"job_ref,parent_job_ref,job_key\", BindDetailRow, ledger", source);
        Assert.Contains("BindDetailRow(DbDataReader r, int[] o, string? l)", source);
        Assert.Contains("JobRef: new global::Acta.JobRef(r.GetGuid(o[0]), l)", source);
        Assert.Contains("ParentJobRef: r.IsDBNull(o[1]) ? null : new global::Acta.JobRef(r.GetGuid(o[1]), l)", source);
        Assert.Contains("JobKey: r.GetGuid(o[2])", source);
    }

    /// <summary>
    /// A row Acta reads holds bare refs when its resolve names no ledger, and refs addressed to the one it names, by name
    /// and by position alike.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("eu")]
    public void A_resolved_row_addresses_its_refs_to_the_ledger_it_was_resolved_with(string? ledger)
    {
        var value = Guid.CreateVersion7();

        var byName = Read(
            DbProjectionResolver.Resolve<ListChildJobsByNameItem>(ledger),
            ("job_id", 7L),
            ("job_ref", value),
            ("idempotency_key", "a")
        );
        var byPosition = Read(DbProjectionResolver.Resolve<EnqueueJobRow>(ledger), ("o", 0), ("i", 7L), ("r", value), ("a", (byte)1));

        Assert.Equal(new JobRef(value, ledger), byName.JobRef);
        Assert.Equal(new JobRef(value, ledger), byPosition.JobRef);
        Assert.Equal(ledger, byPosition.JobRef.Ledger);
    }

    private static T Read<T>(Func<System.Data.Common.DbDataReader, T> read, params (string Name, object Value)[] columns)
    {
        var table = new System.Data.DataTable();
        foreach (var (name, value) in columns)
        {
            table.Columns.Add(name, value.GetType());
        }
        table.Rows.Add([.. columns.Select(column => column.Value)]);
        using var reader = table.CreateDataReader();
        reader.Read();
        return read(reader);
    }

    [Fact]
    public void Unsupported_projection_parameter_errors_ACTA0501()
    {
        var (result, _) = RunGenerator(
            """
            namespace GenTests;
            using System;
            using Acta;

            [DbProjection]
            internal sealed record BadProjection(Uri Value);
            """
        );

        var error = Assert.Single(result.Diagnostics, d => d.Id == "ACTA0501");
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
    }

    [Fact]
    public void An_edit_to_another_file_reruns_no_output()
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "DbProjectionGeneratorTests",
            [
                CSharpSyntaxTree.ParseText(Stubs, parseOptions, cancellationToken: TestContext.Current.CancellationToken),
                CSharpSyntaxTree.ParseText(
                    """
                    namespace GenTests;
                    using Acta;

                    [DbProjection]
                    internal sealed record PositionalRow(int Id, string Name);

                    internal sealed record ExternalOutcome(int Id, string DisplayName);

                    internal static class Caller
                    {
                        internal static object Read() => DbProjectionResolver.Resolve<ExternalOutcome>();
                    }
                    """,
                    parseOptions,
                    cancellationToken: TestContext.Current.CancellationToken
                ),
            ],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(p => TestReferences.FromFile(p)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );

        GeneratorRerun.AssertNoOutputReruns(new DbProjectionGenerator(), compilation);
    }

    private static (GeneratorDriverRunResult Result, Compilation Compilation) RunGenerator(string projectionSource)
    {
        var referencePaths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

        var compilation = CSharpCompilation.Create(
            "DbProjectionGeneratorTests",
            [CSharpSyntaxTree.ParseText(Stubs, parseOptions), CSharpSyntaxTree.ParseText(projectionSource, parseOptions)],
            referencePaths.Select(p => TestReferences.FromFile(p)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new DbProjectionGenerator().AsSourceGenerator()],
            parseOptions: parseOptions
        );
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);
        return (driver.GetRunResult(), outputCompilation);
    }

    private static string SingleGeneratedSource(GeneratorDriverRunResult result, string requiredText) =>
        Assert.Single(result.GeneratedTrees.Select(t => t.GetText().ToString()), s => s.Contains(requiredText));

    private static void AssertNoCompileErrors(Compilation compilation)
    {
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));
    }
}
