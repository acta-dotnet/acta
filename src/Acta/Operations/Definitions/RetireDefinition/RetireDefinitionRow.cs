namespace Acta;

/// <summary>The retire's first transaction's one row: the action, the definition's version after it, and its namespace id.</summary>
[DbProjection(ByName = true)]
internal sealed record RetireDefinitionRow(DefinitionOverrideAction Action, long? Version, int? NamespaceId);
