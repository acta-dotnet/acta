namespace Acta;

/// <summary>The retire's first transaction's one row: the action, and the definition's version after it.</summary>
[DbProjection(ByName = true)]
internal sealed record RetireDefinitionRow(DefinitionOverrideAction Action, long? Version);
