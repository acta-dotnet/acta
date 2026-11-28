using System.Text.Json;

namespace Acta;

internal static partial class CliOutput
{
    /// <summary>
    /// The ledger the deploy that follows the migrations answered, then the migrations one schema took, in apply order
    /// (none means it was already up to date), then what that deploy did in each namespace.
    /// </summary>
    public static void WriteMigrate(
        TextWriter writer,
        string schema,
        IReadOnlyList<string> applied,
        GetLedgerResponse? ledger,
        IReadOnlyList<NamespaceDeployment> deployments,
        bool json
    )
    {
        if (json)
        {
            WriteJson(writer, w =>
            {
                WriteLedger(w, ledger);
                w.WriteString("schema", schema);
                WriteNames(w, "applied", applied);
                WriteDeployments(w, deployments);
            });
            return;
        }

        WriteLedger(writer, ledger);
        if (applied.Count == 0)
        {
            writer.WriteLine($"schema {schema} is up to date");
        }

        foreach (var name in applied)
        {
            writer.WriteLine($"applied {name} to schema {schema}");
        }

        WriteDeployments(writer, deployments);
        if (deployments.Any(d => d.Refused))
        {
            writer.WriteLine("the deploy was refused, so no definition was written; the schema stays applied");
            writer.WriteLine("use --force to deploy it");
        }
    }

    /// <summary>
    /// The ledger the deploy answered, then what it did, or what a dry run would have done, in each namespace the host
    /// runs a worker for.
    /// </summary>
    public static void WriteDeploy(
        TextWriter writer,
        GetLedgerResponse? ledger,
        IReadOnlyList<NamespaceDeployment> deployments,
        bool dryRun,
        bool json
    )
    {
        if (json)
        {
            WriteJson(writer, w =>
            {
                WriteLedger(w, ledger);
                w.WriteBoolean("dryRun", dryRun);
                WriteDeployments(w, deployments);
            });
            return;
        }

        WriteLedger(writer, ledger);
        if (deployments.Count == 0)
        {
            writer.WriteLine("no worker namespace is registered in this host; nothing to deploy");
        }

        WriteDeployments(writer, deployments);
        var refused = deployments.Any(d => d.Refused);
        if (dryRun)
        {
            writer.WriteLine(refused ? "dry run: nothing was written; the deploy would be refused" : "dry run: nothing was written");
        }
        else if (refused)
        {
            writer.WriteLine("the deploy was refused, so nothing was written");
        }
        if (refused)
        {
            writer.WriteLine("use --force to deploy it");
        }
    }

    private static void WriteLedger(TextWriter writer, GetLedgerResponse? ledger)
    {
        if (ledger is not null)
        {
            writer.WriteLine(
                ledger.LedgerName is { } name ? $"ledger {name} ({ledger.LedgerRef})" : $"ledger {ledger.LedgerRef} (no name)"
            );
        }
    }

    private static void WriteDeployments(TextWriter writer, IReadOnlyList<NamespaceDeployment> deployments)
    {
        foreach (var d in deployments)
        {
            if (d.IsOlder)
            {
                writer.WriteLine($"namespace {d.NamespaceName}: deployed at {d.CurrentDeploymentVersion}");
                writer.WriteLine($"  this build ({d.DeploymentVersion}) deployed earlier; nothing changed");
                writer.WriteLine("  use --force to deploy it");
                continue;
            }

            var environment = d.EnvironmentName is { Length: > 0 } name ? $" ({name})" : "";
            writer.WriteLine($"namespace {d.NamespaceName}: {d.DeploymentVersion}{environment}");
            foreach (var job in d.Added)
            {
                writer.WriteLine($"  added    {job}");
            }
            foreach (var job in d.Changed)
            {
                writer.WriteLine($"  changed  {job}");
                WriteDrift(writer, job, d);
            }
            writer.WriteLine($"  {d.Unchanged} {(d.Unchanged == 1 ? "job" : "jobs")} unchanged");
            if (d.Undeclared.Count > 0)
            {
                writer.WriteLine($"  not declared by this build: {string.Join(", ", d.Undeclared)}");
            }
            if (d.Refused)
            {
                writer.WriteLine("  refused: contract drift under ContractDriftMode Fail");
            }
        }
    }

    /// <summary>The payload contract and the durable names the deploy changes in <paramref name="job"/>, and the kinds it could not check.</summary>
    private static void WriteDrift(TextWriter writer, string job, NamespaceDeployment d)
    {
        foreach (var drift in d.PayloadDrifts.Where(p => p.JobName == job))
        {
            writer.WriteLine($"    payload  {ContractDriftPolicy.Changes(drift.Stored, drift.Incoming)}");
        }

        if (d.NameDrifts.FirstOrDefault(n => n.JobName == job) is not { } names)
        {
            return;
        }

        foreach (var c in names.Changes)
        {
            writer.WriteLine(
                c.Change == DurableNameChange.Guard
                    ? $"    guard    {c.Kind} {c.Name}: {c.StoredGuard} -> {c.BuildGuard}"
                    : $"    {c.Change, -8} {c.Kind} {c.Name}"
            );
        }
        foreach (var kind in names.Unknown)
        {
            writer.WriteLine($"    unknown  {kind}: not every name was read, so compatibility is not established");
        }
    }

    private static void WriteDeployments(Utf8JsonWriter w, IReadOnlyList<NamespaceDeployment> deployments)
    {
        w.WriteBoolean("refused", deployments.Any(d => d.Refused));
        w.WriteStartArray("namespaces");
        foreach (var d in deployments)
        {
            w.WriteStartObject();
            w.WriteString("namespace", d.NamespaceName);
            w.WriteString("deploymentVersion", d.DeploymentVersion);
            WriteJsonStringOrNull(w, "environment", d.EnvironmentName);
            WriteJsonStringOrNull(w, "currentDeploymentVersion", d.CurrentDeploymentVersion);
            w.WriteBoolean("older", d.IsOlder);
            WriteNames(w, "added", d.Added);
            WriteNames(w, "changed", d.Changed);
            w.WriteNumber("unchanged", d.Unchanged);
            WriteNames(w, "undeclared", d.Undeclared);
            w.WriteBoolean("refused", d.Refused);
            w.WriteStartArray("payloadChanges");
            foreach (var drift in d.PayloadDrifts)
            {
                w.WriteStartObject();
                w.WriteString("job", drift.JobName);
                w.WriteString("change", ContractDriftPolicy.Changes(drift.Stored, drift.Incoming));
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("nameChanges");
            foreach (var drift in d.NameDrifts)
            {
                foreach (var c in drift.Changes)
                {
                    w.WriteStartObject();
                    w.WriteString("job", drift.JobName);
                    w.WriteString("kind", c.Kind);
                    w.WriteString("name", c.Name);
                    w.WriteString("change", c.Change);
                    if (c.Change == DurableNameChange.Guard)
                    {
                        w.WriteString("storedGuard", c.StoredGuard);
                        w.WriteString("buildGuard", c.BuildGuard);
                    }
                    w.WriteEndObject();
                }
            }
            w.WriteEndArray();
            w.WriteStartArray("unknown");
            foreach (var drift in d.NameDrifts.Where(n => n.Unknown.Count > 0))
            {
                w.WriteStartObject();
                w.WriteString("job", drift.JobName);
                WriteNames(w, "kinds", drift.Unknown);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static void WriteLedger(Utf8JsonWriter w, GetLedgerResponse? ledger)
    {
        if (ledger is null)
        {
            w.WriteNull("ledger");
            return;
        }

        w.WriteStartObject("ledger");
        w.WriteString("ledgerRef", ledger.LedgerRef.ToString());
        WriteJsonStringOrNull(w, "ledgerName", ledger.LedgerName);
        WriteNames(w, "ledgerAliases", ledger.LedgerAliases);
        WriteJsonStringOrNull(w, "displayName", ledger.DisplayName);
        WriteJsonStringOrNull(w, "description", ledger.Description);
        w.WriteString("createdAtUtc", ledger.CreatedAtUtc);
        w.WriteEndObject();
    }

    private static void WriteNames(Utf8JsonWriter w, string name, IReadOnlyList<string> values)
    {
        w.WriteStartArray(name);
        foreach (var value in values)
        {
            w.WriteStringValue(value);
        }
        w.WriteEndArray();
    }
}
