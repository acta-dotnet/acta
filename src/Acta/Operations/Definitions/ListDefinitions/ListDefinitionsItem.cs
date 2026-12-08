using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// One definition in a page: its identity and status, the types of its input and result, and its priority, retry budget, concurrency
/// limit, and rate limit, each as the override and the value in force. Read the definition itself for the rest.
/// </summary>
public sealed class ListDefinitionsItem
{
    /// <summary>The definition's internal id; the JSON omits it.</summary>
    [JsonIgnore]
    public int DefinitionId { get; init; }

    /// <summary>The definition's namespace.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The definition's name within its namespace.</summary>
    public string JobName { get; init; }

    /// <summary>The definition's status.</summary>
    public DefinitionStatusCode Status { get; init; }

    /// <summary>The full name of the type the handler takes as input, as its code spells it.</summary>
    public string InputTypeName { get; init; }

    /// <summary>The full name of the type the handler returns, as its code spells it; null when it returns nothing.</summary>
    public string? ResultTypeName { get; init; }

    /// <summary>The operator's override of the priority; null when there is none.</summary>
    public JobPriorityCode? PriorityOverride { get; init; }

    /// <summary>The priority in force: the override when there is one, else the declared one.</summary>
    public JobPriorityCode PriorityEffective { get; init; }

    /// <summary>The operator's override of the retry budget; null when there is none.</summary>
    public int? MaxAttemptsOverride { get; init; }

    /// <summary>The retry budget in force: the override when there is one, else the declared one.</summary>
    public int MaxAttemptsEffective { get; init; }

    /// <summary>The operator's override of the concurrency limit; null when there is none.</summary>
    public int? ConcurrencyLimitOverride { get; init; }

    /// <summary>The concurrency limit in force: the override when there is one, else the declared one; null when neither sets one.</summary>
    public int? ConcurrencyLimitEffective { get; init; }

    /// <summary>The operator's override of the rate limit; null when there is none.</summary>
    public string? RateLimitOverride { get; init; }

    /// <summary>The rate limit in force: the override when there is one, else the declared one; null when neither sets one.</summary>
    public string? RateLimitEffective { get; init; }

    /// <summary>The meter the rate limit spends from, shared by every definition that names it; null means the definition's own name.</summary>
    public string? RateName { get; init; }

    /// <summary>The lane the definition's jobs run in, when the code declares one.</summary>
    public string? Lane { get; init; }

    /// <summary>When the row last changed, in UTC.</summary>
    public DateTime ModifiedAtUtc { get; init; }

    /// <summary>The definition's version, which every change to it increments; the overrides update and the retire take it as expectedVersion.</summary>
    public long Version { get; init; }

    public ListDefinitionsItem(
        int DefinitionId,
        string JobNamespace,
        string JobName,
        DefinitionStatusCode Status,
        string InputTypeName,
        string? ResultTypeName,
        JobPriorityCode? PriorityOverride,
        JobPriorityCode PriorityEffective,
        int? MaxAttemptsOverride,
        int MaxAttemptsEffective,
        int? ConcurrencyLimitOverride,
        int? ConcurrencyLimitEffective,
        string? RateLimitOverride,
        string? RateLimitEffective,
        string? RateName,
        string? Lane,
        DateTime ModifiedAtUtc,
        long Version
    )
    {
        this.DefinitionId = DefinitionId;
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.Status = Status;
        this.InputTypeName = InputTypeName;
        this.ResultTypeName = ResultTypeName;
        this.PriorityOverride = PriorityOverride;
        this.PriorityEffective = PriorityEffective;
        this.MaxAttemptsOverride = MaxAttemptsOverride;
        this.MaxAttemptsEffective = MaxAttemptsEffective;
        this.ConcurrencyLimitOverride = ConcurrencyLimitOverride;
        this.ConcurrencyLimitEffective = ConcurrencyLimitEffective;
        this.RateLimitOverride = RateLimitOverride;
        this.RateLimitEffective = RateLimitEffective;
        this.RateName = RateName;
        this.Lane = Lane;
        this.ModifiedAtUtc = ModifiedAtUtc;
        this.Version = Version;
    }
}
