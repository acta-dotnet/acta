using Microsoft.Extensions.AI;

namespace AiAgent;

/// <summary>The three tools the model may ask for, and the code that runs each one.</summary>
public sealed class SupportTools(WorkerRun run, PaymentProvider payments)
{
    // Declarations only: they tell the model which tools exist and what each one takes, and they cannot be invoked.
    // The handler runs every call itself, one step each.
    public ChatOptions Options { get; } =
        new()
        {
            Tools =
            [
                Declare((string orderId) => "", "look_up_order", "Finds an order by its number."),
                Declare((string tracking) => "", "ask_carrier", "Asks the carrier where a parcel is."),
                Declare((string orderId, string amount) => "", "refund", "Refunds an order to the card that paid for it."),
            ],
        };

    private static AITool Declare(Delegate signature, string name, string description) =>
        AIFunctionFactory.Create(signature, name, description).AsDeclarationOnly();

    public async Task<string> RunAsync(FunctionCallContent call, string idempotencyKey, CancellationToken ct)
    {
        run.KillWorkerBeforeFirstTool();
        return call.Name switch
        {
            "look_up_order" => Say(call, $"Order {Text(call, "orderId")}: one espresso machine, 189.00 EUR, parcel ZX-77."),
            "ask_carrier" => Say(call, $"Parcel {Text(call, "tracking")}: lost in transit, no delivery."),
            "refund" => await payments.RefundAsync(Text(call, "orderId"), Text(call, "amount"), idempotencyKey, ct),
            _ => $"There is no tool named {call.Name}.",
        };
    }

    // An argument is a string while the model's answer is fresh, and JSON once it has been read back from its row.
    private static string Text(FunctionCallContent call, string name) => call.Arguments?[name]?.ToString() ?? "";

    private string Say(FunctionCallContent call, string result)
    {
        run.Say($"{call.Name} -> {result}");
        return result;
    }
}
