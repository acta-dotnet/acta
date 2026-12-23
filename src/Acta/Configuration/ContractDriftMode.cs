namespace Acta;

/// <summary>
/// What a deploy does when it would change a definition's contract columns (input or result type, payload format)
/// relative to the stored row, remove a durable name the stored definition's handler recorded, or take the at-most-once
/// guard from a step it recorded.
/// </summary>
public enum ContractDriftMode : byte
{
    /// <summary>Uninitialized; rejected by startup validation.</summary>
    Unspecified = 0,

    /// <summary>Apply the change and log a warning. The default.</summary>
    Warn = 1,

    /// <summary>Refuse the deploy, writing nothing, unless it runs with <c>--force</c>.</summary>
    Fail = 2,
}
