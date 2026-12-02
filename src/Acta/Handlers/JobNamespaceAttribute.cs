namespace Acta;

/// <summary>
/// Puts jobs in a namespace at compile time. On the assembly, <c>[assembly: JobNamespace("payments")]</c>, it covers every
/// <c>[Job]</c> of the project; on a class, <c>[JobNamespace("cards")]</c>, the jobs of the class and its nested classes.
/// A job takes the nearest: its class's, a containing class's, then the assembly's; a derived class inherits none. Each
/// namespace gets a generated manifest named for it, <c>PaymentsJobs</c>, whose calls carry it. A job in no namespace
/// fails the build (ACTA0154, ACTA0155). The name is dotted kebab, at most 64 characters, and not <c>sys</c> or under
/// <c>sys.</c>. <see cref="IActaBuilder.OverrideNamespace{TManifest}"/> runs the jobs under another name in one container.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class JobNamespaceAttribute(string name) : Attribute
{
    /// <summary>The namespace's name, as every row, route and dashboard spells it.</summary>
    public string Name { get; } = name;
}
