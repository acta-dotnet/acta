using Microsoft.EntityFrameworkCore;

namespace Acta.EntityFrameworkCore;

/// <summary>
/// Lets an EF Core context stage Acta jobs: <c>services.AddDbContext&lt;ShopDb&gt;(o =&gt; o.UseNpgsql(cs).UseActa())</c>.
/// </summary>
public static class ActaDbContextOptionsBuilderExtensions
{
    /// <summary>
    /// Lets the context stage jobs with <c>db.Enqueue(...)</c>, which its <c>SaveChangesAsync</c> then writes in the save's
    /// transaction. Register the context with <c>AddDbContext</c>, <c>AddDbContextPool</c>, or <c>AddDbContextFactory</c> in
    /// the container that holds <c>UseActa</c>: the save enqueues through that container's <see cref="IJobs"/>.
    /// </summary>
    public static TBuilder UseActa<TBuilder>(this TBuilder options)
        where TBuilder : DbContextOptionsBuilder
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!ActaSaveInterceptor.IsRegistered(options.Options))
        {
            options.AddInterceptors(ActaSaveInterceptor.Instance);
        }
        return options;
    }
}
