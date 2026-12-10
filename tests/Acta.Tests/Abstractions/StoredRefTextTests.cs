using System.Data.Common;
using Acta.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Acta.Tests.Abstractions;

/// <summary>
/// Text Acta stores holds the bare ref, also when the caller gave an address: an operator's audit line, and the messages
/// a handler's failure stores. An exception's own ref keeps the address it was given.
/// </summary>
public class StoredRefTextTests
{
    private static readonly JobRef Addressed = new(Guid.CreateVersion7(), "eu");

    [Fact]
    public void An_alert_control_audits_the_bare_ref()
    {
        using var cmd = new SqliteCommand();
        var alert = new AlertRef(Guid.CreateVersion7(), "eu");

        AlertControl.Bind(cmd, new SqliteDialect(), alert, "noted", "ops");

        var texts = cmd.Parameters.Cast<DbParameter>().Select(p => p.Value).OfType<string>().ToList();
        Assert.Contains($"alert {alert.Bare}: noted", texts);
        Assert.DoesNotContain(texts, text => text.Contains('@', StringComparison.Ordinal));
    }

    [Fact]
    public void A_lookup_names_its_job_by_the_bare_ref()
    {
        Assert.Equal(Addressed.Bare.ToString(), JobLookup.ByRef(Addressed).Named());
        Assert.DoesNotContain("@", JobLookup.ByRef(Addressed).NoJobMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_group_failure_lists_each_child_with_how_it_ended()
    {
        var late = new JobRef(Guid.CreateVersion7(), "eu");
        var group = new ChildGroupException([
            JobOutcome.Landed(7, Addressed, JobStatusCode.Failed),
            JobOutcome.Expired(8, late, JobStatusCode.Cancelled),
        ]);

        Assert.Equal($"2 child job(s) did not succeed: {Addressed.Bare}:Failed, {late.Bare}:TimedOut.", group.Message);
    }

    [Fact]
    public void A_wait_exception_prints_the_bare_ref_and_keeps_the_address()
    {
        var failed = new JobFailedException(7, Addressed, JobStatusCode.Failed);
        var timedOut = new JobWaitTimeoutException(7, Addressed);
        var missing = new JobResultMissingException(7, Addressed);
        var group = new ChildGroupException([JobOutcome.Landed(7, Addressed, JobStatusCode.Failed)]);

        Assert.Equal((Addressed, Addressed, Addressed), (failed.JobRef, timedOut.JobRef, missing.JobRef));
        Assert.All(new[] { failed.Message, timedOut.Message, missing.Message, group.Message }, message =>
        {
            Assert.Contains(Addressed.Bare.ToString(), message, StringComparison.Ordinal);
            Assert.DoesNotContain("@", message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void A_ref_addressed_to_another_ledger_is_never_retried()
    {
        Assert.True(NonRetryableExceptions.IsBuiltIn(new LedgerMismatchException("refused")));
    }
}
