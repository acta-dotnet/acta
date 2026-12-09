using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// The deployment version is compared as text and stored in ASCII columns, so one that a database would cut or
/// narrow is refused before a deploy or a worker start writes it.
/// </summary>
public sealed class DeploymentVersionTests
{
    private static string Of(string? version) =>
        WorkerRuntimeInitializer.DeploymentVersionOf(new JobsOptions { DeploymentVersion = version });

    [Theory]
    [InlineData("1.4.2+3f9c2ab71d")]
    [InlineData("build 42 (main)")]
    [InlineData("v")]
    public void A_printable_version_is_taken_as_given(string version) => Assert.Equal(version, Of(version));

    [Fact]
    public void An_unset_version_falls_back_to_the_entry_assembly_or_unknown() => Assert.NotEmpty(Of(null));

    [Theory]
    [InlineData("")]
    [InlineData(" v1")]
    [InlineData("v1 ")]
    [InlineData("izdaja-\u010d")]
    [InlineData("v1\tb")]
    [InlineData("v1\u007f")]
    public void A_version_a_database_would_narrow_is_refused(string version)
    {
        var refusal = Assert.Throws<InvalidOperationException>(() => Of(version));
        Assert.Contains("JobsOptions.DeploymentVersion", refusal.Message);
    }

    [Fact]
    public void A_version_is_at_most_its_column_long()
    {
        Assert.Equal(ActaTextLimits.DeploymentVersion, Of(new string('v', ActaTextLimits.DeploymentVersion)).Length);
        Assert.Throws<InvalidOperationException>(() => Of(new string('v', ActaTextLimits.DeploymentVersion + 1)));
    }
}
