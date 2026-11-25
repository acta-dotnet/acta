namespace Acta;

/// <summary>
/// Thrown by a deploy under <see cref="ContractDriftMode.Fail"/> when it would change one or
/// more definitions' contract columns.
/// </summary>
public sealed class ContractDriftException(string message) : ActaException(message) { }
