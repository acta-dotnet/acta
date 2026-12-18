using Acta.Emit.Features.Docs;
using Acta.Emit.Features.Migrations;
using Acta.Emit.Features.Site;
using Acta.Emit.Features.Verify;

namespace Acta.Emit;

internal static class CommandRouter
{
    internal static int Run(string[] args) =>
        args switch
        {
            [] or ["--help"] or ["-h"] => Usage.Print(),
            ["docs"] => DocsCommand.Run(),
            ["check"] => CheckCommand.Run(),
            ["site"] => SiteCommand.Run(),
            ["schema", "reset"] => SchemaResetCommand.Run(force: false),
            ["schema", "reset", "--force"] => SchemaResetCommand.Run(force: true),
            ["schema", "add"] => SchemaAddCommand.Run(name: null),
            ["schema", "add", "--name", var n] => SchemaAddCommand.Run(n),
            ["schema", "add", "--name", var n, "--force"] => SchemaAddCommand.Run(n, force: true),
            _ => Usage.Unknown(args),
        };
}

internal static class Usage
{
    internal static int Print()
    {
        Console.WriteLine(
            """
            Acta.Emit: emits repo artifacts from the IEntity source of truth and the how-to programs.

            Usage:
              dotnet run --project tools/Acta.Emit -- docs
              dotnet run --project tools/Acta.Emit -- check
              dotnet run --project tools/Acta.Emit -- site
              dotnet run --project tools/Acta.Emit -- schema reset --force
              dotnet run --project tools/Acta.Emit -- schema add --name add_tenant

            Subcommands:
              docs                         Emit docs/reference/data-model.md, code-families.md, and schema-{pg,mssql,sqlite}.sql,
                                           and from the programs under learn/ the how-tos under site/learn and site/learn.html,
                                           which git does not hold, and docs/reference/how-tos.md
              check                        Verify docs are current, the how-tos emit AND the snapshot equals the live model
              site                         Emit the how-tos and pack the site folder into artifacts/site.zip, the upload
                                           a deployment of the site takes
              schema reset [--force]       Delete all migrations + the snapshot (deletes only; --force required)
              schema add [--name <n> [--force]]
                                           Emit M{yyyyMMddHHmmss}_{n}.sql (UTC now) for every provider; save the snapshot
                                           (--name is snake_case, required once a baseline exists and refused before it,
                                           refused when a migration already carries it unless --force replaces that one;
                                           the baseline is "init")

            To redo a migration that has not shipped: git checkout the snapshot, then schema add --name <its name> --force.
            """
        );
        return 0;
    }

    internal static int Unknown(string[] args)
    {
        Console.Error.WriteLine($"Unrecognized arguments: {string.Join(' ', args)}");
        Console.Error.WriteLine("Run with --help for usage.");
        return 2;
    }
}
