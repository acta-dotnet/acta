using System.Xml.Linq;
using Xunit;

namespace Acta.Tests.Contracts;

/// <summary>The XML shipped beside each assembly is what a handler author sees when choosing the first call.</summary>
public sealed class StepDocumentationTests
{
    [Theory]
    [InlineData("M:Acta.JobContext.RunStepAsync(System.String,System.Func{Acta.StepContext", "GetDbContextAsync", "first")]
    [InlineData("M:Acta.JobContext.RunStepAsync``1(System.String,System.Func{Acta.StepContext", "GetDbContextAsync", "first")]
    [InlineData("M:Acta.StepContext.GetDbConnectionAsync", "GetDbContextAsync first", "dispose")]
    [InlineData("M:Acta.StepContext.GetDbTransactionAsync", "GetDbContextAsync first", "dispose")]
    [InlineData("M:Acta.StepContext.NextSequenceAsync", "GetDbContextAsync", "first")]
    [InlineData("M:Acta.StepContext.EnqueueAsync(Acta.EnqueueJobRequest)", "GetDbContextAsync", "first")]
    [InlineData("M:Acta.StepContext.EnqueueAsync``1", "GetDbContextAsync", "first")]
    [InlineData("M:Acta.EntityFrameworkCore.StepContextExtensions.GetDbContextAsync", "first", "dispose")]
    [InlineData("M:Acta.IJobs.EnqueueJobsAsync(System.Data.Common.DbTransaction", "after commit", "peer")]
    [InlineData("T:Acta.StepFailedException", "pending", "no row")]
    public void The_shipped_summary_explains_the_rule_at_the_call(string prefix, string first, string second)
    {
        var file = prefix.StartsWith("M:Acta.EntityFrameworkCore.", StringComparison.Ordinal) ? "Acta.EntityFrameworkCore.xml" : "Acta.xml";
        var members = XDocument
            .Load(Path.Combine(AppContext.BaseDirectory, file))
            .Descendants("member")
            .Where(m => ((string?)m.Attribute("name"))?.StartsWith(prefix, StringComparison.Ordinal) == true)
            .Select(m => m.Element("summary")?.Value)
            .OfType<string>()
            .ToArray();
        Assert.NotEmpty(members);
        Assert.All(members, summary =>
        {
            Assert.Contains(first, summary, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(second, summary, StringComparison.OrdinalIgnoreCase);
        });
    }
}
