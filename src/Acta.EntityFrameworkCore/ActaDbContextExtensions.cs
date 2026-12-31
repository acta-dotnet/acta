using System.Collections;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Acta.EntityFrameworkCore;

/// <summary>
/// Stages a job on a context registered with <c>UseActa()</c> or <c>UseActaOutbox()</c>. The next <c>SaveChangesAsync</c>
/// writes it in the transaction that writes the changes: its own, opened even for one statement or for no other write, or
/// the one the application opened on the context. <c>UseActa</c> enqueues it and wakes a worker once it commits;
/// <c>UseActaOutbox</c> writes it as an outbox row. A failed or cancelled save keeps the job staged, as EF Core keeps
/// unsaved entities, and disposing the context drops it. A retried save writes it again in its new transaction. The
/// synchronous <c>SaveChanges</c> refuses a context with staged jobs.
/// </summary>
public static class ActaDbContextExtensions
{
    /// <summary>Stages <paramref name="job"/>, built now, for the next <c>SaveChangesAsync</c> to write.</summary>
    [OverloadResolutionPriority(1)]
    public static StagedJob Enqueue<TInput>(this DbContext db, JobCall<TInput> job, Action<JobEnqueueOptionsBuilder>? configure = null)
        where TInput : notnull =>
        StepContextExtensions
            .ForStaging(db)
            .Stage(
                db,
                (jobs, transaction, ct) => jobs.EnqueueAsync(transaction, job, configure, ct),
                () => job,
                configure,
                builtAtSave: null
            );

    /// <summary>Stages <paramref name="job"/>, built now, for the next <c>SaveChangesAsync</c> to write.</summary>
    [OverloadResolutionPriority(1)]
    public static StagedJob Enqueue<TInput, TResult>(
        this DbContext db,
        JobCall<TInput, TResult> job,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
        where TInput : notnull
        where TResult : notnull =>
        StepContextExtensions
            .ForStaging(db)
            .Stage(
                db,
                (jobs, transaction, ct) => jobs.EnqueueAsync(transaction, job, configure, ct),
                () => job,
                configure,
                builtAtSave: null
            );

    /// <summary>Stages a job taking <paramref name="input"/>, built now, for the next <c>SaveChangesAsync</c> to write.</summary>
    public static StagedJob Enqueue<TInput>(this DbContext db, TInput input, Action<JobEnqueueOptionsBuilder>? configure = null)
        where TInput : notnull
    {
        var interceptor = StepContextExtensions.ForStaging(db);
        ArgumentNullException.ThrowIfNull(input);
        return interceptor.Stage(
            db,
            (jobs, transaction, ct) => jobs.EnqueueAsync(transaction, input, configure, ct),
            () => input,
            configure,
            builtAtSave: null
        );
    }

    /// <summary>
    /// Stages the job <paramref name="job"/> builds from <paramref name="entity"/> when the save writes it, including any
    /// key or foreign key the database generates on <paramref name="entity"/>. Loaded navigation references are copied onto
    /// the snapshot, but a related entity inserted in the same save gets its generated key on the live object only after
    /// commit (so <c>o.Customer.Id</c> or <c>o.Lines[0].Id</c> still reads <c>0</c>); read the foreign key on
    /// <paramref name="entity"/> (<c>o.CustomerId</c>) instead.
    /// </summary>
    [OverloadResolutionPriority(1)]
    public static StagedJob Enqueue<TEntity, TInput>(
        this DbContext db,
        TEntity entity,
        Func<TEntity, JobCall<TInput>> job,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
        where TEntity : class
        where TInput : notnull
    {
        var interceptor = StepContextExtensions.ForStaging(db);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(job);
        return interceptor.Stage(
            db,
            (jobs, transaction, ct) => jobs.EnqueueAsync(transaction, job(Saved(db, entity)), configure, ct),
            () => job(Saved(db, entity)),
            configure,
            builtAtSave: typeof(TInput)
        );
    }

    /// <inheritdoc cref="Enqueue{TEntity, TInput}(DbContext, TEntity, Func{TEntity, JobCall{TInput}}, Action{JobEnqueueOptionsBuilder})"/>
    [OverloadResolutionPriority(1)]
    public static StagedJob Enqueue<TEntity, TInput, TResult>(
        this DbContext db,
        TEntity entity,
        Func<TEntity, JobCall<TInput, TResult>> job,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
        where TEntity : class
        where TInput : notnull
        where TResult : notnull
    {
        var interceptor = StepContextExtensions.ForStaging(db);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(job);
        return interceptor.Stage(
            db,
            (jobs, transaction, ct) => jobs.EnqueueAsync(transaction, job(Saved(db, entity)), configure, ct),
            () => job(Saved(db, entity)),
            configure,
            builtAtSave: typeof(TInput)
        );
    }

    /// <summary>
    /// Stages the job taking the input <paramref name="input"/> builds from <paramref name="entity"/> when the save writes
    /// it, including any key or foreign key the database generates on <paramref name="entity"/>. Loaded navigation references
    /// are copied onto the snapshot, but a related entity inserted in the same save gets its generated key on the live object
    /// only after commit (so <c>o.Customer.Id</c> or <c>o.Lines[0].Id</c> still reads <c>0</c>); read the foreign key on
    /// <paramref name="entity"/> (<c>o.CustomerId</c>) instead.
    /// </summary>
    public static StagedJob Enqueue<TEntity, TInput>(
        this DbContext db,
        TEntity entity,
        Func<TEntity, TInput> input,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
        where TEntity : class
        where TInput : notnull
    {
        var interceptor = StepContextExtensions.ForStaging(db);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(input);
        return interceptor.Stage(
            db,
            (jobs, transaction, ct) => jobs.EnqueueAsync(transaction, input(Saved(db, entity)), configure, ct),
            () => input(Saved(db, entity)),
            configure,
            builtAtSave: typeof(TInput)
        );
    }

    /// <summary>
    /// The next number of the sequence <paramref name="name"/> (<see cref="ISequences"/>), taken on the context's current
    /// transaction: begin one with <c>Database.BeginTransactionAsync</c>, take the number, save and commit. A context that
    /// a step handed out is on the step's transaction already. After a failed save, roll the whole transaction
    /// back, or in a step let the failure leave the body: the savepoint EF Core set before the save keeps the
    /// number taken. The context is registered with <c>UseActa()</c>.
    /// </summary>
    public static Task<long> NextSequenceAsync(this DbContext db, string name, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var context = db.GetType().Name;
        if (ActaSaveInterceptor.Find(db.GetService<IDbContextOptions>()) is not { Outbox: null })
        {
            throw new InvalidOperationException(
                $"{context} is not registered with UseActa(), which db.NextSequenceAsync needs. Add .UseActa() to its options where the context is registered."
            );
        }

        if (db.Database.CurrentTransaction is not { } current)
        {
            throw new InvalidOperationException(
                $"{context} has no open transaction, so the number would commit apart from the row it is for: call "
                    + "Database.BeginTransactionAsync before db.NextSequenceAsync, and commit after the save."
            );
        }
        return ActaSaveInterceptor.Jobs(db).Sequences.NextAsync(current.GetDbTransaction(), name, ct);
    }

    /// <summary>
    /// The entity as the save writes it: EF Core sets a generated key on the entry at the insert, on the object only
    /// after the commit. Loaded navigation references are copied from the entry, still pointing to the live objects whose own
    /// generated keys are populated only after the commit.
    /// </summary>
    private static TEntity Saved<TEntity>(DbContext db, TEntity entity)
        where TEntity : class
    {
        var entry = db.Entry(entity);
        var copy = (TEntity)entry.CurrentValues.ToObject();
        foreach (var navigation in entry.Navigations)
        {
            if (navigation.CurrentValue is not { } loaded)
            {
                continue;
            }

            var metadata = navigation.Metadata;
            if (metadata.FieldInfo is { IsInitOnly: false } field && field.FieldType.IsInstanceOfType(loaded))
            {
                field.SetValue(copy, loaded);
            }
            else if (!metadata.IsIndexerProperty() && metadata.PropertyInfo is { CanWrite: true } property)
            {
                property.SetValue(copy, loaded);
            }
            else if (metadata.IsCollection && metadata.GetCollectionAccessor() is { } collection && loaded is IEnumerable items)
            {
                foreach (var item in items)
                {
                    if (item is not null)
                    {
                        collection.Add(copy, item, forMaterialization: true);
                    }
                }
            }
        }

        return copy;
    }
}
