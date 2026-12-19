using System.Reflection;
using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// Every call on the job's context is refused inside a database step's body, as the call's first act: the body writes
/// on the step's transaction only. The calls come from reflection, so one added later is held to the rule too.
/// </summary>
public sealed class DbStepClosedContextTests
{
    private static readonly MethodInfo[] s_calls =
    [
        .. typeof(JobContext)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            // EndsJob reads an exception and nothing else.
            .Where(m => !m.IsSpecialName && m.Name != nameof(JobContext.EndsJob)),
    ];

    [Fact]
    public async Task Every_call_is_refused_before_anything_else_inside_a_database_step_body()
    {
        var ctx = new RecordingJobContext();
        var open = new List<string>();

        await ctx.RunDbStepAsync("save", async _ =>
        {
            foreach (var declared in s_calls)
            {
                var call = declared.IsGenericMethodDefinition
                    ? declared.MakeGenericMethod([.. declared.GetGenericArguments().Select(_ => typeof(string))])
                    : declared;
                // Null and default arguments: a call that checked them first would throw for them, not the refusal.
                var arguments = call.GetParameters()
                    .Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)
                    .ToArray();

                Exception? thrown;
                try
                {
                    thrown = call.Invoke(ctx, arguments) is Task task ? await Record.ExceptionAsync(() => task) : null;
                }
                catch (TargetInvocationException ex)
                {
                    thrown = ex.InnerException;
                }

                var refusal = $"{declared.Name} inside the database step 'save' is refused";
                if (thrown is not InvalidOperationException || !thrown.Message.StartsWith(refusal, StringComparison.Ordinal))
                {
                    open.Add($"{declared}: {thrown?.GetType().Name ?? "ran"}");
                }
            }
        });

        Assert.NotEmpty(s_calls);
        Assert.Empty(open);
        Assert.Empty(ctx.Events);
    }

    [Fact]
    public async Task The_refusal_ends_with_the_body()
    {
        var ctx = new RecordingJobContext();

        await ctx.RunDbStepAsync("save", _ => Task.CompletedTask);
        await ctx.SetVariableAsync("after", 7);

        Assert.Equal(7, await ctx.GetVariableAsync<int>("after"));
    }
}
