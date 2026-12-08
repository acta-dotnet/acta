namespace Acta;

/// <summary>
/// One <c>IWorkerBuilder.AddAlertChannel</c> declaration, carried on <see cref="WorkerRegistration"/> and
/// resolved from the worker's in-memory alert channel registry at delivery time.
/// </summary>
internal sealed class AlertChannelDeclaration
{
    public readonly string Name;
    public readonly string TransportKind;
    public readonly string Endpoint;
    public readonly bool Enabled;
    public readonly AlertSeverityCode MinSeverity;

    public AlertChannelDeclaration(string Name, string TransportKind, string Endpoint, bool Enabled, AlertSeverityCode MinSeverity)
    {
        this.Name = Name;
        this.TransportKind = TransportKind;
        this.Endpoint = Endpoint;
        this.Enabled = Enabled;
        this.MinSeverity = MinSeverity;
    }
}
