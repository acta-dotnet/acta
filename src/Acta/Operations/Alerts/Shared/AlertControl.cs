using System.Data.Common;

namespace Acta;

/// <summary>What the acknowledge and resolve verbs share: their routines take the same arguments.</summary>
internal static class AlertControl
{
    /// <summary>Binds the alert ref, then the operator audit, its reason naming the alert by its bare ref, as stored text does.</summary>
    public static void Bind(DbCommand cmd, ISqlDialect dialect, AlertRef alertRef, string? reasonMessage, string? actor)
    {
        cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Alert.AlertRef, alertRef.Value));
        cmd.AddOperatorAudit(dialect, actor, reasonMessage is null ? $"alert {alertRef.Bare}" : $"alert {alertRef.Bare}: {reasonMessage}");
    }
}
