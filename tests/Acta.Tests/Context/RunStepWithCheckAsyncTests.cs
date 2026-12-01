using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// The shapes a call to <c>RunStepWithCheckAsync</c> takes, compiled against Acta: which of the three forms each call
/// binds, which calls do not compile, and the argument checks.
/// </summary>
public sealed class RunStepWithCheckAsyncTests
{
    [Theory]
    [InlineData("step => api.ChargeAsync(ct), step => api.FindChargeAsync(ct)", "reference")]
    [InlineData("step => api.ChargeAsync(ct), step => api.FindChargeAsync()", "reference")]
    [InlineData("step => api.CountAsync(ct), step => api.FindCountAsync(ct)", "value")]
    [InlineData("step => api.SendAsync(ct), step => api.WasSentAsync(ct)", "no result")]
    [InlineData("step => api.ApproveAsync(ct), step => api.WasApprovedAsync(ct)", "value")]
    [InlineData("step => api.ApproveAsync(ct), step => api.WasSentAsync(ct)", "no result")]
    public void A_check_binds_the_form_of_its_step(string arguments, string form)
    {
        var (bound, diagnostics) = Compile($"await ctx.RunStepWithCheckAsync(\"charge-card\", {arguments});");

        Assert.Empty(diagnostics);
        Assert.Equal(form, bound);
    }

    [Theory]
    [InlineData("step => api.ChargeAsync(ct), step => api.FindCountAsync(ct)", "CS1662")]
    [InlineData("step => api.ChargeAsync(ct), step => api.FindChargeAsync(ct), atMostOnce: true", "CS1739")]
    [InlineData("step => api.MaybeCountAsync(ct), step => api.FindCountAsync(ct)", "CS1662")]
    public void A_check_that_does_not_fit_its_step_does_not_compile(string arguments, string error)
    {
        var (_, diagnostics) = Compile($"await ctx.RunStepWithCheckAsync(\"charge-card\", {arguments});");

        Assert.Contains(error, diagnostics);
    }

    // A bool body with a bool check binds the no-result form, so the result is dropped; a caller that reads it does not
    // compile, and a nullable check binds the value form.
    [Theory]
    [InlineData(
        "var approved = await ctx.RunStepWithCheckAsync(\"approve\", step => api.ApproveAsync(ct), step => api.WasSentAsync(ct));",
        "CS0815"
    )]
    [InlineData(
        "bool approved = await ctx.RunStepWithCheckAsync(\"approve\", step => api.ApproveAsync(ct), step => api.WasSentAsync(ct));",
        "CS0029"
    )]
    public void A_bool_result_read_from_a_bool_check_does_not_compile(string statement, string error) =>
        Assert.Contains(error, Compile(statement).Diagnostics);

    // A nullable reference body infers the type argument without its annotation and warns; naming it compiles clean.
    [Fact]
    public void A_nullable_reference_body_names_its_type_argument()
    {
        var inferred = Compile(
            "await ctx.RunStepWithCheckAsync(\"charge-card\", step => api.MaybeAsync(ct), step => api.FindChargeAsync(ct));"
        );
        var named = Compile(
            "await ctx.RunStepWithCheckAsync<string?>(\"charge-card\", step => api.MaybeAsync(ct), step => api.FindChargeAsync(ct));"
        );

        Assert.Equal("reference", inferred.Form);
        Assert.Equal(["CS8619"], inferred.Diagnostics);
        Assert.Equal("reference", named.Form);
        Assert.Empty(named.Diagnostics);
    }

    [Fact]
    public async Task A_null_body_or_check_is_refused_in_every_form()
    {
        var ctx = new RecordingJobContext();

        var refused = new[]
        {
            await Assert.ThrowsAsync<ArgumentNullException>(() =>
                ctx.RunStepWithCheckAsync("charge", null!, step => Task.FromResult<string?>(null))
            ),
            await Assert.ThrowsAsync<ArgumentNullException>(() =>
                ctx.RunStepWithCheckAsync("charge", step => Task.FromResult("ch_1"), (Func<StepContext, Task<string?>>)null!)
            ),
            await Assert.ThrowsAsync<ArgumentNullException>(() =>
                ctx.RunStepWithCheckAsync("count", null!, step => Task.FromResult<int?>(null))
            ),
            await Assert.ThrowsAsync<ArgumentNullException>(() =>
                ctx.RunStepWithCheckAsync("count", step => Task.FromResult(1), (Func<StepContext, Task<int?>>)null!)
            ),
            await Assert.ThrowsAsync<ArgumentNullException>(() =>
                ctx.RunStepWithCheckAsync("refund", null!, step => Task.FromResult(false))
            ),
            await Assert.ThrowsAsync<ArgumentNullException>(() =>
                ctx.RunStepWithCheckAsync("refund", step => Task.CompletedTask, (Func<StepContext, Task<bool>>)null!)
            ),
        };

        Assert.Equal(["body", "check", "body", "check", "body", "check"], refused.Select(ex => ex.ParamName));
        Assert.Empty(ctx.Steps);
    }

    private static (string? Form, string[] Diagnostics) Compile(string statement)
    {
        var (method, diagnostics) = ContextSnippet.Compile($"var api = new Api(); {statement}", "RunStepWithCheckAsync", Api);
        var form = method?.OriginalDefinition switch
        {
            null => null,
            { IsGenericMethod: false } => "no result",
            { TypeParameters: [{ HasValueTypeConstraint: true }] } => "value",
            _ => "reference",
        };
        return (form, diagnostics);
    }

    private const string Api = """
        public sealed class Api
        {
            public Task<string> ChargeAsync(CancellationToken ct) => Task.FromResult("ch_1");
            public Task<string?> FindChargeAsync(CancellationToken ct) => Task.FromResult<string?>(null);
            public Task<string?> FindChargeAsync() => Task.FromResult<string?>(null);
            public Task<string?> MaybeAsync(CancellationToken ct) => Task.FromResult<string?>(null);
            public Task<int> CountAsync(CancellationToken ct) => Task.FromResult(1);
            public Task<int?> FindCountAsync(CancellationToken ct) => Task.FromResult<int?>(null);
            public Task<int?> MaybeCountAsync(CancellationToken ct) => Task.FromResult<int?>(null);
            public Task SendAsync(CancellationToken ct) => Task.CompletedTask;
            public Task<bool> ApproveAsync(CancellationToken ct) => Task.FromResult(true);
            public Task<bool> WasSentAsync(CancellationToken ct) => Task.FromResult(false);
            public Task<bool?> WasApprovedAsync(CancellationToken ct) => Task.FromResult<bool?>(null);
        }
        """;
}
