using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Acta.Tests.EntityFrameworkCore;

/// <summary>
/// The application's own save interceptor beside Acta's: while set, it suppresses every save, refuses it by throwing, or,
/// once a save completes, begins a transaction of its own, commits the current one first, throws, or answers another result.
/// </summary>
public sealed class Sibling : ISaveChangesInterceptor
{
    public bool Suppress { get; set; }

    public bool Refuse { get; set; }

    public bool BeginOnSaved { get; set; }

    public bool CommitOnSaved { get; set; }

    public bool ThrowOnSaved { get; set; }

    public int? SavedResult { get; set; }

    public async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default
    )
    {
        if (ThrowOnSaved)
        {
            throw new InvalidOperationException("The sibling failed after the save.");
        }

        if (CommitOnSaved && eventData.Context is { } committing)
        {
            await committing.Database.CommitTransactionAsync(cancellationToken);
        }

        if (BeginOnSaved && eventData.Context is { } db)
        {
            await db.Database.BeginTransactionAsync(cancellationToken);
        }

        return SavedResult ?? result;
    }

    public ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    ) =>
        Refuse ? throw new InvalidOperationException("The sibling refused the save.")
        : Suppress ? ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(0))
        : ValueTask.FromResult(result);
}
