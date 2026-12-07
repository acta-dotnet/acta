namespace Acta;

/// <summary>
/// One worker declared via <c>IActaBuilder.AddWorker&lt;TManifest&gt;(...)</c>. Carries the runtime's namespace and the
/// manifest it hosts, read by a deploy to write the <c>namespaces</c> row and the namespace's <c>definitions</c> rows,
/// and by <see cref="Acta.WorkerRuntime"/> at <c>InitializeAsync</c> to write the <c>workers</c> row.
/// </summary>
internal sealed record WorkerRegistration(
    string NamespaceName,
    string? OwnerTeam,
    string? Description,
    JobDescriptorManifest Manifest,
    IReadOnlyList<AlertChannelDeclaration> AlertChannels,
    OutboxRelayRegistration? Relay = null,
    IReadOnlyList<WorkerScheduleDeclaration>? Schedules = null
);
