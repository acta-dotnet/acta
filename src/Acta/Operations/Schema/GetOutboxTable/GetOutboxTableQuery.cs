using System.Data.Common;

namespace Acta;

/// <summary>The outbox install transaction to probe in, or <c>null</c> for a read-only check outside a transaction.</summary>
internal sealed record GetOutboxTableQuery(DbTransaction? Transaction);
