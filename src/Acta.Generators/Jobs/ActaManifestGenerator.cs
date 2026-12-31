using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Acta.Generators.JobPolicyReader;
using static Acta.Generators.JobSignatureReader;
using static Acta.Generators.ManifestSourceWriter;
using static Acta.Generators.ScheduleReader;

namespace Acta.Generators;

/// <summary>
/// Emits a manifest per namespace (<c>{Namespace}Jobs</c>, named for a <c>[JobNamespace]</c> on the assembly or on a job's
/// class) with one <c>JobDescriptor</c> per <c>[Job]</c>-annotated handler in it, the module initializer that registers
/// them, and the <c>GeneratedHandlerDispatch</c> delegates the runtime calls per attempt.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ActaManifestGenerator : IIncrementalGenerator
{
    internal const string JobAttributeMetadataName = "Acta.JobAttribute";
    internal const string ScheduleAttributeMetadataName = "Acta.ScheduleAttribute";

    internal const string JobContextMetadataName = "Acta.JobContext";
    internal const string CancellationTokenMetadataName = "System.Threading.CancellationToken";
    internal const string IServiceProviderMetadataName = "System.IServiceProvider";

    internal const string MediatRUnitMetadataName = "MediatR.Unit";

    internal const string TaskMetadataName = "System.Threading.Tasks.Task";
    internal const string ValueTaskMetadataName = "System.Threading.Tasks.ValueTask";
    internal const string TaskOfTMetadataName = "System.Threading.Tasks.Task`1";
    internal const string ValueTaskOfTMetadataName = "System.Threading.Tasks.ValueTask`1";

    internal const string JobPayloadFormatDeclarationAttributeMetadataName = "Acta.JobPayloadFormatDeclarationAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var discoveredJobs = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                JobAttributeMetadataName,
                predicate: static (node, _) => node is MethodDeclarationSyntax,
                transform: static (ctx, _) => TransformMethod(ctx)
            )
            .Where(static j => j is not null)
            .Select(static (j, _) => j!);

        var customFormats = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                JobPayloadFormatDeclarationAttributeMetadataName,
                predicate: static (node, _) => node is ClassDeclarationSyntax,
                transform: static (ctx, _) => TransformPayloadFormat(ctx)
            )
            .Where(static f => f is not null)
            .Select(static (f, _) => f!.Value);

        var rootNamespace = RootNamespace(context);

        var orphanSchedules = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                ScheduleAttributeMetadataName,
                predicate: static (node, _) => node is MethodDeclarationSyntax,
                transform: static (ctx, _) => TransformOrphanSchedule(ctx)
            )
            .Where(static d => d is not null);

        context.RegisterSourceOutput(orphanSchedules, static (spc, d) => ReportDiagnostic(spc, d!));

        // The framework is the assembly named Acta, which no project that references Acta can be. A project that only sets
        // its RootNamespace to Acta is a user's project: it declares its namespace and may not name a job `sys.`.
        var assembly = context.CompilationProvider.Select(
            static (c, _) => (Declared: DeclaredNamespace.Read(c.Assembly), IsFramework: c.AssemblyName is "Acta")
        );

        // Every class's declaration, whether or not a job runs in it: each is checked as the assembly's is, and any one makes
        // a job with no namespace ACTA0155 rather than ACTA0154.
        var classNamespaces = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                DeclaredNamespace.AttributeMetadataName,
                predicate: static (node, _) => node is TypeDeclarationSyntax,
                transform: static (ctx, _) => DeclaredNamespace.Read(ctx.Attributes)
            )
            .Where(static d => d is not null)
            .Select(static (d, _) => d!);

        // The project's own types that a manifest could be named like: a manifest's name ends in Jobs or Manifest.
        var manifestNamed = context
            .SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) =>
                    node
                        is BaseTypeDeclarationSyntax
                        {
                            Parent: BaseNamespaceDeclarationSyntax or CompilationUnitSyntax,
                            Identifier.ValueText: var name
                        }
                    && (name.EndsWith("Jobs", StringComparison.Ordinal) || name.EndsWith("Manifest", StringComparison.Ordinal)),
                transform: static (ctx, ct) => OwnType.Read(ctx, ct)
            )
            .Where(static t => t is not null)
            .Select(static (t, _) => t!);

        var collected = discoveredJobs
            .Collect()
            .Combine(customFormats.Collect())
            .Combine(rootNamespace)
            .Combine(assembly)
            .Combine(classNamespaces.Collect())
            .Combine(manifestNamed.Collect());

        context.RegisterSourceOutput(collected, static (spc, tuple) =>
            Emit(
                spc,
                tuple.Left.Left.Left.Left.Left,
                tuple.Left.Left.Left.Left.Right,
                tuple.Left.Left.Left.Right,
                tuple.Left.Left.Right.Declared,
                tuple.Left.Right,
                tuple.Right,
                tuple.Left.Left.Right.IsFramework
            )
        );
    }

    /// <summary>
    /// The namespace the generated types go in: the project's <c>RootNamespace</c>, each segment spelled as an
    /// identifier, since a project's name need not be one. <c>order-service</c> gives <c>order_service</c>.
    /// </summary>
    internal static IncrementalValueProvider<string> RootNamespace(IncrementalGeneratorInitializationContext context) =>
        context.AnalyzerConfigOptionsProvider.Select(
            static (provider, _) =>
            {
                provider.GlobalOptions.TryGetValue("build_property.RootNamespace", out var ns);
                return string.IsNullOrWhiteSpace(ns) ? "Acta.Generated" : string.Join(".", ns!.Split('.').Select(GeneratorText.Identifier));
            }
        );

    /// <summary>
    /// A [Schedule] rides a [Job] definition; without one it would silently never fire.
    /// </summary>
    internal static DiagnosticRecord? TransformOrphanSchedule(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not IMethodSymbol method)
        {
            return null;
        }
        return method.GetAttributes().Any(a => a.AttributeClass is not null && TypeFullName(a.AttributeClass) == JobAttributeMetadataName)
            ? null
            : ManifestDiagnostics.ScheduleWithoutJob(method, method.Locations.FirstOrDefault() ?? Location.None);
    }

    internal static CustomPayloadFormat? TransformPayloadFormat(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol cls)
        {
            return null;
        }

        var attr = ctx.Attributes.FirstOrDefault();
        if (attr is null || attr.ConstructorArguments.Length < 2)
        {
            return null;
        }

        var id = attr.ConstructorArguments[0].Value is byte b ? b : (byte)0;
        var name = attr.ConstructorArguments[1].Value as string ?? "";
        var implementsSerializer = cls.AllInterfaces.Any(i => TypeFullName(i) == "Acta.IJobPayloadSerializer");

        return new CustomPayloadFormat(id, name, implementsSerializer, cls.Locations.FirstOrDefault() ?? Location.None);
    }

    internal static DiscoveredJob? TransformMethod(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not IMethodSymbol method)
        {
            return null;
        }

        var attr = ctx.Attributes.FirstOrDefault();
        if (attr is null || attr.ConstructorArguments.Length != 1)
        {
            return null;
        }

        // A blank or malformed name still yields a DiscoveredJob; Emit validates names (ACTA0102)
        // knowing whether the assembly is the framework's, so system `sys.` names stay framework-only.
        var jobName = attr.ConstructorArguments[0].Value as string ?? "";

        var location = method.Locations.FirstOrDefault() ?? Location.None;
        var diagnostics = new List<DiagnosticRecord>();
        var schedules = ReadSchedules(method, jobName, diagnostics, location);

        if (method.IsGenericMethod)
        {
            diagnostics.Add(ManifestDiagnostics.OpenGenericHandler(method, location));
        }

        if (method.IsAsync && method.ReturnsVoid)
        {
            diagnostics.Add(ManifestDiagnostics.AsyncVoid(method, location));
        }

        // The manifest calls the handler from a class of its own in this assembly, so it reaches what the assembly does.
        if (!ReachableInAssembly(method.DeclaredAccessibility))
        {
            diagnostics.Add(ManifestDiagnostics.InaccessibleHandler(method, location));
        }

        for (var container = method.ContainingType; container is not null; container = container.ContainingType)
        {
            if (!ReachableInAssembly(container.DeclaredAccessibility))
            {
                diagnostics.Add(ManifestDiagnostics.InaccessibleContainingType(method, container, location));
                break;
            }
        }

        // The manifest names one closed handler type per job, and an open one has no name to write.
        for (var container = method.ContainingType; container is not null; container = container.ContainingType)
        {
            if (container.IsGenericType)
            {
                diagnostics.Add(ManifestDiagnostics.GenericContainingType(method, container, location));
                break;
            }
        }

        // A handler instance is resolved from DI or constructed for the attempt, and neither gives a struct.
        if (!method.IsStatic && method.ContainingType.IsValueType)
        {
            diagnostics.Add(ManifestDiagnostics.ValueTypeHandler(method, location));
        }

        var parameterModel = AnalyzeParameters(method, location, diagnostics);
        var returnModel = AnalyzeReturnType(method, location, parameterModel, diagnostics);
        CheckInputParameters(method, parameterModel, location, diagnostics);

        return BuildDiscoveredJob(
            ctx.SemanticModel.Compilation,
            method,
            location,
            jobName,
            attr,
            diagnostics,
            parameterModel,
            returnModel,
            schedules
        );
    }

    private static bool ReachableInAssembly(Accessibility accessibility) =>
        accessibility is not (Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal);

    internal static DiscoveredJob BuildDiscoveredJob(
        Compilation compilation,
        IMethodSymbol method,
        Location location,
        string jobName,
        AttributeData attr,
        List<DiagnosticRecord> diagnostics,
        ParameterModel parameterModel,
        ReturnTypeModel? returnModel,
        ImmutableArray<DiscoveredSchedule> schedules
    )
    {
        var policy = ReadAttributePolicy(attr, diagnostics, location);

        var inputType = parameterModel.InputType;
        var takesArguments = parameterModel.InputParameters.Length > 1;
        var resultType = returnModel?.ResultType;
        foreach (var input in parameterModel.InputParameters)
        {
            if (StoredObjectAnalyzer.JobProblem(input.Type, true, compilation) is { } inputProblem)
            {
                diagnostics.Add(new DiagnosticRecord(ManifestDiagnostics.StoredObject, inputProblem, location));
            }
        }

        if (resultType is not null && StoredObjectAnalyzer.JobProblem(resultType, false, compilation) is { } message)
        {
            diagnostics.Add(new DiagnosticRecord(ManifestDiagnostics.StoredObject, message, location));
        }

        // Symmetric to the input rule: a parameterless data-less TResult (e.g. `Task<Acked>` where
        // `Acked` is a marker record) carries no information. Collapse it to "no result" so the
        // descriptor matches a `Task`-returning handler: no stored result, no SerializeResult
        // delegate emitted. The handler still runs and the Task<T> is still awaited.
        if (resultType is not null && IsParameterlessDataLess(resultType))
        {
            resultType = null;
        }

        // `Format` is the both-sides shorthand; the per-side overrides win only when it is unset.
        var inputExplicit = policy.Format ?? policy.InputFormat;
        var resultExplicit = policy.Format ?? policy.ResultFormat;

        // ACTA0132: a per-side `ResultFormat` on a handler that produces no result. `Format` is
        // exempt: on a void handler it silently applies to the input only.
        if (resultType is null && policy.ResultFormat is not null)
        {
            diagnostics.Add(ManifestDiagnostics.ResultFormatOnVoidHandler(method, location));
        }

        // No input parameter (zero-input handler) uses the none format, same as a parameterless data-less
        // input record. The descriptor's InputType is filled with the NoInput sentinel at emit.
        // Several input parameters travel as the generated argument record, a JSON object by default.
        var inputFormatName =
            takesArguments ? inputExplicit ?? "json"
            : inputType is null ? "none"
            : inputExplicit ?? InferPayloadFormatName(inputType, isInput: true);
        var resultFormatName = resultType is null ? null : resultExplicit ?? InferPayloadFormatName(resultType, isInput: false);
        if (takesArguments && inputFormatName is "none" or "bytes")
        {
            diagnostics.Add(ManifestDiagnostics.ArgumentsFormat(method, inputFormatName, location));
        }

        // A scheduled definition seeds its slot from a fabricated default input (`new TIn()`).
        // A TIn without an accessible parameterless ctor cannot be fabricated, nor can an argument record.
        var canDefaultConstruct = inputType is not null && CanDefaultConstruct(inputType, method.ContainingAssembly);
        if (!schedules.IsDefaultOrEmpty && takesArguments)
        {
            diagnostics.Add(ManifestDiagnostics.ScheduledArguments(method, location));
        }
        else if (!schedules.IsDefaultOrEmpty && inputType is not null && !canDefaultConstruct)
        {
            diagnostics.Add(ManifestDiagnostics.ScheduledInputNotConstructible(method, inputType, location));
        }

        // Emit CreateDefaultInput + SerializeInput for every non-none single-input job whose input can be
        // default-constructed, so code-first IWorkerBuilder.AddSchedule can schedule it without reflection.
        var canCreateDefaultInput = inputFormatName != "none" && !takesArguments && canDefaultConstruct;

        // Operator-tooling shape hint, json inputs only: any other format has no object shape to
        // seed, and a zero-input handler (NoInput) has no members at all.
        var inputTemplateJson =
            inputFormatName != "json" ? null
            : takesArguments ? InputTemplateJson.BuildArguments(parameterModel.InputParameters)
            : inputType is not null ? InputTemplateJson.Build(inputType)
            : null;

        return new DiscoveredJob(
            JobName: jobName,
            HandlerTypeDisplay: DisplayName(method.ContainingType),
            HandlerTypeReadable: method.ContainingType.ToDisplayString(),
            HandlerDisposeStatement: method.IsStatic ? null : DisposeStatement(method.ContainingType),
            ClassNamespace: DeclaredNamespace.Read(method.ContainingType),
            MethodName: method.Name,
            DurableNamesMember: DurableNameGenerator.MemberName(method),
            IsStaticMethod: method.IsStatic,
            InputTypeDisplay: inputType is null ? null : DisplayName(inputType),
            InputTypeReadable: inputType?.ToDisplayString(),
            InputParameters: parameterModel.InputParameters.Select(JobParameter.Read).ToImmutableArray(),
            ResultTypeDisplay: resultType is null ? null : DisplayName(resultType),
            ContractAccessibility: ContractAccessibility(parameterModel, resultType),
            InputPayloadFormatName: inputFormatName,
            ResultPayloadFormatName: resultFormatName,
            InvocationKind: returnModel?.InvocationKind ?? JobInvocationKind.Task,
            RequiresJobContext: parameterModel.HasJobContext,
            RequiresCancellationToken: parameterModel.HasCancellationToken,
            PriorityName: policy.PriorityName,
            MaxAttempts: policy.MaxAttempts,
            ConcurrencyLimit: policy.ConcurrencyLimit,
            RateLimit: policy.RateLimit,
            RateName: policy.RateName,
            Lane: policy.Lane,
            EventRecordingName: policy.EventRecordingName,
            StatesEventRecording: attr.NamedArguments.Any(a => a.Key == "EventRecording"),
            AlertProfileName: policy.AlertProfileName,
            FiringFailurePolicyName: policy.FiringFailurePolicyName,
            ScheduledDeliveryName: policy.ScheduledDeliveryName,
            TenantRequirementId: policy.TenantRequirementId,
            InputTemplateJson: inputTemplateJson,
            Backoff: policy.BackoffExpression,
            ExecutionTimeoutSeconds: policy.ExecutionTimeoutSeconds,
            DeadlineSeconds: policy.DeadlineSeconds,
            DeadlineBehaviorId: policy.DeadlineBehaviorId,
            RetentionSeconds: policy.RetentionSeconds,
            StatesRetention: attr.NamedArguments.Any(a => a.Key == "Retention"),
            AlertChannelName: policy.AlertChannelName,
            RunbookUrl: policy.RunbookUrl,
            DisplayName: policy.DisplayName,
            Description: policy.Description,
            CanCreateDefaultInput: canCreateDefaultInput,
            Schedules: schedules,
            Location: location,
            Diagnostics: diagnostics.ToImmutableArray()
        );
    }

    /// <summary>
    /// The statement that disposes a constructed handler of this type, or null when it has no disposal. A value
    /// type is never disposed: its owned copy would not be the one the handler ran on.
    /// </summary>
    private static string? DisposeStatement(INamedTypeSymbol handlerType) =>
        !handlerType.IsReferenceType ? null
        : handlerType.AllInterfaces.Any(i => i.ToDisplayString() == "System.IAsyncDisposable") ? "await using"
        : handlerType.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_IDisposable) ? "using"
        : null;

    internal static void Emit(
        SourceProductionContext spc,
        ImmutableArray<DiscoveredJob> jobs,
        ImmutableArray<CustomPayloadFormat> customFormats,
        string rootNamespace,
        DeclaredNamespace? declaredNamespace,
        ImmutableArray<DeclaredNamespace> classNamespaces,
        ImmutableArray<OwnType> manifestNamed,
        bool isFrameworkAssembly
    )
    {
        var customFormatById = ValidatePayloadFormats(spc, customFormats);

        var validFormatNames = new HashSet<string>(BuiltinFormatNames, StringComparer.Ordinal);
        foreach (var customName in customFormatById.Keys)
        {
            validFormatNames.Add(customName);
        }

        var manifests = ManifestNamespaces.Split(
            spc,
            jobs,
            declaredNamespace,
            classNamespaces,
            manifestNamed,
            rootNamespace,
            isFrameworkAssembly
        );
        if (manifests.Length == 0)
        {
            return;
        }

        foreach (var job in jobs)
        {
            foreach (var d in job.Diagnostics)
            {
                ReportDiagnostic(spc, d);
            }
        }

        // ACTA0102 / ACTA0121 / ACTA0122: name and schedule validity. Runs here rather than in
        // the transform because the `sys.` gate needs to know whether the assembly is Acta's own.
        var invalid = new HashSet<DiscoveredJob>();
        foreach (var job in jobs.Where(j => !HasBlockingDiagnostics(j)))
        {
            if (!KebabName.IsValid(job.JobName, maxLength: 128, allowSystemPrefix: isFrameworkAssembly))
            {
                ReportDiagnostic(spc, ManifestDiagnostics.InvalidJobName(job));
                invalid.Add(job);
            }
            if (!ValidateSchedules(spc, job, isFrameworkAssembly))
            {
                invalid.Add(job);
            }
            // ACTA0132: an explicit Format/InputFormat/ResultFormat naming a format that is neither
            // built-in nor a declared custom. Inferred names are always built-in, so only explicit
            // names can land here.
            if (!validFormatNames.Contains(job.InputPayloadFormatName))
            {
                ReportDiagnostic(spc, ManifestDiagnostics.UnknownPayloadFormat(job, job.InputPayloadFormatName));
                invalid.Add(job);
            }
            if (job.ResultPayloadFormatName is { } resultFormatName && !validFormatNames.Contains(resultFormatName))
            {
                ReportDiagnostic(spc, ManifestDiagnostics.UnknownPayloadFormat(job, resultFormatName));
                invalid.Add(job);
            }
        }

        string[] registered = isFrameworkAssembly ? [] : [.. manifests.Select(m => m.TypeName)];
        foreach (var manifest in manifests)
        {
            EmitManifest(spc, manifest, invalid, registered, rootNamespace, isFrameworkAssembly, customFormatById);
        }
    }

    /// <summary>
    /// Reports what one manifest's jobs break among themselves, so a job name is unique within its namespace, and adds the
    /// manifest's file. <paramref name="registered"/> lists the manifests the project's one module initializer registers.
    /// </summary>
    private static void EmitManifest(
        SourceProductionContext spc,
        ManifestNamespaces.Manifest manifest,
        HashSet<DiscoveredJob> invalid,
        string[] registered,
        string rootNamespace,
        bool isFrameworkAssembly,
        Dictionary<string, byte> customFormatById
    )
    {
        var (manifestTypeName, jobNamespace, jobs) = manifest;

        // ACTA0101: duplicate [Job] name.
        var nameGroups = jobs.Where(j => !HasBlockingDiagnostics(j) && !invalid.Contains(j))
            .GroupBy(j => j.JobName, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .ToArray();

        var duplicateNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in nameGroups)
        {
            duplicateNames.Add(g.Key);
            foreach (var job in g)
            {
                ReportDiagnostic(spc, ManifestDiagnostics.DuplicateJobName(job));
            }
        }

        var valid = jobs.Where(j => !HasBlockingDiagnostics(j) && !invalid.Contains(j) && !duplicateNames.Contains(j.JobName))
            .OrderBy(j => j.JobName, StringComparer.Ordinal)
            .ToArray();

        // ACTA0104: duplicate input type (warning only; the jobs still emit). Zero-input handlers
        // name no input type (the NoInput sentinel is substituted at emit time), so they are
        // exempt by construction.
        var inputGroups = valid
            .Where(j => j.InputTypeReadable is not null)
            .GroupBy(j => j.InputTypeReadable!, StringComparer.Ordinal)
            .Where(g => g.Count() > 1);
        foreach (var g in inputGroups)
        {
            foreach (var job in g)
            {
                ReportDiagnostic(spc, ManifestDiagnostics.DuplicateInputType(job, g.Key));
            }
        }

        // ACTA0108: a schedule faster than once a minute (warning). Reported apart from the job's own diagnostics, which
        // would drop the job from the manifest.
        foreach (var warning in valid.Select(ScheduleRate.Warning).OfType<DiagnosticRecord>())
        {
            ReportDiagnostic(spc, warning);
        }

        // ACTA0106: job names whose generated member names (the call factory, and the argument record of a
        // job taking several parameters) collide once separators are removed and case is ignored (e.g.
        // "send-mail"/"sendmail", or "job-1"/"job1"), or match a name the manifest class already has.
        // Compared case-insensitively so members that differ only by a capital (SendMail vs Sendmail) also
        // count as a collision. Warn and omit those members; Descriptors and the typed/raw enqueue paths are
        // unaffected.
        var reservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Descriptors",
            manifestTypeName,
            "Equals",
            "Finalize",
            "GetHashCode",
            "GetType",
            "MemberwiseClone",
            "ReferenceEquals",
            "ToString",
        };
        var contractCollisions = new HashSet<string>(StringComparer.Ordinal);
        var memberNames = valid
            .Select(j => (Job: j, Name: PascalCase(j.JobName)))
            .Concat(valid.Where(j => j.TakesArguments).Select(j => (Job: j, Name: ArgumentsName(j))));
        foreach (
            var group in memberNames
                .GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1 || reservedNames.Contains(g.Key))
        )
        {
            foreach (var (job, name) in group)
            {
                if (contractCollisions.Add(job.JobName))
                {
                    ReportDiagnostic(spc, ManifestDiagnostics.ContractMemberCollision(job, name));
                }
            }
        }

        var source = BuildManifestSource(
            rootNamespace,
            manifestTypeName,
            jobNamespace,
            isFramework: isFrameworkAssembly,
            valid,
            customFormatById,
            contractCollisions,
            registered
        );
        spc.AddSource($"{manifestTypeName}.g.cs", source);
    }

    internal static readonly string[] BuiltinFormatNames = ["json", "bytes", "none"];

    /// <summary>
    /// ACTA0131: declaration validity; returns the name-to-id map of the clean declarations.
    /// </summary>
    internal static Dictionary<string, byte> ValidatePayloadFormats(
        SourceProductionContext spc,
        ImmutableArray<CustomPayloadFormat> formats
    )
    {
        var result = new Dictionary<string, byte>(StringComparer.Ordinal);
        if (formats.IsDefaultOrEmpty)
        {
            return result;
        }

        var duplicateIds = new HashSet<byte>(formats.GroupBy(f => f.Id).Where(g => g.Count() > 1).Select(g => g.Key));
        var duplicateNames = new HashSet<string>(
            formats.GroupBy(f => f.Name, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key),
            StringComparer.Ordinal
        );

        foreach (var format in formats)
        {
            var ok = true;
            if (format.Id < 128)
            {
                ReportDiagnostic(spc, ManifestDiagnostics.PayloadFormatIdReserved(format));
                ok = false;
            }
            if (!KebabName.IsValid(format.Name, maxLength: 64, allowSystemPrefix: false) || BuiltinFormatNames.Contains(format.Name))
            {
                ReportDiagnostic(spc, ManifestDiagnostics.InvalidPayloadFormatName(format));
                ok = false;
            }
            if (!format.ImplementsSerializer)
            {
                ReportDiagnostic(spc, ManifestDiagnostics.PayloadFormatNotSerializer(format));
                ok = false;
            }
            if (duplicateIds.Contains(format.Id))
            {
                ReportDiagnostic(spc, ManifestDiagnostics.DuplicatePayloadFormat(format, "id"));
                ok = false;
            }
            if (duplicateNames.Contains(format.Name))
            {
                ReportDiagnostic(spc, ManifestDiagnostics.DuplicatePayloadFormat(format, "name"));
                ok = false;
            }
            if (ok)
            {
                result[format.Name] = format.Id;
            }
        }
        return result;
    }

    internal static void ReportDiagnostic(SourceProductionContext spc, DiagnosticRecord record)
    {
        spc.ReportDiagnostic(Diagnostic.Create(record.Descriptor, record.Location, record.Message));
    }

    internal static bool HasBlockingDiagnostics(DiscoveredJob job) => job.Diagnostics.Length > 0;

    /// <summary>
    /// The handler's input parameters and framework parameters; <see cref="InputType"/> is the input's type when there is
    /// exactly one input parameter.
    /// </summary>
    internal sealed record ParameterModel(
        ITypeSymbol? InputType,
        ImmutableArray<IParameterSymbol> InputParameters,
        bool HasJobContext,
        bool HasCancellationToken
    );

    internal sealed record ReturnTypeModel(ITypeSymbol? ResultType, JobInvocationKind InvocationKind);

    internal sealed record DiagnosticRecord(DiagnosticDescriptor Descriptor, string Message, Location Location);

    internal readonly record struct CustomPayloadFormat(byte Id, string Name, bool ImplementsSerializer, Location Location);

    /// <summary>
    /// Dispatch shape of a handler's declared return type; the source writer derives the generated
    /// invoker's await and result handling from it.
    /// </summary>
    internal enum JobInvocationKind
    {
        Sync = 1,
        SyncOfT = 2,
        Task = 3,
        TaskOfT = 4,
        ValueTask = 5,
        ValueTaskOfT = 6,
    }
}
