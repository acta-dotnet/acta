namespace Acta.Tests.AspNetCore.Fakes;

/// <summary>
/// The whole fake world behind the dashboard host: <see cref="Jobs"/>, which the host registers as <see cref="IJobs"/>,
/// and by name the fake of each group it answers. Every facade member the HTTP API calls forwards to a settable delegate
/// named after it without Async, whose default answers from the fake's canned state; a test bends one behaviour by
/// replacing that delegate. Members the API never calls throw <see cref="NotSupportedException"/>.
/// </summary>
internal sealed class FakeOperations
{
    public FakeJobs Jobs { get; init; } = new();

    public FakeLedger Ledger => Jobs.Ledger;

    public FakeSchedules Schedules => Jobs.Schedules;

    public FakeCalendars Calendars => Jobs.Calendars;

    public FakeDefinitions Definitions => Jobs.Definitions;

    public FakeWorkers Workers => Jobs.Workers;

    public FakeAlerts Alerts => Jobs.Alerts;

    public FakeTenants Tenants => Jobs.Tenants;

    public FakeNamespaces Namespaces => Jobs.Namespaces;

    public FakeTags Tags => Jobs.Tags;

    public FakeOutbox Outbox => Jobs.Outbox;

    public DbProvider? Provider
    {
        get => Jobs.Provider;
        set => Jobs.Provider = value;
    }
}
