using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using static Acta.Generators.ActaManifestGenerator;
using static Acta.Generators.ManifestDiagnostics;

namespace Acta.Generators;

/// <summary>Reads a handler method's signature: its input, its result shape, and the payload format each side infers.</summary>
internal static class JobSignatureReader
{
    internal static ParameterModel AnalyzeParameters(IMethodSymbol method, Location location, List<DiagnosticRecord> diagnostics)
    {
        var parameters = method.Parameters;

        foreach (var p in parameters)
        {
            if (ByReferenceModifier(p.RefKind) is { } modifier)
            {
                diagnostics.Add(
                    new(
                        InvalidSignature,
                        $"`[Job]` method `{method.Name}` declares parameter `{modifier} {p.Type.ToDisplayString()} {p.Name}` by reference. The generated manifest passes every argument by value; remove the `{modifier}` modifier.",
                        location
                    )
                );
            }
        }

        // The input is the parameters before the first framework parameter (JobContext / CancellationToken): none for a
        // zero-input handler, one for TIn, several for the argument record the manifest generates. Any type, including a
        // forbidden one (IServiceProvider, Task, ref-like), is an input candidate that CheckInputParameters rejects.
        var scanFrom = 0;
        while (
            scanFrom < parameters.Length
            && TypeFullName(parameters[scanFrom].Type) is not (JobContextMetadataName or CancellationTokenMetadataName)
        )
        {
            scanFrom++;
        }
        var inputParameters = parameters.Take(scanFrom).ToImmutableArray();

        var hasJobContext = false;
        var hasCancellationToken = false;

        for (var i = scanFrom; i < parameters.Length; i++)
        {
            var p = parameters[i];
            var name = TypeFullName(p.Type);
            switch (name)
            {
                case JobContextMetadataName:
                    if (hasJobContext)
                    {
                        diagnostics.Add(ManifestDiagnostics.DuplicateFrameworkParameter(method, p, location));
                    }
                    else if (hasCancellationToken)
                    {
                        diagnostics.Add(
                            new(
                                InvalidSignature,
                                $"`[Job]` method `{method.Name}` has an invalid parameter order. Canonical order is `Handle(TIn, JobContext?, CancellationToken?)`; `JobContext` must precede `CancellationToken`.",
                                location
                            )
                        );
                    }
                    hasJobContext = true;
                    break;

                case CancellationTokenMetadataName:
                    if (hasCancellationToken)
                    {
                        diagnostics.Add(ManifestDiagnostics.DuplicateFrameworkParameter(method, p, location));
                    }
                    hasCancellationToken = true;
                    break;

                default:
                    diagnostics.Add(
                        new(
                            InvalidSignature,
                            $"`[Job]` method `{method.Name}` declares parameter `{p.Type.ToDisplayString()} {p.Name}` after `JobContext` or `CancellationToken`. Input parameters come first, then the optional `JobContext` and `CancellationToken`; resolve dependencies through constructor injection.",
                            location
                        )
                    );
                    break;
            }
        }

        return new ParameterModel(
            inputParameters.Length == 1 ? inputParameters[0].Type : null,
            inputParameters,
            hasJobContext,
            hasCancellationToken
        );
    }

    private static string? ByReferenceModifier(RefKind refKind) =>
        refKind switch
        {
            RefKind.Ref => "ref",
            RefKind.Out => "out",
            RefKind.In => "in",
            RefKind.RefReadOnlyParameter => "ref readonly",
            _ => null,
        };

    /// <summary>
    /// ACTA0103 for an input parameter no input can be: a forbidden framework type, or, among several parameters that
    /// become one serialized record, an interface, which reads as a dependency to inject rather than a value.
    /// </summary>
    internal static void CheckInputParameters(
        IMethodSymbol method,
        ParameterModel parameters,
        Location location,
        List<DiagnosticRecord> diagnostics
    )
    {
        foreach (var p in parameters.InputParameters)
        {
            if (IsForbiddenInputType(p.Type))
            {
                diagnostics.Add(
                    new(
                        InvalidSignature,
                        $"`[Job]` method `{method.Name}` declares its input as `{p.Type.ToDisplayString()}`, which is a forbidden framework type. The first parameter is `TIn` (use a parameterless record, e.g. `record Reconcile;`, for payload-less jobs); `JobContext`, `CancellationToken`, `IServiceProvider`, `Task`/`ValueTask`, and ref-like types are reserved.",
                        location
                    )
                );
            }
            else if (parameters.InputParameters.Length > 1 && p.Type.TypeKind == TypeKind.Interface && !IsEnumerable(p.Type))
            {
                diagnostics.Add(
                    new(
                        InvalidSignature,
                        $"`[Job]` method `{method.Name}` takes `{p.Type.ToDisplayString()} {p.Name}` among several input parameters, which the generated argument record serializes as one input, and an interface reads as a dependency rather than a value. Resolve dependencies through constructor injection, or take one input record.",
                        location
                    )
                );
            }
        }
    }

    private static bool IsEnumerable(ITypeSymbol type) =>
        type.SpecialType == SpecialType.System_Collections_IEnumerable
        || type.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_Collections_IEnumerable);

    internal static ReturnTypeModel? AnalyzeReturnType(
        IMethodSymbol method,
        Location location,
        ParameterModel? parameters,
        List<DiagnosticRecord> diagnostics
    )
    {
        var returnType = method.ReturnType;
        var returnName = TypeFullName(returnType);

        // void / Task / ValueTask: no durable result.
        if (returnType.SpecialType == SpecialType.System_Void)
        {
            CheckSyncContext(method, parameters, location, diagnostics);
            return new ReturnTypeModel(ResultType: null, InvocationKind: JobInvocationKind.Sync);
        }

        if (returnName == TaskMetadataName)
        {
            return new ReturnTypeModel(ResultType: null, InvocationKind: JobInvocationKind.Task);
        }

        if (returnName == ValueTaskMetadataName)
        {
            return new ReturnTypeModel(ResultType: null, InvocationKind: JobInvocationKind.ValueTask);
        }

        // Task<T> / ValueTask<T>: async typed result.
        if (returnType is INamedTypeSymbol named && named.IsGenericType)
        {
            var constructedFrom = TypeFullName(named.ConstructedFrom);
            if (constructedFrom == TaskOfTMetadataName)
            {
                var inner = named.TypeArguments[0];
                return BuildResultModel(method, inner, JobInvocationKind.TaskOfT, location, diagnostics);
            }

            if (constructedFrom == ValueTaskOfTMetadataName)
            {
                var inner = named.TypeArguments[0];
                return BuildResultModel(method, inner, JobInvocationKind.ValueTaskOfT, location, diagnostics);
            }
        }

        // Synchronous typed return.
        CheckSyncContext(method, parameters, location, diagnostics);
        return BuildResultModel(method, returnType, JobInvocationKind.SyncOfT, location, diagnostics);
    }

    internal static void CheckSyncContext(
        IMethodSymbol method,
        ParameterModel? parameters,
        Location location,
        List<DiagnosticRecord> diagnostics
    )
    {
        if (parameters?.HasJobContext == true)
        {
            diagnostics.Add(
                new(
                    InvalidSignature,
                    $"`[Job]` method `{method.Name}` declares `JobContext` but returns synchronously. The calls on `JobContext` are asynchronous; return `Task`/`Task<TResult>`/`ValueTask`/`ValueTask<TResult>`.",
                    location
                )
            );
        }
    }

    internal static ReturnTypeModel BuildResultModel(
        IMethodSymbol method,
        ITypeSymbol resultType,
        JobInvocationKind invocationKind,
        Location location,
        List<DiagnosticRecord> diagnostics
    )
    {
        // An optional result is declared on the handler and carried as the type it holds: Task<int?> as int, as Task<Customer?>
        // is carried as Customer. A null return stores no result, and the typed surface takes no nullable type argument.
        if (resultType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } optional)
        {
            resultType = optional.TypeArguments[0];
        }

        var resultName = TypeFullName(resultType);

        // MediatR.Unit collapses to no-result regardless of declared shape.
        if (resultName == MediatRUnitMetadataName)
        {
            // Sync<TUnit> collapses to plain Sync; the async wrappers stay (caller still has to await).
            return new ReturnTypeModel(
                ResultType: null,
                InvocationKind: invocationKind == JobInvocationKind.SyncOfT ? JobInvocationKind.Sync : invocationKind
            );
        }

        if (
            resultName is TaskMetadataName or ValueTaskMetadataName
            || (
                resultType is INamedTypeSymbol nested
                && nested.IsGenericType
                && TypeFullName(nested.ConstructedFrom) is TaskOfTMetadataName or ValueTaskOfTMetadataName
            )
        )
        {
            diagnostics.Add(
                new(
                    InvalidSignature,
                    $"`[Job]` method `{method.Name}` returns a nested awaitable (`{resultType.ToDisplayString()}`). Unwrap the inner task: return `Task<T>` / `ValueTask<T>` where `T` is the durable result.",
                    location
                )
            );
        }

        return new ReturnTypeModel(resultType, invocationKind);
    }

    /// <summary>
    /// The accessibility of a job's call and argument record: public, unless a type its handler takes or returns is not
    /// visible outside the assembly, which a public member may not name. The handler's own accessibility does not count.
    /// </summary>
    internal static string ContractAccessibility(ParameterModel parameters, ITypeSymbol? resultType) =>
        parameters.InputParameters.All(p => VisibleOutsideAssembly(p.Type)) && (resultType is null || VisibleOutsideAssembly(resultType))
            ? "public"
            : "internal";

    private static bool VisibleOutsideAssembly(ITypeSymbol type) =>
        type switch
        {
            IArrayTypeSymbol array => VisibleOutsideAssembly(array.ElementType),
            INamedTypeSymbol named => named.DeclaredAccessibility == Accessibility.Public
                && (named.ContainingType is null || VisibleOutsideAssembly(named.ContainingType))
                && named.TypeArguments.All(VisibleOutsideAssembly),
            _ => true,
        };

    internal static bool IsForbiddenInputType(ITypeSymbol type)
    {
        if (TypeFullName(type) is IServiceProviderMetadataName or TaskMetadataName or ValueTaskMetadataName)
        {
            return true;
        }

        // Task<T> / ValueTask<T> as input.
        if (type is INamedTypeSymbol named && named.IsGenericType)
        {
            var ctor = TypeFullName(named.ConstructedFrom);
            if (ctor == TaskOfTMetadataName || ctor == ValueTaskOfTMetadataName)
            {
                return true;
            }
        }

        // Ref-like types (Span<T>, ref struct).
        return type.IsRefLikeType;
    }

    /// <summary>
    /// True when `new T()` is safe AND the type has no instance state (canonical: empty record).
    /// Used to detect pure dispatch-key DTOs the runtime can fabricate without a payload.
    /// </summary>
    internal static bool IsParameterlessDataLess(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol nt)
        {
            return false;
        }
        if (type.IsRefLikeType || type.IsAbstract || type.TypeKind == TypeKind.Interface)
        {
            return false;
        }

        // Primitives and other intrinsic scalars (int, double, DateTime, ...) and enums carry a
        // value despite having an implicit parameterless ctor and no Roslyn-visible instance field.
        // They are never data-less; classifying them as such would map them to the 'none' format and
        // silently drop the input. Only user-defined empty records/structs reach the field scan below.
        if (type.SpecialType != SpecialType.None || type.TypeKind == TypeKind.Enum)
        {
            return false;
        }

        if (!HasAccessibleParameterlessCtor(type))
        {
            return false;
        }

        // A get-only property is state too: a constructor can set it, and a type from a
        // referenced assembly shows no private backing field.
        return !GeneratorSymbols
            .SelfAndBaseTypes(nt)
            .TakeWhile(t => t.SpecialType != SpecialType.System_Object)
            .Any(t => t.GetMembers().Any(m => m is IFieldSymbol or IPropertySymbol && !m.IsStatic && !m.IsImplicitlyDeclared));
    }

    internal static bool HasAccessibleParameterlessCtor(ITypeSymbol type)
    {
        if (type.IsValueType)
        {
            return true;
        }
        return type is not INamedTypeSymbol nt || type.IsAbstract || type.TypeKind == TypeKind.Interface
            ? false
            : nt.InstanceConstructors.Any(c =>
                c.Parameters.IsEmpty && c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
            );
    }

    /// <summary>
    /// True when <c>new T()</c> compiles inside <paramref name="compilationAssembly"/> and yields a non-null instance.
    /// Rejects arrays, tuples, <c>Nullable&lt;T&gt;</c>, ref structs, abstract/interface/delegate types, types whose
    /// parameterless constructor is inaccessible, obsolete, or experimental, and types with unsatisfied C#
    /// <c>required</c> members.
    /// </summary>
    internal static bool CanDefaultConstruct(ITypeSymbol type, IAssemblySymbol compilationAssembly)
    {
        if (type is not INamedTypeSymbol nt)
        {
            return false;
        }
        if (
            nt.IsRefLikeType
            || nt.IsAbstract
            || nt.IsTupleType
            || nt.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            || nt.TypeKind is TypeKind.Interface or TypeKind.Delegate or TypeKind.Error or TypeKind.Unknown
        )
        {
            return false;
        }
        if (nt.TypeKind == TypeKind.Enum)
        {
            return true;
        }

        var ctor = nt.InstanceConstructors.FirstOrDefault(static c => c.Parameters.IsEmpty);
        if (ctor is null)
        {
            return false;
        }

        var accessible =
            ctor.DeclaredAccessibility == Accessibility.Public
            || (
                ctor.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal
                && (
                    SymbolEqualityComparer.Default.Equals(nt.ContainingAssembly, compilationAssembly)
                    || nt.ContainingAssembly.GivesAccessTo(compilationAssembly)
                )
            );
        if (!accessible)
        {
            return false;
        }

        if (
            ctor.GetAttributes()
                .Any(static a =>
                    a.AttributeClass is not null
                    && TypeFullName(a.AttributeClass)
                        is "System.ObsoleteAttribute"
                            or "System.Diagnostics.CodeAnalysis.ExperimentalAttribute"
                            or "System.Diagnostics.CodeAnalysis.RequiresUnreferencedCodeAttribute"
                            or "System.Diagnostics.CodeAnalysis.RequiresDynamicCodeAttribute"
                            or "System.Runtime.Versioning.RequiresPreviewFeaturesAttribute"
                )
        )
        {
            return false;
        }

        var setsRequired = ctor.GetAttributes()
            .Any(static a =>
                a.AttributeClass is not null
                && TypeFullName(a.AttributeClass) == "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute"
            );
        if (setsRequired)
        {
            return true;
        }

        return !GeneratorSymbols
            .SelfAndBaseTypes(nt)
            .TakeWhile(static t => t.SpecialType != SpecialType.System_Object)
            .Any(static t =>
                t.GetMembers().Any(static m => m is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true })
            );
    }

    /// <summary>
    /// Arity-suffixed metadata name (e.g. `System.Threading.Tasks.Task`1`) for comparison
    /// against the *MetadataName constants in ActaManifestGenerator.
    /// </summary>
    internal static string TypeFullName(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol named)
        {
            var ns = named.ContainingNamespace.IsGlobalNamespace ? null : named.ContainingNamespace.ToDisplayString();
            var prefix = ns is null ? "" : ns + ".";
            return prefix + named.MetadataName;
        }
        return type.ToDisplayString();
    }

    internal static string InferPayloadFormatName(ITypeSymbol type, bool isInput)
    {
        // A parameterless data-less contract (e.g. `public sealed record FetchJoke;`) is a pure
        // dispatch key: no instance fields or properties. Serializing it to `{}`
        // is wasted bytes; map it to `none`. The dispatch class fabricates `new T()` at execute
        // time so the handler still receives a non-null instance.
        if (isInput && IsParameterlessDataLess(type))
        {
            return "none";
        }

        // byte[] and ReadOnlyMemory<byte> pass through as raw bytes; every other value, scalars included, is JSON.
        var isByteArray = type is IArrayTypeSymbol array && array.ElementType.SpecialType == SpecialType.System_Byte;
        var isByteMemory =
            type is INamedTypeSymbol nm
            && nm.IsGenericType
            && TypeFullName(nm.ConstructedFrom) == "System.ReadOnlyMemory`1"
            && nm.TypeArguments.Length == 1
            && nm.TypeArguments[0].SpecialType == SpecialType.System_Byte;
        return isByteArray || isByteMemory ? "bytes" : "json";
    }
}
