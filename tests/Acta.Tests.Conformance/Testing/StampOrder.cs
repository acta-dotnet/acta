namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Rows written one after another, in the order the product lists them: by stamp, with the id breaking a tie. An id
/// promises identity only (docs/architecture-decisions.md, "An event id promises identity only"), so the rows of one
/// transaction, which share a stamp, carry no order between them.
/// </summary>
internal static class StampOrder
{
    /// <summary>Events by stamp, then execution number, then id: the order the alert projector reads them in.</summary>
    public static IOrderedEnumerable<EventEntity> InStampOrder(this IEnumerable<EventEntity> events) =>
        events.OrderBy(e => e.CreatedAtUtc).ThenBy(e => e.ExecutionNumber).ThenBy(e => e.Id);

    /// <summary>Jobs by stamp, then id: the order the ledger lists them in.</summary>
    public static IOrderedEnumerable<JobEntity> InStampOrder(this IEnumerable<JobEntity> jobs) =>
        jobs.OrderBy(j => j.CreatedAtUtc).ThenBy(j => j.Id);

    /// <summary>Alerts by stamp, then id: the order the alert list reads them in.</summary>
    public static IOrderedEnumerable<AlertEntity> InStampOrder(this IEnumerable<AlertEntity> alerts) =>
        alerts.OrderBy(a => a.CreatedAtUtc).ThenBy(a => a.Id);
}
