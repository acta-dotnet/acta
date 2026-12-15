using Acta;
using Microsoft.Extensions.AI;

namespace AiAgent;

public sealed record Ticket(string Id, string Text);

public sealed class SupportAgent(IChatClient model, SupportTools desk)
{
    private const string Instructions =
        "You answer support tickets for a shop. Look the order up, ask the carrier where the parcel is, "
        + "refund what never arrived, then write the customer a short reply.";

    // learn: The handler
    [Job("support-ticket")]
    public async Task<string> Handle(Ticket ticket, JobContext ctx, CancellationToken ct)
    {
        List<ChatMessage> chat = [new(ChatRole.System, Instructions), new(ChatRole.User, ticket.Text)];

        for (var turn = 1; ; turn++)
        {
            // The model's answer is saved in your database. After a crash it is read from there:
            // the model is not called again, and you do not pay twice for the same answer.
            var reply = await ctx.RunStepAsync($"model-{turn}", step => model.GetResponseAsync(chat, desk.Options, ct));
            chat.AddRange(reply.Messages);

            var calls = reply.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            if (calls.Count == 0)
            {
                return reply.Text;
            }

            foreach (var (i, call) in calls.Index())
            {
                // A step is found again by its name, so the name must come out the same after a crash:
                // the number of the turn, and the place of the call in the model's answer.
                var n = $"{turn}-{i + 1}";

                // The job stops here until a person approves the refund. While it waits it is only saved
                // in your database: no process has to stay up for it, however long the person takes.
                if (call.Name == "refund")
                {
                    await ctx.WaitSignalAsync($"approve-{n}");
                }

                // After a crash this step can run a second time. Its key is the same both times,
                // so the payment provider can tell it is a repeat and refunds only once.
                var result = await ctx.RunStepAsync($"tool-{n}", step => desk.RunAsync(call, step.IdempotencyKey, ct));
                chat.Add(new(ChatRole.Tool, [new FunctionResultContent(call.CallId, result)]));
            }
        }
    }

    // learn: end
}
