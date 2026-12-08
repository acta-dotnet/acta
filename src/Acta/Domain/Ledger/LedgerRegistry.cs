namespace Acta;

/// <summary>
/// The ledger this process loaded, and the one home of the name rule. It holds one immutable value: null until it is
/// loaded, then the ledger the database had, or none when it had no row. A load swaps only the value its reader saw
/// before it read, so it never puts an older read over a deploy's ledger.
/// </summary>
internal sealed class LedgerRegistry(SqlProviderOptions options)
{
    private Loaded? _current;

    /// <summary>The configured <see cref="SqlProviderOptions.LedgerName"/> in its stored form, or null when none is.</summary>
    public string? ConfiguredName => options.LedgerName;

    /// <summary>The configured <see cref="SqlProviderOptions.DisplayName"/>, or null when none is.</summary>
    public string? ConfiguredDisplayName => options.DisplayName;

    /// <summary>The configured <see cref="SqlProviderOptions.Description"/>, or null when none is.</summary>
    public string? ConfiguredDescription => options.Description;

    /// <summary>The value last loaded, or null when the registry never was.</summary>
    public Loaded? Current => Volatile.Read(ref _current);

    /// <summary>
    /// Stores <paramref name="ledger"/> when the registry still holds <paramref name="seen"/>, and answers what it holds
    /// after: the new value, or the one another load stored meanwhile.
    /// </summary>
    public Loaded Replace(Loaded? seen, GetLedgerResponse? ledger)
    {
        var next = new Loaded(ledger);
        var held = Interlocked.CompareExchange(ref _current, next, seen);
        return ReferenceEquals(held, seen) ? next : held!;
    }

    /// <summary>Stores the ledger a deploy from this process committed, over whatever a load stored.</summary>
    public void Store(GetLedgerResponse ledger) => Volatile.Write(ref _current, new Loaded(ledger));

    /// <summary>
    /// Refuses a ledger whose name is not the configured one. It passes when no name is configured, when there is no
    /// ledger, and when the ledger has no name.
    /// </summary>
    public void Check(GetLedgerResponse? ledger)
    {
        if (ConfiguredName is not { } configured || ledger?.LedgerName is not { } name || name == configured)
        {
            return;
        }

        throw new InvalidOperationException(
            $"This host is configured for ledger '{configured}', and its database is ledger '{name}'. "
                + "Point the host at its own database, or set SqlProviderOptions.LedgerName to this ledger's name."
        );
    }

    /// <summary>
    /// Whether <paramref name="ledger"/> answers to <paramref name="address"/>: its name. A ledger with no name answers
    /// to no address.
    /// </summary>
    public static bool AnswersTo(GetLedgerResponse? ledger, string address) => ledger?.LedgerName == address;

    /// <summary>A loaded ledger: the database's, or null when it had none.</summary>
    internal sealed class Loaded
    {
        public readonly GetLedgerResponse? Ledger;

        public Loaded(GetLedgerResponse? Ledger)
        {
            this.Ledger = Ledger;
        }
    }
}
