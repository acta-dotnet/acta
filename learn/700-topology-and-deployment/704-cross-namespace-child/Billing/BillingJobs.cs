using Acta;

// learn: 1. Declare the billing namespace in its own project
// A project declares one namespace, so the billing jobs live in a class library that the program references. The
// generator names the library's manifest `BillingJobs` after its namespace.
[assembly: JobNamespace("billing")]

// learn: end
namespace Acta.Learn.CrossNamespaceChild.Billing;

public sealed record ChargePayment(string OrderId, decimal Amount);

public sealed record PaymentReceipt(string TransactionId);

public sealed class ChargePaymentJob
{
    [Job("charge-payment")]
    public async Task<PaymentReceipt> Handle(ChargePayment charge, CancellationToken ct)
    {
        await Task.Delay(200, ct);
        Console.WriteLine($"[billing] charged {charge.Amount:0.00} EUR for {charge.OrderId}");
        return new PaymentReceipt($"tx-{charge.OrderId}");
    }
}
