using Microsoft.EntityFrameworkCore;

namespace Acta.EntityFrameworkCore;

/// <summary>
/// Stages a job on a context registered with <c>UseActa()</c> or <c>UseActaOutbox(...)</c>. The next <c>SaveChangesAsync</c>
/// writes it in the transaction that writes the changes: its own, opened even for one statement or for no other write, or
/// the one the application opened on the context. <c>UseActa</c> enqueues it and wakes a worker once it commits;
/// <c>UseActaOutbox</c> writes it as an outbox row. A failed or cancelled save keeps the job staged, as EF Core keeps
/// unsaved entities, and disposing the context drops it. A retried save writes it again in its new transaction. The
/// synchronous <c>SaveChanges</c> refuses a context with staged jobs.
/// </summary>
public static class ActaDbContextExtensions
{
    /// <summary>Stages <paramref name="job"/>, built now, for the next <c>SaveChangesAsync</c> to write.</summary>
    public static StagedJob Enqueue<TInput>(this DbContext db, JobCall<TInput> job, Action<JobEnqueueOptionsBuilder>? configure = null)
        where TInput : notnull =>
        ActaSaveInterceptor.Stage(
            db,
            (jobs, transaction, ct) => jobs.EnqueueAsync(transaction, job, configure, ct),
            () => job,
            configure,
            (manifest, descriptor) => manifest == job.Contract.ManifestType && descriptor.JobName == job.Contract.JobName
        );

    /// <summary>Stages <paramref name="job"/>, built now, for the next <c>SaveChangesAsync</c> to write.</summary>
    public static StagedJob Enqueue<TInput, TResult>(
        this DbContext db,
        JobCall<TInput, TResult> job,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
        where TInput : notnull
        where TResult : notnull =>
        ActaSaveInterceptor.Stage(
            db,
            (jobs, transaction, ct) => jobs.EnqueueAsync(transaction, job, configure, ct),
            () => job,
            configure,
            (manifest, descriptor) => manifest == job.Contract.ManifestType && descriptor.JobName == job.Contract.JobName
        );

    /// <summary>
    /// Stages the job <paramref name="job"/> builds from <paramref name="entity"/> when the save writes it, from the values
    /// the save writes, a key the database generates included. <paramref name="job"/> receives a copy of the entity's
    /// property values, without its navigations.
    /// </summary>
    public static StagedJob Enqueue<TEntity, TInput>(
        this DbContext db,
        TEntity entity,
        Func<TEntity, JobCall<TInput>> job,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
        where TEntity : class
        where TInput : notnull
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(job);
        return ActaSaveInterceptor.Stage(
            db,
            (jobs, transaction, ct) => jobs.EnqueueAsync(transaction, job(Saved(db, entity)), configure, ct),
            () => job(Saved(db, entity)),
            configure,
            (_, descriptor) => descriptor.InputType == typeof(TInput)
        );
    }

    /// <inheritdoc cref="Enqueue{TEntity, TInput}(DbContext, TEntity, Func{TEntity, JobCall{TInput}}, Action{JobEnqueueOptionsBuilder})"/>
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
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(job);
        return ActaSaveInterceptor.Stage(
            db,
            (jobs, transaction, ct) => jobs.EnqueueAsync(transaction, job(Saved(db, entity)), configure, ct),
            () => job(Saved(db, entity)),
            configure,
            (_, descriptor) => descriptor.InputType == typeof(TInput) && descriptor.ResultType == typeof(TResult)
        );
    }

    /// <summary>The entity as the save writes it: EF Core sets a generated key on the entry at the insert, on the object only after the commit.</summary>
    private static TEntity Saved<TEntity>(DbContext db, TEntity entity)
        where TEntity : class => (TEntity)db.Entry(entity).CurrentValues.ToObject();
}
