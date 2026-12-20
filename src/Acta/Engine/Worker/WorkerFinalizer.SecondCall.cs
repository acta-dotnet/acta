using System.Threading.Channels;

namespace Acta;

/// <summary>
/// The second completion call. One call is one session of the server, so when a full batch already waits behind the
/// one the loop takes, a second writer sends it at the same time. Less than a full batch waiting is what the loop's
/// next call takes anyway, so a worker whose write keeps up stays on one call.
/// </summary>
internal sealed partial class WorkerFinalizer
{
    // The second completion call, completed while none runs. Only the loop starts it.
    private Task _second = Task.CompletedTask;

    /// <summary>Writes full batches beside the loop for as long as one waits, then ends.</summary>
    private async Task WriteSecondAsync(ChannelReader<InFlightJob> reader, CancellationToken hostCt)
    {
        // The rest runs on the pool, so the loop goes straight on to its own write.
        await Task.Yield();
        var batch = new List<InFlightJob>(MaxBatch);
        // An entry held out of a full batch starts the next one, as in the loop.
        InFlightJob? held = null;
        while (held is not null || (!hostCt.IsCancellationRequested && reader.Count >= MaxBatch))
        {
            (_, held) = TakeBatch(held, reader, batch);
            if (batch.Count > 0)
            {
                await WriteBatchAsync(batch, hostCt);
            }
        }
    }
}
