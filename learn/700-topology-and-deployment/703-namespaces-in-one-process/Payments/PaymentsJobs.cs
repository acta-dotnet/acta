using Acta;

// learn: 1. Declare the second namespace in its own project
// A project declares one namespace, so the payment jobs live in a class library that the program references. The
// generator names the library's manifest `PaymentsJobs` after its namespace.
[assembly: JobNamespace("payments")]

// learn: end
namespace Acta.Learn.NamespacesInOneProcess.Payments;

public sealed record ChargePayment(string OrderId);

public static class ChargePaymentJob
{
    [Job("charge-payment")]
    public static void Handle(ChargePayment input) => Console.WriteLine($"charged {input.OrderId}");
}
