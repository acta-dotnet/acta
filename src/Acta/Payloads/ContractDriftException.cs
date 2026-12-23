namespace Acta;

/// <summary>
/// Thrown by a start under <c>MigrateOnStartup</c> and <see cref="ContractDriftMode.Fail"/> when its deploy would change
/// one or more definitions' contract columns, remove a durable name, or drop a step's at-most-once guard; nothing is
/// written. The deploy verbs report the same drift and exit 1 instead.
/// </summary>
public sealed class ContractDriftException(string message) : ActaException(message) { }
