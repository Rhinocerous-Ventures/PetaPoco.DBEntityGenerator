# PetaPoco.DBEntityGenerator

> **Rhino fork.** This is Rhino's private fork of [hippasus/PetaPoco.DBEntityGenerator](https://github.com/hippasus/PetaPoco.DBEntityGenerator).
> It is published as the `petapoco-generate` dotnet tool, package `Rhino.PetaPoco.DBEntityGenerator`, on the BringPro GitHub Packages feed
> (not nuget.org). See [Rhino usage](#rhino-usage) below; contributor, release and upstream-sync notes are in [AGENTS.md](AGENTS.md).

[PetaPoco](https://github.com/CollaboratingPlatypus/PetaPoco) has stopped T4 template support since Version 6.
But there are still lots of people loves generating DB entity classes from database.
This is a tool that can help. It is ported from the PetaPoco T4 template.

## How to use

It can be installed via nuget by installing the package [PetaPoco.DBEntityGenerator](https://www.nuget.org/packages/PetaPoco.DBEntityGenerator/).

It supports net11.0 only.

You can run `dotnet ~/.nuget/packages/petapoco.dbentitygenerator/0.1.7/tools/net11.0/PetaPoco.DBEntityGenerator.dll`.

Here are the parameters it supports:

```
--config                  Config file path

-p, --providerName        Database provider name, supported arguments are Npgsql, SqlServer, MySql and Oracle

-c, --connectionString    Connection string to the database

--namespace               (Default: Entities) Namespace of generated classes

--explicitColumns         (Default: true) Explicit columns

--trackModifiedColumns    (Default: true) Track modified columns

--nullable                (Default: false) C# nullable enabled or not

-o, --output              (Default: console) Output, valid options are console, file

--outputFile              (Default: Database.cs) Output file name

--ignoreColumns           (Rhino) Comma-separated columns to leave out because a custom
                          base class declares them; exact, case-insensitive match

--auditReport             (Rhino) Write a read-only audit coverage report instead of
                          entities (Markdown, plus a CSV beside it with -o file); SQL Server only

--auditMigration          (Rhino) Write an idempotent DbUp script that adds missing audit
                          columns to --tables, instead of entities; SQL Server only

--tables                  With --auditMigration: comma-separated tables (table or schema.table)

--roles                   With --auditMigration: roles to add, from
                          Created,Modified,CreatedBy,ModifiedBy,Deleted (default: the first four)

--help                    Display this help screen.

--version                 Display version information.
```

You can either provide a config file or just leave it empty and set all other parameters, but with table customizations feature absent.

You can do table customization(e.g. table ignore, entity name change, columns customization) with a config file. Sample config file can be found in source code [sample_config.json](https://github.com/hippasus/PetaPoco.DBEntityGenerator/blob/master/PetaPoco.DBEntityGenerator/sample_config.json).

## Rhino usage

One-time feed setup (the PAT needs `read:packages`), then install. From 0.1.8 the tool needs the .NET 11 SDK/runtime. With only .NET 10 installed, install fails with "Settings file 'DotnetToolSettings.xml' was not found"; install .NET 11. Rhino builds before 0.1.8.0 were published as `PetaPoco.DBEntityGenerator` (0.1.4.x, .NET 9), the same id as the upstream package on nuget.org; uninstall that one (`dotnet tool uninstall --global PetaPoco.DBEntityGenerator`) before installing this.

```bash
dotnet nuget add source https://nuget.pkg.github.com/BringPro/index.json --name githubfeed --username <github-user> --password <PAT> --store-password-in-clear-text
dotnet tool install --global Rhino.PetaPoco.DBEntityGenerator
```

Generate entities from the consuming API's domain project folder. Pass the connection string from an environment variable and never commit it:

```bash
petapoco-generate -p SqlServer -c "$DB_CONNECTION_STRING" -o file --namespace My.Api.Domain.Data --outputFile ./Domain.cs --trackModifiedColumns true
```

With `--config`, a non-empty `-c` or `-p` on the command line overrides the file's value.

Audit support (SQL Server): an optional `"AuditColumns"` config section writes audit attributes on the generated entities,
`--auditReport` shows coverage before you enable auditing, and `--auditMigration` writes a reviewable script for missing columns.
The generated header names only the provider and database, never the connection string.
Details and examples are in [AGENTS.md](AGENTS.md).
