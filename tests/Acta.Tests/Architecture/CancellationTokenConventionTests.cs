using System.Reflection;
using Xunit;

namespace Acta.Tests.Architecture;

/// <summary>
/// Holds every public async API across shipped assemblies to Acta's <see cref="CancellationToken"/> convention:
/// any non-override, non-framework-interface public method accepting a <see cref="CancellationToken"/> names it
/// <c>ct</c> and places it as the trailing parameter.
/// </summary>
public sealed class CancellationTokenConventionTests
{
    [Fact]
    public void Public_methods_with_cancellation_token_name_it_ct_and_place_it_last()
    {
        var violations = new List<string>();
        var checkedMethods = 0;

        foreach (var type in ShippedCode.Types.Where(t => t.IsPublic || t.IsNestedPublic))
        {
            var frameworkInterfaceMethods = GetExternalInterfaceImplementations(type);

            foreach (
                var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            )
            {
                if (method.IsSpecialName)
                {
                    continue;
                }

                // Skip CLR-synthesized async delegate helpers (BeginInvoke appends AsyncCallback and object after ct).
                if (typeof(Delegate).IsAssignableFrom(type) && method.Name is "BeginInvoke" or "EndInvoke")
                {
                    continue;
                }

                // Overrides inherit their parameter names and positions from the base class (often BCL/EF Core).
                if (method.GetBaseDefinition().DeclaringType != method.DeclaringType)
                {
                    continue;
                }

                if (frameworkInterfaceMethods.Contains(method))
                {
                    continue;
                }

                var parameters = method.GetParameters();
                var ctParams = parameters.Where(p => p.ParameterType == typeof(CancellationToken)).ToList();
                if (ctParams.Count == 0)
                {
                    continue;
                }

                checkedMethods++;
                var sig = $"{type.FullName}.{method.Name}({string.Join(", ", parameters.Select(p => $"{p.ParameterType.Name} {p.Name}"))})";
                if (ctParams.Count > 1)
                {
                    violations.Add($"{sig}: declares multiple CancellationToken parameters");
                    continue;
                }

                var ct = ctParams[0];
                if (ct.Position != parameters.Length - 1)
                {
                    violations.Add($"{sig}: CancellationToken parameter '{ct.Name}' must be the last parameter");
                }
                if (!string.Equals(ct.Name, "ct", StringComparison.Ordinal))
                {
                    violations.Add($"{sig}: CancellationToken parameter is named '{ct.Name}', expected 'ct'");
                }
            }
        }

        Assert.True(checkedMethods > 100, $"Expected > 100 public methods with CancellationToken; checked {checkedMethods}.");
        ArchitectureAssert.NoViolations(
            violations,
            "Name CancellationToken parameters 'ct' and place them last on public API methods (CONTRIBUTING.md)."
        );
    }

    private static HashSet<MethodInfo> GetExternalInterfaceImplementations(Type type)
    {
        var result = new HashSet<MethodInfo>();
        if (type.IsInterface)
        {
            return result;
        }

        foreach (var iface in type.GetInterfaces())
        {
            if (iface.Namespace?.StartsWith("Acta", StringComparison.Ordinal) == true)
            {
                continue;
            }
            var map = type.GetInterfaceMap(iface);
            foreach (var target in map.TargetMethods)
            {
                result.Add(target);
            }
        }

        return result;
    }
}
