namespace Acta;

/// <summary>
/// What a deploy does when it would change a definition's contract columns (input or result type, payload format)
/// relative to the stored row, or remove a durable name the stored definition's handler recorded.
/// </summary>
public enum ContractDriftMode : byte
{
    /// <summary>Apply the change and log a warning. The default.</summary>
    Warn = 1,

    /// <summary>Refuse the deploy, writing nothing, unless it runs with <c>--force</c>.</summary>
    Fail = 2,
}
