namespace Acta;

/// <summary>Brings <paramref name="Name"/> to at least <paramref name="AtLeast"/>, and stores it there when it does not exist.</summary>
internal sealed record EnsureSequenceCommand(string Name, long AtLeast);
