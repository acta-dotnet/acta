namespace Acta;

/// <summary>
/// One lane in one namespace: the Jobs that reference it run one at a time, in position order. Enqueue
/// upserts the row by <c>(namespace_id, lane_name)</c>, takes the next position from <see cref="LastPosition"/>,
/// and holds the row lock until the enqueuing transaction commits, so positions follow commit order. Every settle
/// of a laned Job takes the same lock before it promotes the next Blocked member, and retention takes it before it
/// deletes a lane no job state references.
/// </summary>
[DbTable("lanes", DisablePageLocks = true, FillFactor = 80, AggressiveAutovacuum = true)]
[DbPrimaryKey(Name = "pk_lanes", Columns = ["lane_id"])]
[DbUniqueIndex(Name = "ux_lanes_namespace_name", Columns = ["namespace_id", "lane_name"], Usage = "uniqueness")]
// A namespace's lanes in id order: recovery's lane repair walks them from a random id.
[DbIndex(Name = "ix_lanes_namespace", Columns = ["namespace_id", "lane_id"], Usage = "maintenance")]
[DbCheck(Name = "ck_lanes_last_position", Sql = "last_position >= 0")]
internal sealed class LaneEntity : IEntity<long>
{
    /// <summary>
    /// DB-assigned identity, referenced by <c>jobs_state.lane_id</c>.
    /// </summary>
    [DbColumn("lane_id", DbKind.Int64)]
    public long Id { get; init; }

    /// <summary>
    /// Owning namespace; logical FK to <c>namespaces.namespace_id</c> (no enforced FK, SP-side validation).
    /// </summary>
    [DbColumn("namespace_id", DbKind.Int32)]
    public int NamespaceId { get; init; }

    /// <summary>
    /// Caller-supplied lane, a name: trimmed, lowercased, dotted kebab of 1 to 128 characters. The C# layer
    /// canonicalizes it before any write.
    /// </summary>
    [DbColumn("lane_name", DbKind.AsciiString, Size = 128, CaseExact = true)]
    public string LaneName { get; init; } = default!;

    /// <summary>
    /// The last position an enqueue took in this lane; the next laned job takes the one above it. A lane retention
    /// deletes holds no member, so one created again starts at 0 with nothing to compare against.
    /// </summary>
    [DbColumn("last_position", DbKind.Int64, Default = DbDefault.Zero)]
    public long LastPosition { get; set; }

    /// <summary>When the lane was first used. Set server-side.</summary>
    [DbColumn("created_at_utc", DbKind.UtcInstant, Default = DbDefault.UtcNow)]
    public DateTime CreatedAtUtc { get; set; }
}
