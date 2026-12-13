namespace Acta;

/// <summary>
/// The quarantine listing was asked of a host that registered no outbox relay for the namespace. The rows live in the
/// producer's source database, which only a host that called <c>AddOutboxRelay</c> for the namespace reads;
/// <see cref="ListOutboxSourcesItem.IsLocal"/> says where that is. The HTTP layer answers this as a 409 problem.
/// </summary>
public sealed class OutboxSourceNotLocalException(string message) : ActaException(message);
