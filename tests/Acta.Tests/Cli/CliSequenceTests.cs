using Acta.Tests.AspNetCore.Fakes;
using Xunit;

namespace Acta.Tests.Cli;

/// <summary>
/// Parser and runner tests for <c>jobs sequence &lt;list|get|ensure&gt;</c>.
/// </summary>
public sealed class CliSequenceTests
{
    private static readonly string[] Get = ["sequence", "get", "invoice"];
    private static readonly string[] List = ["sequence", "list"];
    private static readonly string[] Ensure = ["sequence", "ensure", "invoice"];

    [Fact]
    public void Each_verb_parses_its_options_and_only_the_reads_are_reads()
    {
        var bare = Parse(List);
        Assert.Equal((CliVerb.SequenceList, null, null, null, false), (bare.Verb, bare.NamePrefix, bare.Take, bare.Cursor, bare.Json));
        Assert.True(bare.IsRead);

        var list = Parse([.. List, "--prefix", "invoice.", "--take", "5", "--after", "abc", "--json"]);
        Assert.Equal(("invoice.", 5, "abc", true), (list.NamePrefix, list.Take, list.Cursor, list.Json));

        var get = Parse([.. Get, "--json"]);
        Assert.Equal((CliVerb.SequenceGet, "invoice", true), (get.Verb, get.Target, get.Json));
        Assert.True(get.IsRead);

        var ensure = Parse([.. Ensure, "--at-least", "9223372036854775807", "--json"]);
        Assert.Equal((CliVerb.SequenceEnsure, "invoice", long.MaxValue, true), (ensure.Verb, ensure.Target, ensure.AtLeast, ensure.Json));
        Assert.False(ensure.IsRead);
        Assert.Equal(0, Parse([.. Ensure, "--at-least", "0"]).AtLeast);
    }

    public static TheoryData<string[], string> Refused =>
        new()
        {
            { ["sequence"], "Verb 'sequence' requires a subcommand: list, get, or ensure." },
            { ["sequence", "reset"], "Unknown sequence subcommand 'reset'. Expected: list, get, or ensure." },
            { ["sequence", "get"], "'jobs sequence get' requires a sequence name." },
            { ["sequence", "ensure", "--at-least", "5"], "'jobs sequence ensure' requires a sequence name." },
            { Ensure, "'jobs sequence ensure' requires '--at-least <n>'." },
            { [.. Ensure, "--at-least"], "Flag '--at-least' requires a value." },
            { [.. Ensure, "--at-least", "-1"], "Flag '--at-least' requires an integer >= 0." },
            { [.. Ensure, "--at-least", "1.5"], "Flag '--at-least' requires an integer >= 0." },
            { [.. Ensure, "--at-least", "104,283"], "Flag '--at-least' requires an integer >= 0." },
            { [.. Ensure, "--at-least", "9223372036854775808"], "Flag '--at-least' requires an integer >= 0." },
            { [.. Ensure, "--at-least", "5", "--reason", "x"], "Unknown flag '--reason'." },
            { [.. Get, "--at-least", "5"], "Flag '--at-least' is only valid for 'jobs sequence ensure'." },
            { [.. Get, "--prefix", "x"], "Flag '--prefix' is only valid for 'jobs sequence list'." },
            { [.. Get, "--take", "5"], "Flag '--take' is only valid for 'jobs sequence list'." },
            { [.. Get, "--after", "x"], "Flag '--after' is only valid for 'jobs sequence list'." },
            { [.. Get, "order"], "Unexpected argument 'order'." },
            { [.. List, "invoice"], "Unexpected argument 'invoice'. 'jobs sequence list' takes flags only." },
            { [.. List, "--prefix"], "Flag '--prefix' requires a value." },
            { [.. List, "--take", "0"], "Flag '--take' requires a positive integer." },
        };

    [Theory]
    [MemberData(nameof(Refused))]
    public void A_malformed_command_is_refused_with_its_reason(string[] args, string reason)
    {
        Assert.False(CliCommandParser.TryParse(args, out _, out var error));
        Assert.Equal(reason, error);
    }

    [Fact]
    public async Task A_list_hands_its_prefix_and_paging_to_the_api()
    {
        var jobs = new FakeJobs();
        var queries = new List<ListSequencesQuery>();
        jobs.Sequences.List = (query, _) =>
        {
            queries.Add(query);
            return Task.FromResult(new ListSequencesResponse([new("invoice.2026", 7)], "next", true, 1, null));
        };

        var listed = await ExecAsync(jobs, [.. List, "--prefix", "invoice.", "--take", "1", "--after", "abc"]);
        await ExecAsync(jobs, List);

        Assert.Equal((CliCommandRunner.ExitOk, Text("invoice.2026  7", "next-cursor: next"), ""), listed);
        Assert.Equal([new ListSequencesQuery("invoice.", 1, "abc"), new ListSequencesQuery()], queries);
    }

    [Fact]
    public async Task Get_and_ensure_print_the_stored_name_and_where_the_sequence_stands()
    {
        var jobs = new FakeJobs();
        var standing = (CliCommandRunner.ExitOk, Text("sequence: invoice", $"current: {FakeSequences.Current}"), "");

        Assert.Equal(standing, await ExecAsync(jobs, ["sequence", "get", "Invoice"]));
        Assert.Equal(standing, await ExecAsync(jobs, ["sequence", "ensure", "Invoice", "--at-least", "7"]));
        Assert.Equal(
            (CliCommandRunner.ExitOk, Text("sequence: invoice", "current: 104284"), ""),
            await ExecAsync(jobs, [.. Ensure, "--at-least", "104284"])
        );
    }

    [Fact]
    public async Task Get_of_a_missing_sequence_exits_two()
    {
        Assert.Equal(
            (CliCommandRunner.ExitNotFound, "", Text("sequence 'missing' not found.")),
            await ExecAsync(new FakeJobs(), ["sequence", "get", "missing"])
        );
    }

    private static string Text(params string[] lines) => string.Concat(lines.Select(line => line + Environment.NewLine));

    private static CliCommand Parse(string[] args)
    {
        Assert.True(CliCommandParser.TryParse(args, out var command, out var error), error);
        return command;
    }

    private static async Task<(int ExitCode, string Out, string Err)> ExecAsync(IJobs jobs, string[] args)
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        var exitCode = await new CliCommandRunner(jobs, [], [], output, error).RunAsync(Parse(args), TestContext.Current.CancellationToken);
        return (exitCode, output.ToString(), error.ToString());
    }
}
