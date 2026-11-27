using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Tags;

/// <summary>
/// An upsert counts its target's tags after it holds the target's row, so one that waited behind a write filling the
/// last slot is refused at the cap.
/// </summary>
public sealed class PgUpsertTagLockSpec : ActaStorageTestBase<PgConformanceFixture>
{
    // The fact holds a namespaces row until the upsert waits on it.
    protected override bool OwnSchema => true;

    [Fact(DisplayName = "An upsert that waits behind a write filling the cap refuses a new name once that write commits")]
    public async Task An_upsert_behind_a_held_target_counts_the_tags_after_the_wait()
    {
        var ct = TestContext.Current.CancellationToken;
        var tags = Services.GetRequiredService<ITags>();
        var target = TagTarget.ForNamespace(TestNamespace);
        await tags.ReplaceAsync(
            target,
            [.. Enumerable.Range(0, TagLimits.MaxTagsPerTarget - 1).Select(i => new TagInput($"t{i}"))],
            ct: ct
        );

        // The holder is a tag write in flight: it holds the target's row and has added the last tag the cap allows.
        await using var holderConnection = await Db.OpenConnectionAsync(ct);
        await using var holder = await holderConnection.BeginTransactionAsync(ct);
        await using (var cmd = holderConnection.CreateCommand())
        {
            cmd.Transaction = holder;
            cmd.CommandText =
                $"SELECT FROM (SELECT n.namespace_id FROM {Db.Qualify("namespaces")} n "
                + $"WHERE n.namespace_id = {TestNamespaceId} FOR UPDATE) n; "
                + $"INSERT INTO {Db.Qualify("tags")} (entity_code, entity_id, tag_name) "
                + $"VALUES ({(byte)EntityCode.Namespace}, {TestNamespaceId}, 'last')";
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var upserting = tags.UpsertAsync(target, new TagInput("over"), ct);
        await LockWaitProbe.WaitAsync(Db, "upsert_tag_lock", LockWait.Row, upserting, holder, ct);
        await holder.CommitAsync(ct);

        await Assert.ThrowsAsync<ArgumentException>(() => upserting.WaitAsync(SpecWaits.Gate, ct));
        var stored = await Db.From<TagEntity>()
            .Where(t => t.EntityCode == EntityCode.Namespace && t.EntityId == TestNamespaceId)
            .ToListAsync(ct);
        Assert.Equal(TagLimits.MaxTagsPerTarget, stored.Count);
        Assert.DoesNotContain(stored, t => t.TagName == "over");
    }
}
