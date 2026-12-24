using System.Reflection;
using System.Xml.Linq;

namespace Acta.Tests.Conformance.Testing;

/// <summary>The package versions <c>Directory.Packages.props</c> pins, and the version of a package a run is meant to load.</summary>
public static class PackagePins
{
    public const string SqlClient = "Microsoft.Data.SqlClient";

    /// <summary>The version the repository runs on, and the floor the shipped packages declare, the same where the pin names none.</summary>
    public static (string Version, string Floor) Of(string package)
    {
        var pin = XDocument
            .Load(Path.Combine(IntegrationConfig.FindRepoRoot(), "Directory.Packages.props"))
            .Descendants("PackageVersion")
            .Single(pin => (string?)pin.Attribute("Include") == package);
        var version = (string)pin.Attribute("Version")!;
        return (version, (string?)pin.Attribute("Floor") ?? version);
    }

    /// <summary>
    /// The version a run is meant to load. <c>ActaFloors</c> and <c>ActaSqlClientVersion</c> are environment variables the
    /// build reads as properties, so a run that sets one is restored, built and judged by the same word.
    /// </summary>
    public static string Meant(string package)
    {
        var (version, floor) = Of(package);
        if (package == SqlClient && Environment.GetEnvironmentVariable("ActaSqlClientVersion") is { Length: > 0 } named)
        {
            return named;
        }

        return Environment.GetEnvironmentVariable("ActaFloors") == "true" ? floor : version;
    }

    /// <summary>The package version of a loaded assembly: its assembly version carries the major alone.</summary>
    public static string Loaded(string assembly) =>
        Assembly.Load(assembly).GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
}
