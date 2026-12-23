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

    private static readonly DurableNameDrift LostGuard = new(
        "job",
        [new(DurableNameChange.Guard, "step", "charge-card", "at-most-once", "none")],
        [],
        false
    );

    [Fact]
    public void Fail_mode_refuses_a_payload_change_a_proven_removal_and_a_lost_guard()
    {
        Assert.True(ContractDriftPolicy.Refuses(ContractDriftMode.Fail, force: false, [Drift], []));
        Assert.True(ContractDriftPolicy.Refuses(ContractDriftMode.Fail, force: false, [], [Names(removalProven: true)]));
        Assert.True(ContractDriftPolicy.Refuses(ContractDriftMode.Fail, force: false, [], [LostGuard]));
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
        DurableNameDrift[] names = [Names(removalProven: true), LostGuard];

        Assert.False(ContractDriftPolicy.Refuses(ContractDriftMode.Warn, force: false, [Drift], names));
        Assert.False(ContractDriftPolicy.Refuses(ContractDriftMode.Fail, force: true, [Drift], names));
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

    // A stored payload carries its format's id and a reader knows the format by name, so either one changing is a change.
    [Theory]
    [InlineData((byte)2, "json")]
    [InlineData((byte)1, "json-v2")]
    public void A_format_whose_id_or_name_alone_changed_is_a_change(byte formatId, string formatName)
    {
        var stored = new DefinitionContract("ShipOrder", "Receipt", 1, "json", 1, "json");

        Assert.Equal(
            $"input format json -> {formatName}",
            ContractDriftPolicy.Changes(stored, stored with { InputFormatId = formatId, InputFormatName = formatName })
        );
        Assert.Equal(
            $"result format json -> {formatName}",
            ContractDriftPolicy.Changes(stored, stored with { ResultFormatId = formatId, ResultFormatName = formatName })
        );
    }

    // A step that lost its guard gets a warning of its own, which names the steps and no other guard change.
    [Fact]
    public void A_guard_warning_lists_the_steps_that_lost_their_guard()
    {
        var logger = new RecordingLogger();
        DurableNameDrift drift = new(
            "send-invoice",
            [
                new(DurableNameChange.Guard, "step", "charge-card", "at-most-once", "none"),
                new(DurableNameChange.Guard, "step", "refund", "none/at-most-once", "none"),
                new(DurableNameChange.Guard, "step", "notify", "none", "at-most-once"),
            ],
            [],
            false
        );

        ContractDriftPolicy.Warn(logger, "billing", [], [drift]);

        Assert.Equal("charge-card, refund", Assert.Single(logger.Details));
    }

    // A name warning lists the removed names only: an added name or a guard that was not lost repeats no work.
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
