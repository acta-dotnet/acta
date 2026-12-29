using System.Text.Json;
using Acta.Tests.AspNetCore.Fakes;
using Acta.Tests.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Cli;

/// <summary>
/// The runner resolves its target: a <c>job_...</c> target is a job ref, <c>id:&lt;n&gt;</c> the
/// internal id on a read verb only, and anything else, a bare integer included, an idempotency key. Any verb without a
/// target is a usage error. The fake IJobs resolves exactly one job, by <see cref="NothingJobs.KnownJobId"/>, its ref,
/// or <see cref="NothingJobs.KnownIdempotencyKey"/> in <c>shop</c>, and records every lookup and control, so each case
/// shows what the target resolved to.
/// </summary>
public sealed class CliCommandRunnerTests
{
    // internal because CliVerb is internal (CS0051); xUnit v3 discovers internal theories.
    [Theory]
    [InlineData(CliVerb.Info)]
    [InlineData(CliVerb.Status)]
    [InlineData(CliVerb.Input)]
    [InlineData(CliVerb.Result)]
    [InlineData(CliVerb.Events)]
    [InlineData(CliVerb.Explain)]
    [InlineData(CliVerb.Cancel)]
    [InlineData(CliVerb.Pause)]
    [InlineData(CliVerb.Resume)]
    [InlineData(CliVerb.Restart)]
    [InlineData(CliVerb.Signal)]
    [InlineData(CliVerb.Debug)]
    internal async Task A_verb_without_a_target_is_a_usage_error(CliVerb verb)
    {
        var error = new StringWriter();
        var jobs = new NothingJobs();
        var runner = new CliCommandRunner(jobs, [], ["shop"], new StringWriter(), error);

        var exit = await runner.RunAsync(
            new CliCommand(verb, Target: null, SignalName: "approval", null, null, null, Json: false),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(64, exit);
        Assert.Contains("Job target is missing", error.ToString());
        Assert.Empty(jobs.Lookups);
    }

    [Theory]
    [InlineData("cancel", "id:42")]
    [InlineData("pause", "id:42")]
    [InlineData("resume", "id:42")]
    [InlineData("restart", "ID:42")]
    [InlineData("signal", "id:42", "approval")]
    [InlineData("debug", "id:42")]
    public async Task A_control_given_an_internal_id_is_a_usage_error_that_resolves_nothing(params string[] args)
    {
        var (exit, _, error, jobs) = await RunArgsAsync(args);

        Assert.Equal(64, exit);
        Assert.Contains("A control takes a job ref or an idempotency key", error);
        Assert.Empty(jobs.Lookups);
        Assert.Empty(jobs.Controls);
        Assert.Empty(jobs.Signals);
    }

    [Theory]
    [InlineData("info", "id:42")]
    [InlineData("info", "ID:42")]
    [InlineData("status", "id:42")]
    [InlineData("input", "id:42")]
    [InlineData("result", "id:42")]
    [InlineData("events", "id:42")]
    public async Task A_read_given_an_internal_id_looks_the_job_up_by_it(params string[] args)
    {
        var (exit, _, _, jobs) = await RunArgsAsync(args);

        Assert.Equal(0, exit);
        Assert.Equal(JobLookup.ById(NothingJobs.KnownJobId), Assert.Single(jobs.Lookups));
    }

    [Fact]
    public async Task Explain_given_an_internal_id_looks_the_job_up_by_it()
    {
        var (exit, _, _, jobs) = await RunArgsAsync("explain", "id:42");

        // The fake explains nothing, so the read ends not found rather than refused as a usage error.
        Assert.Equal(2, exit);
        Assert.Equal(JobLookup.ById(NothingJobs.KnownJobId), Assert.Single(jobs.Lookups));
    }

    [Theory]
    [InlineData("info", "id:")]
    [InlineData("info", "id:0")]
    [InlineData("info", "id:abc")]
    public async Task An_id_that_is_not_a_positive_integer_is_a_usage_error(params string[] args)
    {
        var (exit, _, error, jobs) = await RunArgsAsync(args);

        Assert.Equal(64, exit);
        Assert.Contains("positive integer", error);
        Assert.Empty(jobs.Lookups);
    }

    /// <summary>The all-zero ref is well formed and names no job, so a verb looks it up, finds nothing, and acts on nothing.</summary>
    [Theory]
    [InlineData("info")]
    [InlineData("cancel")]
    public async Task The_all_zero_job_ref_names_no_job(string verb)
    {
        var (exit, _, error, jobs) = await RunArgsAsync(verb, "job_00000000000000000000000000000000");

        Assert.Equal(2, exit);
        Assert.Contains("job not found", error);
        Assert.Equal(JobLookup.ByRef(default), Assert.Single(jobs.Lookups));
        Assert.Empty(jobs.Controls);
    }

    /// <summary>
    /// A ref Acta minted that names no job adds a line saying when the ref was minted and what may have happened; a random
    /// ref and an idempotency key report the missing job alone.
    /// </summary>
    [Fact]
    public async Task A_missing_minted_ref_says_when_it_was_minted()
    {
        var minted = JobRef.New();

        var (mintedExit, _, mintedError, _) = await RunArgsAsync("info", minted.ToString());
        var (randomExit, _, randomError, _) = await RunArgsAsync("cancel", "job_3f2b8c1e9d4a4f6b8e7c5a2d1b0f9e8d");
        var (keyExit, _, keyError, _) = await RunArgsAsync("info", "no-such-key", "--ns", "shop");

        Assert.Equal((2, 2, 2), (mintedExit, randomExit, keyExit));
        Assert.Equal(
            ["job not found", JobLookup.ByRef(minted).NotFoundHint()!],
            mintedError.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
        );
        Assert.Equal("job not found" + Environment.NewLine, randomError);
        Assert.Equal("job not found" + Environment.NewLine, keyError);
    }

    [Fact]
    public async Task A_bare_integer_is_a_idempotency_key_in_the_namespace()
    {
        var (exit, _, _, jobs) = await RunArgsAsync("cancel", NothingJobs.KnownIdempotencyKey, "--ns", "shop");

        Assert.Equal(0, exit);
        Assert.Equal(JobLookup.ByIdempotencyKey("shop", NothingJobs.KnownIdempotencyKey), Assert.Single(jobs.Lookups));
        Assert.Equal(JobLookup.ById(NothingJobs.KnownJobId), Assert.Single(jobs.Controls));
    }

    /// <summary>
    /// The integer is the known job's internal id, and no job holds it as an idempotency key, so the verb finds
    /// nothing and acts on nothing.
    /// </summary>
    [Theory]
    [InlineData("cancel")]
    [InlineData("debug")]
    [InlineData("info")]
    public async Task A_bare_integer_never_addresses_the_internal_id(string verb)
    {
        var (exit, _, error, jobs) = await RunArgsAsync(verb, "42", "--ns", "shop");

        Assert.Equal(2, exit);
        Assert.Contains("job not found", error);
        Assert.Equal(JobLookup.ByIdempotencyKey("shop", "42"), Assert.Single(jobs.Lookups));
        Assert.Empty(jobs.Controls);
    }

    /// <summary>An address is a ref target: the verb looks the job up by the addressed ref.</summary>
    [Theory]
    [InlineData("info")]
    [InlineData("cancel")]
    public async Task An_addressed_ref_is_a_ref_lookup(string verb)
    {
        var address = "job_3f2b8c1e9d4a4f6b8e7c5a2d1b0f9e8d@eu";

        var (exit, _, _, jobs) = await RunArgsAsync(verb, address);

        Assert.Equal(2, exit);
        Assert.Equal(JobLookup.ByRef(JobRef.Parse(address)), Assert.Single(jobs.Lookups));
    }

    /// <summary>
    /// A ref followed by an @ and anything that is no ledger name is refused as malformed, while @ inside an idempotency key,
    /// one whose start is no ref, stays a key.
    /// </summary>
    [Theory]
    [InlineData("job_3f2b8c1e9d4a4f6b8e7c5a2d1b0f9e8d@")]
    [InlineData("job_3f2b8c1e9d4a4f6b8e7c5a2d1b0f9e8d@EU")]
    [InlineData("job_3f2b8c1e9d4a4f6b8e7c5a2d1b0f9e8d@eu@us")]
    [InlineData("job_3f2b8c1e9d4a4f6b8e7c5a2d1b0f9e8d@abcdefgh-ijklmn12")]
    [InlineData("job_3f2b8c1e9d4a4f6b8e7c5a2d1b0f9e8d@eu-")]
    public async Task A_ref_with_a_malformed_address_is_a_usage_error(string target)
    {
        var (exit, _, error, jobs) = await RunArgsAsync("cancel", target, "--ns", "shop");

        Assert.Equal(64, exit);
        Assert.Contains("not a job address", error);
        Assert.Empty(jobs.Lookups);
    }

    [Theory]
    [InlineData("order@9")]
    [InlineData("job_3f2b@eu")]
    [InlineData("@job_3f2b8c1e9d4a4f6b8e7c5a2d1b0f9e8d")]
    public async Task An_at_sign_in_an_idempotency_key_stays_a_key(string target)
    {
        var (exit, _, _, jobs) = await RunArgsAsync("cancel", target, "--ns", "shop");

        Assert.Equal(2, exit);
        Assert.Equal(JobLookup.ByIdempotencyKey("shop", target), Assert.Single(jobs.Lookups));
    }

    /// <summary>A target addressed to another ledger is refused by the lookup; the host prints its message and exits 64.</summary>
    [Fact]
    public async Task A_target_addressed_to_another_ledger_prints_the_refusal_and_exits_64()
    {
        var jobs = new NothingJobs();
        var invocation = new CliInvocation(["info", $"job_3f2b8c1e9d4a4f6b8e7c5a2d1b0f9e8d@{NothingJobs.RefusedLedger}"], ["shop"]);
        var services = new ServiceCollection()
            .AddSingleton<IJobs>(jobs)
            .AddSingleton(new SelectedProvider(DbProvider.Sqlite))
            .BuildServiceProvider();
        var error = new StringWriter();

        var exit = await new CliCommandHost(invocation, services).RunAsync(
            new StringWriter(),
            error,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(64, exit);
        Assert.Equal($"refused: {NothingJobs.RefusedLedger}" + Environment.NewLine, error.ToString());
    }

    [Fact]
    public async Task A_path_names_the_definitions_permanent_job()
    {
        var jobs = new NothingJobs { PermanentJob = ("shop", "nightly-sync") };

        var (exit, error) = await RunTargetAsync(jobs, "Shop/Nightly-Sync");

        Assert.Equal((0, ""), (exit, error));
        Assert.Equal(JobLookup.ById(NothingJobs.KnownJobId), Assert.Single(jobs.Controls));
    }

    /// <summary>A job's name may be as long as a key, so its path is longer than any key and is looked up as a path alone.</summary>
    [Fact]
    public async Task A_path_longer_than_a_key_names_the_permanent_job()
    {
        var job = new string('n', NameSyntax.ExtendedMaxLength);
        var jobs = new NothingJobs { PermanentJob = ("shop", job) };

        var (exit, error) = await RunTargetAsync(jobs, $"shop/{job}");

        Assert.Equal((0, ""), (exit, error));
        Assert.Equal(JobLookup.Permanent("shop", job), Assert.Single(jobs.Lookups));
        Assert.Equal(JobLookup.ById(NothingJobs.KnownJobId), Assert.Single(jobs.Controls));
    }

    /// <summary>One job found is the job meant, whichever namespace holds it, and no flag is asked for.</summary>
    [Fact]
    public async Task A_key_is_looked_up_in_every_registered_namespace()
    {
        var jobs = new NothingJobs();

        var (exit, error) = await RunTargetAsync(jobs, NothingJobs.KnownIdempotencyKey);

        Assert.Equal((0, ""), (exit, error));
        Assert.Equal([JobLookup.ByIdempotencyKey("shop", "4711"), JobLookup.ByIdempotencyKey("billing", "4711")], jobs.Lookups);
        Assert.Equal(JobLookup.ById(NothingJobs.KnownJobId), Assert.Single(jobs.Controls));
    }

    [Fact]
    public async Task A_target_that_names_several_jobs_is_refused_with_each_of_them_and_touches_none()
    {
        var jobs = new NothingJobs
        {
            OtherKeys = [("shop", "shop/nightly-sync"), ("billing", "shop/nightly-sync")],
            PermanentJob = ("shop", "nightly-sync"),
        };

        var (exit, error) = await RunTargetAsync(jobs, "shop/nightly-sync");

        Assert.Equal(64, exit);
        Assert.Collection(
            error.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries),
            line => Assert.Equal("'shop/nightly-sync' names 3 jobs. Give the ref of the one you mean:", line),
            line => Assert.EndsWith("  the job with this idempotency key in namespace shop", line, StringComparison.Ordinal),
            line => Assert.EndsWith("  the job with this idempotency key in namespace billing", line, StringComparison.Ordinal),
            line => Assert.EndsWith("  the permanent job of shop/nightly-sync", line, StringComparison.Ordinal)
        );
        Assert.Empty(jobs.Controls);
    }

    [Fact]
    public async Task With_ns_a_target_is_a_key_in_that_namespace_and_nothing_else()
    {
        var jobs = new NothingJobs { PermanentJob = ("shop", "nightly-sync") };

        var (exit, _) = await RunTargetAsync(jobs, "shop/nightly-sync", "--ns", "billing");

        Assert.Equal(2, exit);
        Assert.Equal(JobLookup.ByIdempotencyKey("billing", "shop/nightly-sync"), Assert.Single(jobs.Lookups));
        Assert.Empty(jobs.Controls);
    }

    [Fact]
    public async Task A_path_that_names_no_job_is_not_found_and_acts_on_nothing()
    {
        var jobs = new NothingJobs();

        Assert.Equal((2, "job not found" + Environment.NewLine), await RunTargetAsync(jobs, "shop/nightly-sync"));
        Assert.Contains(JobLookup.Permanent("shop", "nightly-sync"), jobs.Lookups);
        Assert.Empty(jobs.Controls);
    }

    /// <summary>A key may hold a slash, and one whose parts are not two names is only ever a key.</summary>
    [Theory]
    [InlineData("order/1042")]
    [InlineData("shop/nightly-sync/nightly")]
    [InlineData("shop/")]
    [InlineData("/nightly-sync")]
    public async Task A_key_with_a_slash_that_is_no_path_is_only_a_key(string target)
    {
        var jobs = new NothingJobs();

        Assert.Equal((2, "job not found" + Environment.NewLine), await RunTargetAsync(jobs, target));
        Assert.DoesNotContain(jobs.Lookups, lookup => lookup.Kind == JobLookupKind.Permanent && target != "order/1042");
    }

    private static async Task<(int Exit, string Error)> RunTargetAsync(NothingJobs jobs, string target, params string[] flags)
    {
        var error = new StringWriter();
        var runner = new CliCommandRunner(jobs, [], ["shop", "billing"], new StringWriter(), error);
        Assert.True(CliCommandParser.TryParse(["cancel", target, .. flags], out var command, out var parseError), parseError);

        var exit = await runner.RunAsync(command, TestContext.Current.CancellationToken);
        return (exit, error.ToString());
    }

    [Fact]
    public async Task A_bare_integer_is_a_key_in_every_namespace_and_never_an_id()
    {
        var (exit, _, _, jobs) = await RunArgsAsync("cancel", "42");

        Assert.Equal(2, exit);
        Assert.Equal([JobLookup.ByIdempotencyKey("shop", "42"), JobLookup.ByIdempotencyKey("billing", "42")], jobs.Lookups);
        Assert.Empty(jobs.Controls);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("restart")]
    [InlineData("signal", "approval")]
    [InlineData("clear-signal", "approval")]
    public async Task A_control_hands_the_operation_its_actor_or_the_os_user_name(params string[] verbAndName)
    {
        string[] control = [verbAndName[0], NothingJobs.KnownIdempotencyKey, .. verbAndName[1..], "--ns", "shop"];

        var (_, _, _, named) = await RunArgsAsync([.. control, "--actor", "ops-alice"]);
        var (_, _, _, unnamed) = await RunArgsAsync(control);
        var (_, json, _, _) = await RunArgsAsync([.. control, "--json"]);

        Assert.Equal("ops-alice", Assert.Single(named.Actors));
        Assert.Equal(Environment.UserName, Assert.Single(unnamed.Actors));
        // A script reading the answer tells the commands apart by the verb the operator typed.
        Assert.Equal(verbAndName[0], JsonElement.Parse(json).GetProperty("verb").GetString());
    }

    [Fact]
    public async Task Status_prints_the_job_and_its_status()
    {
        var (exit, text, _, _) = await RunArgsAsync("status", NothingJobs.KnownIdempotencyKey, "--ns", "shop");
        var (_, json, _, _) = await RunArgsAsync("status", NothingJobs.KnownIdempotencyKey, "--ns", "shop", "--json");

        Assert.Equal(0, exit);
        Assert.Contains("status: ready", text, StringComparison.Ordinal);
        Assert.Equal("ready", JsonElement.Parse(json).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Explain_prints_a_found_job_s_explanation_and_a_job_nobody_holds_is_not_found()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobs = new FakeJobs();
        var (output, expected) = (new StringWriter(), new StringWriter());
        var runner = new CliCommandRunner(jobs, [], ["billing"], output, new StringWriter());
        Assert.True(CliCommandParser.TryParse(["explain", FakeJobs.FoundJobRef.ToString()], out var found, out var error), error);
        Assert.True(CliCommandParser.TryParse(["explain", FakeJobs.MissingJobRef.ToString()], out var missing, out error), error);
        Assert.True(CliCommandParser.TryParse(["status", FakeJobs.MissingJobRef.ToString()], out var status, out error), error);

        var exit = await runner.RunAsync(found, ct);

        CliOutput.WriteExplanation(expected, (await ((IJobs)jobs).ExplainAsync(JobLookup.ByRef(FakeJobs.FoundJobRef), ct))!, json: false);
        Assert.Equal((0, expected.ToString()), (exit, output.ToString()));
        Assert.NotEmpty(output.ToString());
        Assert.Equal(2, await runner.RunAsync(missing, ct));
        Assert.Equal(2, await runner.RunAsync(status, ct));
    }

    /// <summary>Only a failed step is cleared by a restart: a succeeded one replays, and an interrupted one stays interrupted.</summary>
    [Fact]
    public async Task A_restart_that_applied_names_the_failed_steps_on_stderr()
    {
        var jobs = JobWithSteps(
            ("reserve-stock", StepStatus.Succeeded),
            ("charge-card", StepStatus.Failed),
            ("notify", StepStatus.Failed),
            ("refund", StepStatus.Interrupted)
        );

        var (exit, output, error) = await RestartAsync(jobs);

        Assert.Equal(0, exit);
        Assert.Equal("Failed at-most-once steps will run again: \"charge-card\", \"notify\"." + Environment.NewLine, error);
        Assert.Contains("action: applied", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_restart_that_applied_says_on_stderr_that_older_steps_were_not_checked()
    {
        var jobs = JobWithSteps(stepsHasMore: true, ("reserve-stock", StepStatus.Succeeded), ("refund", StepStatus.Interrupted));

        var (exit, output, error) = await RestartAsync(jobs);

        Assert.Equal(0, exit);
        Assert.Equal(
            "Steps older than the newest 2 were not checked: a failed at-most-once step among them will run again." + Environment.NewLine,
            error
        );
        Assert.Contains("action: applied", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_restart_under_json_keeps_stdout_to_the_json_and_the_step_notices_on_stderr()
    {
        var jobs = JobWithSteps(
            stepsHasMore: true,
            ("reserve-stock", StepStatus.Succeeded),
            ("charge-card", StepStatus.Failed),
            ("notify", StepStatus.Succeeded)
        );

        var (exit, output, error) = await RestartAsync(jobs, "--json");

        Assert.Equal(0, exit);
        Assert.Equal("applied", JsonElement.Parse(output).GetProperty("action").GetString());
        Assert.Equal(
            "Failed at-most-once steps will run again: \"charge-card\"."
                + Environment.NewLine
                + "Steps older than the newest 3 were not checked: a failed at-most-once step among them will run again."
                + Environment.NewLine,
            error
        );
    }

    [Fact]
    public async Task A_restart_with_no_failed_step_or_one_that_was_refused_says_nothing_about_steps()
    {
        var refused = JobWithSteps(stepsHasMore: true, ("charge-card", StepStatus.Failed));
        refused.Restart = (_, _, _, _, _) =>
            Task.FromResult(new RestartJobResponse(42, ControlAction.Rejected, JobStatus.Executing, FakeJobs.CurrentJobVersion));

        var (cleanExit, _, cleanError) = await RestartAsync(JobWithSteps(("reserve-stock", StepStatus.Succeeded)));
        var (refusedExit, _, refusedError) = await RestartAsync(refused);

        Assert.Equal((0, ""), (cleanExit, cleanError));
        Assert.Equal((1, ""), (refusedExit, refusedError));
    }

    [Fact]
    public async Task A_step_read_that_fails_does_not_stop_the_restart()
    {
        var jobs = new FakeJobs { Explain = (_, _) => throw new TimeoutException("The read timed out.") };

        var (exit, output, error) = await RestartAsync(jobs);

        Assert.Equal((0, ""), (exit, error));
        Assert.Contains("action: applied", output, StringComparison.Ordinal);
    }

    private static FakeJobs JobWithSteps(params (string Name, StepStatus Status)[] steps) => JobWithSteps(stepsHasMore: false, steps);

    private static FakeJobs JobWithSteps(bool stepsHasMore, params (string Name, StepStatus Status)[] steps) =>
        new()
        {
            Explain = (_, _) =>
                Task.FromResult<ExplainJobResponse?>(
                    new ExplainJobResponse(
                        JobId: 42,
                        JobRef: FakeJobs.FoundJobRef,
                        JobNamespace: "billing",
                        JobName: "send-invoice",
                        Status: JobStatus.Failed,
                        StatusMeaning: JobStatus.Failed.Description,
                        Headline: "Failed.",
                        ActiveWait: null,
                        Lease: null,
                        LastExecutedBy: null,
                        Steps: [.. steps.Select(s => new ExplainJobStep(s.Name, s.Status, s.Status.Description))],
                        StepsHasMore: stepsHasMore,
                        Reason: null,
                        NextActions: []
                    )
                ),
        };

    private static async Task<(int Exit, string Output, string Error)> RestartAsync(FakeJobs jobs, params string[] flags)
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        var runner = new CliCommandRunner(jobs, [], ["billing"], output, error);
        Assert.True(
            CliCommandParser.TryParse(["restart", FakeJobs.FoundJobRef.ToString(), .. flags], out var command, out var parseError),
            parseError
        );

        var exit = await runner.RunAsync(command, TestContext.Current.CancellationToken);
        return (exit, output.ToString(), error.ToString());
    }

    // Parsed from the operator's own spelling, against a host that registers two namespaces.
    private static async Task<(int Exit, string Output, string Error, NothingJobs Jobs)> RunArgsAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var jobs = new NothingJobs();
        var runner = new CliCommandRunner(jobs, [], ["shop", "billing"], output, error);

        Assert.True(CliCommandParser.TryParse(args, out var command, out var parseError), parseError);
        var exit = await runner.RunAsync(command, TestContext.Current.CancellationToken);
        return (exit, output.ToString(), error.ToString(), jobs);
    }

    [Fact]
    public async Task Signal_without_value_raises_presence_only()
    {
        var jobs = new NothingJobs();
        var runner = new CliCommandRunner(jobs, [], ["shop"], new StringWriter(), new StringWriter());

        var exit = await runner.RunAsync(
            new CliCommand(
                CliVerb.Signal,
                Target: NothingJobs.KnownIdempotencyKey,
                SignalName: "approval",
                SignalValue: null,
                null,
                null,
                Json: false
            ),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(0, exit);
        var call = Assert.Single(jobs.Signals);
        Assert.Equal(("approval", (byte)0, (byte[]?)null), call);
    }

    [Fact]
    public async Task Signal_with_value_passes_a_json_payload_through()
    {
        var jobs = new NothingJobs();
        var runner = new CliCommandRunner(jobs, [], ["shop"], new StringWriter(), new StringWriter());
        const string json = "{\"approved\":true}";

        var exit = await runner.RunAsync(
            new CliCommand(
                CliVerb.Signal,
                Target: NothingJobs.KnownIdempotencyKey,
                SignalName: "approval",
                SignalValue: json,
                null,
                null,
                Json: false
            ),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(0, exit);
        var (Name, FormatId, Value) = Assert.Single(jobs.Signals);
        Assert.Equal((byte)1, FormatId);
        Assert.Equal(json, System.Text.Encoding.UTF8.GetString(Value!));
    }

    [Theory]
    [InlineData(ControlAction.AlreadyInState, 0)]
    [InlineData(ControlAction.Rejected, 1)]
    public async Task A_repeat_raise_exits_0_and_a_refused_one_exits_1(ControlAction answer, int expectedExit)
    {
        // A raise repeating the signal's first value changed nothing and is no failure, as HTTP answers it 200.
        var jobs = new NothingJobs { SignalAction = answer };
        var runner = new CliCommandRunner(jobs, [], ["shop"], new StringWriter(), new StringWriter());

        var exit = await runner.RunAsync(
            new CliCommand(
                CliVerb.Signal,
                Target: NothingJobs.KnownIdempotencyKey,
                SignalName: "approval",
                SignalValue: null,
                null,
                null,
                Json: false
            ),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(expectedExit, exit);
    }

    [Fact]
    public async Task Signal_with_a_value_that_is_not_json_is_a_usage_error_and_raises_nothing()
    {
        var jobs = new NothingJobs();
        var error = new StringWriter();
        var runner = new CliCommandRunner(jobs, [], ["shop"], new StringWriter(), error);

        var exit = await runner.RunAsync(
            new CliCommand(
                CliVerb.Signal,
                Target: NothingJobs.KnownIdempotencyKey,
                SignalName: "approval",
                SignalValue: "approved",
                null,
                null,
                Json: false
            ),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(64, exit);
        Assert.StartsWith("--value:", error.ToString());
        Assert.Empty(jobs.Signals);
    }

    /// <summary>
    /// The read verbs resolve the target once, up front, then read again. Between the two the row can
    /// be purged - and "the job produced nothing" and "the job is gone" arrive at the CLI identically.
    /// Reporting the first as success would tell an operator a purged job simply had no output.
    /// </summary>
    [Theory]
    [InlineData("input")]
    [InlineData("result")]
    [InlineData("events")]
    public async Task A_read_verb_on_a_job_that_vanished_after_the_resolve_exits_not_found(string verb)
    {
        var (exit, output, error) = await RunVerbAsync(verb, vanished: true);

        Assert.Equal(2, exit);
        Assert.Contains("job not found", error);
        Assert.DoesNotContain("(no input)", output);
        Assert.DoesNotContain("(no result)", output);
        Assert.DoesNotContain("(no events)", output);
    }

    [Theory]
    [InlineData("input", "(no input)")]
    [InlineData("result", "(no result)")]
    [InlineData("events", "(no events)")]
    public async Task A_read_verb_on_a_live_job_with_nothing_to_show_still_succeeds(string verb, string expected)
    {
        var (exit, output, error) = await RunVerbAsync(verb, vanished: false);

        Assert.Equal(0, exit);
        Assert.Contains(expected, output);
        Assert.DoesNotContain("job not found", error);
    }

    /// <summary>A payload is all that stdout holds: JSON as it is stored, for a pipe, and any other format as base64.</summary>
    [Fact]
    public async Task Input_and_result_print_the_stored_payload_alone()
    {
        const string Json = """{"orderId":"A-1042","lines":3}""";
        var json = JobPayload.FromBytes(JobPayloadFormat.Json, System.Text.Encoding.UTF8.GetBytes(Json));
        var bytes = JobPayload.Bytes([1, 2, 3]);

        Assert.Equal((0, Json + Environment.NewLine), await PrintAsync("input", new FakeJobs { StoredInput = json, StoredResult = bytes }));
        Assert.Equal(
            (0, "AQID" + Environment.NewLine),
            await PrintAsync("result", new FakeJobs { StoredInput = json, StoredResult = bytes })
        );
        Assert.Equal((0, "AQID" + Environment.NewLine), await PrintAsync("input", new FakeJobs { StoredInput = bytes }));

        static async Task<(int Exit, string Output)> PrintAsync(string verb, FakeJobs jobs)
        {
            var (output, error) = (new StringWriter(), new StringWriter());
            Assert.True(
                CliCommandParser.TryParse([verb, FakeJobs.FoundJobRef.ToString()], out var command, out var parseError),
                parseError
            );
            var exit = await new CliCommandRunner(jobs, [], ["billing"], output, error).RunAsync(
                command,
                TestContext.Current.CancellationToken
            );
            Assert.Empty(error.ToString());
            return (exit, output.ToString());
        }
    }

    // The verb arrives as its CLI spelling because CliVerb is internal to the runtime; parsing it here
    // also proves the two cases address the same verbs an operator actually types.
    private static async Task<(int Exit, string Output, string Error)> RunVerbAsync(string verb, bool vanished)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var jobs = new NothingJobs { JobVanishedAfterResolve = vanished };
        var runner = new CliCommandRunner(jobs, [], ["shop"], output, error);

        Assert.True(CliCommandParser.TryParse([verb, NothingJobs.KnownIdempotencyKey], out var command, out var parseError), parseError);
        var exit = await runner.RunAsync(command, TestContext.Current.CancellationToken);
        return (exit, output.ToString(), error.ToString());
    }

    private sealed class NothingJobs : IJobs, ILedger
    {
        /// <summary>The one job this fake resolves, by this id, its ref, or its key in shop; every other target reads as absent.</summary>
        public const long KnownJobId = 42;

        /// <summary>The known job's idempotency key, an integer that is not its id.</summary>
        public const string KnownIdempotencyKey = "4711";

        /// <summary>The ledger name a lookup is refused for, as a ledger that is another refuses it.</summary>
        public const string RefusedLedger = "zz";

        /// <summary>Every lookup the runner resolved its target with.</summary>
        public List<JobLookup> Lookups { get; } = [];

        /// <summary>The jobs a cancel was applied to.</summary>
        public List<JobLookup> Controls { get; } = [];

        /// <summary>The actor each control ran as: the one named through <see cref="As"/> on the object it was called on.</summary>
        public List<string?> Actors { get; } = [];

        private string? _actor;

        // A copy, as the real operations answer: it shares this fake's lists, and this fake goes on recording no actor.
        public IJobs As(string? actor)
        {
            var acting = (NothingJobs)MemberwiseClone();
            acting._actor = actor;
            return acting;
        }

        public IJobs For(string ledgerName) => throw new NotSupportedException();

        /// <summary>
        /// Simulates the purge race the read verbs have to survive: the up-front resolve still returns
        /// the snapshot, but every later read finds the row gone. Without it, "no result" / "no events"
        /// and "no job" are indistinguishable.
        /// </summary>
        public bool JobVanishedAfterResolve { get; set; }

        /// <summary>Keys beside the known one that resolve to the known job, each in its namespace.</summary>
        public (string Namespace, string Key)[] OtherKeys { get; init; } = [];

        /// <summary>The definition whose permanent job is the known job, when there is one.</summary>
        public (string Namespace, string Job)? PermanentJob { get; init; }

        private static readonly JobRef KnownJobRef = new(new Guid("019826f0-0000-7000-8000-00000000002a"));

        private static bool Resolves(JobLookup job) =>
            job.Kind switch
            {
                JobLookupKind.JobId => job.JobId == KnownJobId,
                JobLookupKind.JobRef => job.JobRef == KnownJobRef,
                JobLookupKind.IdempotencyKey => job is { JobNamespace: "shop", IdempotencyKey: KnownIdempotencyKey },
                _ => false,
            };

        public Task<GetJobResponse?> GetAsync(JobLookup job, CancellationToken ct = default)
        {
            Lookups.Add(job);
            if (job.JobRef.Ledger == RefusedLedger)
            {
                throw new LedgerMismatchException($"refused: {RefusedLedger}");
            }

            return Task.FromResult(
                Resolves(job)
                || OtherKeys.Contains((job.JobNamespace ?? "", job.IdempotencyKey ?? ""))
                || (job.Kind == JobLookupKind.Permanent && PermanentJob == (job.JobNamespace, job.JobName))
                    ? new GetJobResponse(
                        JobId: KnownJobId,
                        JobRef: KnownJobRef,
                        Kind: JobKind.Ordinary,
                        JobNamespace: "shop",
                        DefinitionId: 1,
                        JobName: "send-email",
                        LineageRootJobId: null,
                        LineageRootJobRef: null,
                        ParentJobId: null,
                        ParentJobRef: null,
                        TenantId: null,
                        TenantName: null,
                        IdempotencyKey: KnownIdempotencyKey,
                        CorrelationKey: null,
                        ConcurrencyKey: null,
                        InputFormatId: 0,
                        InputByteLength: null,
                        ResultFormatId: 0,
                        ResultByteLength: null,
                        Status: JobStatus.Ready,
                        Priority: JobPriority.Normal,
                        Lane: null,
                        BlockedBehindJobId: null,
                        BlockedBehindJobRef: null,
                        NextRunAtUtc: null,
                        ExecutionNumber: 0,
                        FailureCount: 0,
                        LeasedByWorkerId: null,
                        LeaseExpiresAtUtc: null,
                        RetentionUntilUtc: null,
                        CreatedAtUtc: new DateTime(2026, 6, 11, 8, 0, 0, DateTimeKind.Utc),
                        ModifiedAtUtc: new DateTime(2026, 6, 11, 8, 0, 0, DateTimeKind.Utc),
                        LeasedByWorkerRef: null,
                        Version: 3
                    )
                    : null
            );
        }

        public Task<ExplainJobResponse?> ExplainAsync(JobLookup job, CancellationToken ct = default) =>
            Task.FromResult<ExplainJobResponse?>(null);

        public Task<GetJobLineageMapResponse?> GetLineageMapAsync(
            JobLookup job,
            GetJobLineageMapOptions? options = null,
            CancellationToken ct = default
        ) => Task.FromResult<GetJobLineageMapResponse?>(null);

        public Task<JobHandle> EnqueueAsync(EnqueueJobRequest request, CancellationToken ct = default) => throw new NotSupportedException();

        public ISchedules Schedules => throw new NotSupportedException();
        public ICalendars Calendars => throw new NotSupportedException();
        public IDefinitions Definitions => throw new NotSupportedException();
        public IWorkers Workers => throw new NotSupportedException();
        public IAlerts Alerts => throw new NotSupportedException();
        public ITenants Tenants => throw new NotSupportedException();
        public INamespaces Namespaces => throw new NotSupportedException();
        public ITags Tags => throw new NotSupportedException();
        public IOutbox Outbox => throw new NotSupportedException();
        public ILedger Ledger => this;
        public DbProvider? Provider => DbProvider.Sqlite;

        public Task<ListJobsResponse> ListAsync(ListJobsQuery? query = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        /// <summary>The job carries no retained events; whether it still exists is the status read.</summary>
        public Task<ListEventsResponse> ListEventsAsync(ListEventsQuery? query = null, CancellationToken ct = default) =>
            Task.FromResult(new ListEventsResponse([], null, false, 50, null));

        public Task<GetOverviewResponse> GetOverviewAsync(GetOverviewQuery? query = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        Task<GetLedgerResponse?> ILedger.GetAsync(CancellationToken ct) => Task.FromResult<GetLedgerResponse?>(null);

        Task<ListLedgersResponse> ILedger.ListAsync(ListLedgersQuery? query, CancellationToken ct) => throw new NotSupportedException();

        GetLedgerResponse? ILedger.Current => null;

        public Task<JobHandle> EnqueueAsync<TInput>(
            TInput input,
            Action<JobEnqueueOptionsBuilder>? configure = null,
            CancellationToken ct = default
        )
            where TInput : notnull => throw new NotSupportedException();

        public Task<JobOutcome> CallAsync<TInput>(
            TInput input,
            TimeSpan? timeout = null,
            Action<JobEnqueueOptionsBuilder>? configure = null,
            CancellationToken ct = default
        )
            where TInput : notnull => throw new NotSupportedException();

        public Task<JobOutcome> CallAsync<TInput>(
            JobCall<TInput> job,
            TimeSpan? timeout = null,
            Action<JobEnqueueOptionsBuilder>? configure = null,
            CancellationToken ct = default
        )
            where TInput : notnull => throw new NotSupportedException();

        public Task<JobHandle> EnqueueAsync<TInput>(
            JobCall<TInput> job,
            Action<JobEnqueueOptionsBuilder>? configure = null,
            CancellationToken ct = default
        )
            where TInput : notnull => throw new NotSupportedException();

        public Task<JobHandle<TResult>> EnqueueAsync<TInput, TResult>(
            JobCall<TInput, TResult> job,
            Action<JobEnqueueOptionsBuilder>? configure = null,
            CancellationToken ct = default
        )
            where TInput : notnull
            where TResult : notnull => throw new NotSupportedException();

        public Task<EnqueueJobResponse> EnqueueAsync<TInput>(
            System.Data.Common.DbTransaction transaction,
            JobCall<TInput> job,
            Action<JobEnqueueOptionsBuilder>? configure = null,
            CancellationToken ct = default
        )
            where TInput : notnull => throw new NotSupportedException();

        public Task<EnqueueJobResponse> EnqueueAsync<TInput, TResult>(
            System.Data.Common.DbTransaction transaction,
            JobCall<TInput, TResult> job,
            Action<JobEnqueueOptionsBuilder>? configure = null,
            CancellationToken ct = default
        )
            where TInput : notnull
            where TResult : notnull => throw new NotSupportedException();

        public Task<JobOutcome> WaitAsync(JobLookup job, TimeSpan? timeout = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<JobOutcome<TResult>> WaitAsync<TResult>(JobLookup job, TimeSpan? timeout = null, CancellationToken ct = default)
            where TResult : notnull => throw new NotSupportedException();

        public Task<JobOutcome<TResult>> CallAsync<TInput, TResult>(
            JobCall<TInput, TResult> job,
            TimeSpan? timeout = null,
            Action<JobEnqueueOptionsBuilder>? configure = null,
            CancellationToken ct = default
        )
            where TInput : notnull
            where TResult : notnull => throw new NotSupportedException();

        public EnqueueJobRequest CreateRequest<TInput>(TInput input, Action<JobEnqueueOptionsBuilder>? configure = null)
            where TInput : notnull => throw new NotSupportedException();

        public EnqueueJobRequest CreateRequest<TInput>(JobCall<TInput> job, Action<JobEnqueueOptionsBuilder>? configure = null)
            where TInput : notnull => throw new NotSupportedException();

        public EnqueueJobRequest CreateRequest<TInput, TResult>(
            JobCall<TInput, TResult> job,
            Action<JobEnqueueOptionsBuilder>? configure = null
        )
            where TInput : notnull
            where TResult : notnull => throw new NotSupportedException();

        public Task<EnqueueJobsResponse> EnqueueJobsAsync(IReadOnlyList<EnqueueJobRequest> requests, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<EnqueueJobResponse> EnqueueAsync(
            System.Data.Common.DbTransaction transaction,
            EnqueueJobRequest request,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<EnqueueJobResponse> EnqueueAsync<TInput>(
            System.Data.Common.DbTransaction transaction,
            TInput input,
            Action<JobEnqueueOptionsBuilder>? configure = null,
            CancellationToken ct = default
        )
            where TInput : notnull => throw new NotSupportedException();

        public Task<EnqueueJobsResponse> EnqueueJobsAsync(
            System.Data.Common.DbTransaction transaction,
            IReadOnlyList<EnqueueJobRequest> requests,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<GetJobIdResponse?> GetIdAsync(JobLookup job, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<GetJobStatusResponse?> GetStatusAsync(JobLookup job, CancellationToken ct = default) =>
            Task.FromResult<GetJobStatusResponse?>(
                JobVanishedAfterResolve || job.Kind != JobLookupKind.JobId || job.JobId != KnownJobId
                    ? null
                    : new GetJobStatusResponse(JobStatus.Ready)
            );

        /// <summary>The job carries no input; whether it still exists is the status read.</summary>
        public Task<GetJobInputResponse?> GetInputAsync(JobLookup job, CancellationToken ct = default) =>
            Task.FromResult<GetJobInputResponse?>(null);

        public Task<TInput> GetInputAsync<TInput>(JobLookup job, CancellationToken ct = default)
            where TInput : notnull => throw new NotSupportedException();

        public Task<(bool Found, TInput? Value)> TryGetInputAsync<TInput>(JobLookup job, CancellationToken ct = default)
            where TInput : notnull => throw new NotSupportedException();

        /// <summary>The job produced no result; whether it still exists is the status read.</summary>
        public Task<GetJobResultResponse?> GetResultAsync(JobLookup job, CancellationToken ct = default) =>
            Task.FromResult<GetJobResultResponse?>(null);

        public Task<ListJobCheckpointsResponse> ListCheckpointsAsync(ListJobCheckpointsQuery query, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<GetJobCheckpointValueResponse?> GetCheckpointValueAsync(
            JobLookup job,
            CheckpointKind kind,
            string name,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<ListJobStepsResponse> ListStepsAsync(ListJobStepsQuery query, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<T?> GetVariableOrDefaultAsync<T>(JobLookup job, string name, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<(bool Found, T? Value)> TryGetVariableAsync<T>(JobLookup job, string name, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<T?> GetProgressOrDefaultAsync<T>(JobLookup job, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<(bool Found, T? Value)> TryGetProgressAsync<T>(JobLookup job, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<T?> GetSignalValueOrDefaultAsync<T>(JobLookup job, string name, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<(bool Found, T? Value)> TryGetSignalValueAsync<T>(JobLookup job, string name, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<TResult?> GetStepResultOrDefaultAsync<TResult>(JobLookup job, string name, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<(bool Found, TResult? Value)> TryGetStepResultAsync<TResult>(
            JobLookup job,
            string name,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<(bool Found, TResult? Value)> TryGetResultAsync<TResult>(JobLookup job, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CancelJobResponse> CancelAsync(
            JobLookup job,
            string? reasonMessage = null,
            long? expectedVersion = null,
            CancellationToken ct = default
        )
        {
            Controls.Add(job);
            Actors.Add(_actor);
            return Task.FromResult(new CancelJobResponse(KnownJobId, ControlAction.Applied, JobStatus.Cancelled, 4));
        }

        public Task<PauseJobResponse> PauseAsync(
            JobLookup job,
            string? reasonMessage = null,
            long? expectedVersion = null,
            CancellationToken ct = default
        )
        {
            Actors.Add(_actor);
            return Task.FromResult(new PauseJobResponse(KnownJobId, ControlAction.Applied, JobStatus.Paused, 4));
        }

        public Task<ResumeJobResponse> ResumeAsync(
            JobLookup job,
            string? reasonMessage = null,
            long? expectedVersion = null,
            CancellationToken ct = default
        )
        {
            Actors.Add(_actor);
            return Task.FromResult(new ResumeJobResponse(KnownJobId, ControlAction.Applied, JobStatus.Ready, 4));
        }

        public Task<RestartJobResponse> RestartAsync(
            JobLookup job,
            string? reasonMessage = null,
            long? expectedVersion = null,
            CancellationToken ct = default
        )
        {
            Actors.Add(_actor);
            return Task.FromResult(new RestartJobResponse(KnownJobId, ControlAction.Applied, JobStatus.Ready, 4));
        }

        public Task<RescheduleJobResponse> RescheduleAsync(
            JobLookup job,
            DateTimeOffset? nextRunAtUtc = null,
            string? reasonMessage = null,
            long? expectedVersion = null,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<ReprioritizeJobResponse> ReprioritizeAsync(
            JobLookup job,
            JobPriority priority,
            string? reasonMessage = null,
            long? expectedVersion = null,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<UpdateJobInputResponse> UpdateInputAsync(
            JobLookup job,
            JobPayload input,
            string? reasonMessage = null,
            long? expectedVersion = null,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<RaiseJobSignalResponse> RaiseSignalAsync<T>(JobLookup job, string name, T value, CancellationToken ct = default) =>
            throw new NotSupportedException();

        /// <summary>Recorded signal raises with the delivered payload format and bytes (null when presence-only).</summary>
        public List<(string Name, byte FormatId, byte[]? Value)> Signals { get; } = [];

        /// <summary>What every raise answers.</summary>
        public ControlAction SignalAction { get; set; } = ControlAction.Applied;

        public Task<RaiseJobSignalResponse> RaiseSignalAsync(JobLookup job, string name, JobPayload value, CancellationToken ct = default)
        {
            Signals.Add((name, value.Format.Id, value.IsNone ? null : value.Data.ToArray()));
            Actors.Add(_actor);
            return Task.FromResult(new RaiseJobSignalResponse(1, SignalAction, JobStatus.Ready));
        }

        public Task<ClearJobSignalResponse> ClearSignalAsync(JobLookup job, string name, CancellationToken ct = default)
        {
            Actors.Add(_actor);
            return Task.FromResult(new ClearJobSignalResponse(KnownJobId, ControlAction.Applied, JobStatus.Ready));
        }
    }
}
