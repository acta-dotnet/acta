namespace Acta;

/// <summary>
/// Puts every <c>[Job]</c> of the project in one namespace at compile time:
/// <c>[assembly: JobNamespace("payments")]</c>. The generated manifest takes the namespace's name, <c>PaymentsJobs</c>,
/// and its calls carry it. A project with jobs declares one, or its build fails with ACTA0154. The name is dotted
/// kebab, at most 64 characters, and not <c>sys</c> or under <c>sys.</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class JobNamespaceAttribute(string name) : Attribute
{
    /// <summary>The namespace's name, as every row, route and dashboard spells it.</summary>
    public string Name { get; } = name;
}
