using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// The start rules of a host with <c>AddLedger</c> lines: no line carries the host's own ledger name, and a host that
/// reaches a ledger by its API has a name of its own, since requests then say which ledger they are for.
/// </summary>
internal sealed class LedgerLinesValidator(IReadOnlyDictionary<string, LedgerBuilder> lines) : IValidateOptions<SqlProviderOptions>
{
    public ValidateOptionsResult Validate(string? name, SqlProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.LedgerName is { } own)
        {
            return lines.ContainsKey(own)
                ? ValidateOptionsResult.Fail(
                    $"AddLedger(\"{own}\", ...) carries this host's own ledger name, SqlProviderOptions.LedgerName. A line names another ledger."
                )
                : ValidateOptionsResult.Success;
        }

        return lines.Values.FirstOrDefault(line => line.ApiUrl is not null) is { } reached
            ? ValidateOptionsResult.Fail(
                $"AddLedger(\"{reached.Name}\", ...) reaches a ledger by its API, so this host's own ledger needs a name: set "
                    + "SqlProviderOptions.LedgerName in the options of its Use{Provider} call."
            )
            : ValidateOptionsResult.Success;
    }
}
