using Microsoft.Extensions.Logging;
using Xunit;

namespace Acta.Tests.Runtime;

public class ContractDriftPolicyTests
{
    private static readonly ContractDrift Drift = new(
        "job",
        new DefinitionContract("A", null, 1, "json", 0, "none"),
        new DefinitionContract("B", null, 1, "json", 0, "none")
    );

    private static DurableNameDrift Names(bool removalProven) =>
        new("job", [new(DurableNameChange.Removed, "step", "charge-card", "none", null)], [], removalProven);

    [Fact]
    public void Fail_mode_refuses_a_payload_change_and_a_proven_removal()
    {
        Assert.True(ContractDriftPolicy.Refuses(ContractDriftMode.Fail, force: false, [Drift], []));
        Assert.True(ContractDriftPolicy.Refuses(ContractDriftMode.Fail, force: false, [], [Names(removalProven: true)]));
    }

    [Fact]
    public void Fail_mode_refuses_no_removal_it_cannot_prove_and_no_deploy_without_drift()
    {
        Assert.False(ContractDriftPolicy.Refuses(ContractDriftMode.Fail, force: false, [], [Names(removalProven: false)]));
        Assert.False(ContractDriftPolicy.Refuses(ContractDriftMode.Fail, force: false, [], []));
    }

    [Fact]
    public void Warn_mode_and_force_refuse_nothing()
    {
        Assert.False(ContractDriftPolicy.Refuses(ContractDriftMode.Warn, force: false, [Drift], [Names(removalProven: true)]));
        Assert.False(ContractDriftPolicy.Refuses(ContractDriftMode.Fail, force: true, [Drift], [Names(removalProven: true)]));
    }

    // The warning names each part of the contract that changed, with its stored and its new value, and no other part.
    [Theory]
    [InlineData("Shipping.ShipOrder", null, "json", "none", "input type ShipOrder -> Shipping.ShipOrder")]
    [InlineData("ShipOrder", "Shipping.Receipt", "json", "json", "result type none -> Shipping.Receipt, result format none -> json")]
    [InlineData("ShipOrder", null, "msgpack", "none", "input format json -> msgpack")]
    public void A_payload_warning_names_only_what_changed(
        string inputType,
        string? resultType,
        string inputFormat,
        string resultFormat,
        string expected
    )
    {
        var stored = new DefinitionContract("ShipOrder", null, 1, "json", 0, "none");
        var incoming = new DefinitionContract(
            inputType,
            resultType,
            inputFormat == "json" ? (byte)1 : (byte)3,
            inputFormat,
            resultFormat == "none" ? (byte)0 : (byte)1,
            resultFormat
        );
        var logger = new RecordingLogger();

        ContractDriftPolicy.Warn(logger, "shipping", [new ContractDrift("ship-order", stored, incoming)], []);

        Assert.Equal(expected, Assert.Single(logger.Details));
    }

    // A name warning lists the removed names only: an added name or a changed guard repeats no work.
    [Fact]
    public void A_name_warning_lists_the_removed_names()
    {
        var logger = new RecordingLogger();
        DurableNameDrift drift = new(
            "send-invoice",
            [
                new(DurableNameChange.Removed, "signal", "approved", "none", null),
                new(DurableNameChange.Removed, "step", "charge-card", "at-most-once", null),
                new(DurableNameChange.Added, "step", "charge", null, "at-most-once"),
                new(DurableNameChange.Guard, "step", "notify", "none", "check"),
            ],
            [],
            true
        );
        DurableNameDrift added = new("receipt", [new(DurableNameChange.Added, "step", "print", null, "none")], [], false);

        ContractDriftPolicy.Warn(logger, "billing", [], [drift, added]);

        Assert.Equal("signal approved, step charge-card", Assert.Single(logger.Details));
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string?> Details { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            var properties = state as IReadOnlyList<KeyValuePair<string, object?>> ?? [];
            Details.Add(properties.Single(p => p.Key == "ActaDetail").Value as string);
        }
    }
}
