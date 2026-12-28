using System.Data.Common;

namespace Acta;

/// <summary>Takes the next number of <paramref name="Name"/>, on <paramref name="Transaction"/> when the caller has one.</summary>
internal sealed record NextSequenceCommand(string Name, DbTransaction? Transaction = null);
