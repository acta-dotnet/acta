using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;

namespace Acta.Tests.Conformance.SqlServer.Testing;

/// <summary>The actual plans SQL Server returns beside a command's own results once its session ran SET STATISTICS XML ON.</summary>
internal static class ShowplanXml
{
    /// <summary>The XML namespace of every element of a plan.</summary>
    public static readonly XNamespace Namespace = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    /// <summary>Runs <paramref name="cmd"/> and answers the plan of each statement it ran, in order.</summary>
    public static async Task<List<XDocument>> ReadPlansAsync(SqlCommand cmd, CancellationToken ct)
    {
        var plans = new List<XDocument>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        do
        {
            var isShowplan = reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.Ordinal);
            while (await reader.ReadAsync(ct))
            {
                if (isShowplan)
                {
                    plans.Add(XDocument.Parse(reader.GetString(0)));
                }
            }
        } while (await reader.NextResultAsync(ct));
        return plans;
    }

    /// <summary>A run-time counter of the operator <paramref name="op"/>, such as ActualRowsRead, summed over its threads.</summary>
    public static int Counter(XElement op, string counter) =>
        op.Elements(Namespace + "RunTimeInformation")
            .Elements(Namespace + "RunTimeCountersPerThread")
            .Sum(t => int.Parse((string?)t.Attribute(counter) ?? "0", CultureInfo.InvariantCulture));
}
