# AGENTS.md

Guidance for AI coding agents (Claude Code, Codex, Copilot, Cursor, etc.) and humans working in this repository.
`CLAUDE.md` imports this file, so this is the single source of truth - edit here, not there.

## Overview

Rhino's private fork of [hippasus/PetaPoco.DBEntityGenerator](https://github.com/hippasus/PetaPoco.DBEntityGenerator),
a console app that reads a database schema and writes PetaPoco entity classes. The generated classes are the
domain models consumed by `Rhino.Lib.Core` (`Rhinocerous-Ventures/Rhino.Lib.Core`).

Work happens on `master`; a push to `master` that bumps `RhinoToolVersion` publishes the tool. The tool targets .NET 11 only (from 0.1.8.0): running it needs the .NET 11 runtime.

The code is kept in step with a sibling fork of the same generator (same features, same options); only names, feeds and the publish workflow differ. The audit attributes and validation rules it writes default to the `Rhino.Lib.Core` namespaces.

### Rhino customizations (keep these when merging upstream)

| Where | What |
|---|---|
| `Generator.cs` `WriteRecoredClass` | With `--trackModifiedColumns`, entities inherit the generated `Record<T>` (as upstream does; the generator has no dependency on Rhino.Lib.Core). Two Rhino changes: `MarkColumnModified` calls `OnLoaded()` when `ModifiedColumns` is still null, because PetaPoco only calls `OnLoaded` for rows it reads and a PATCH body deserialized by ASP.NET would otherwise track nothing; and `ModifiedColumns` gets `[System.Text.Json.Serialization.JsonIgnore]` (fully qualified, so no extra `using`), so it stays out of API responses. |
| `--ignoreColumns` (`ProgramOptions`, `GenerateCommand`, `Program`, `Generator`, `Helpers.IsIgnoredColumn`) | Comma-separated columns to leave out because a custom base class declares them. Matched exactly and case-insensitively; empty by default. |
| `Generator.cs` `Generate`, `Helpers.DescribeDatabase` | The header names only the provider and database. Upstream writes the connection string with only `password=` masked, which leaked `PWD=` passwords, server names and user ids into committed files. Keep this when merging upstream. |
| `AuditColumns.cs`, `GenerateCommand.AuditColumns`, `Generator.WriteTable` | Optional `"AuditColumns"` config section: writes `[AuditColumn(AuditRole.X)]` on the property that fills each audit role (Created, Modified, CreatedBy, ModifiedBy, Deleted), `[NoAudit]` / `[HardDelete]` on tables opted out, and `// audit:` warning comments for ambiguous or wrongly typed columns. Attributes are written as text (fully qualified, namespace from `AuditColumns.Namespace`), so the generator has no library dependency. Absent section: nothing is written. Keep the alias lists and type rules in step with `Rhino.Lib.Core/Auditing`. |
| `AuditMigration.cs`, `ProgramOptions` (`--auditMigration`, `--tables`, `--roles`), `Column.SqlType` | `petapoco-generate --auditMigration --tables dbo.A,dbo.B [--roles ...]` writes an idempotent DbUp script instead of entities: `IF COL_LENGTH(...) IS NULL ALTER TABLE ... ADD ... NULL` for each missing audit column, using the name and SQL type (with its length or precision: `nvarchar(100)`, `decimal(18,2)`, `datetime2(3)`) most tables in the database already use, headed by a pre-flight report (triggers, CDC/replication/temporal, schema-bound views, `INSERT` without a column list and `SELECT *` in modules that mention the table). Add only; SQL Server only. |
| `AuditReport.cs`, `ProgramOptions` (`--auditReport`) | `petapoco-generate --auditReport` writes a read-only coverage report instead of entities: per table (views excluded) which column fills each audit role with its SQL type and nullability, tables with ambiguous or wrongly typed columns (where the library would stop at startup), tables with no audit columns, columns that differ from the most common type, and unique indexes on soft-delete tables that are not filtered on the marker. Markdown plus a CSV beside it. SQL Server only. |
| `ColumnDefaults.cs`, `GenerateCommand.DefaultsFromConstraints` (`--defaultsFromConstraints`), `Column.DefaultSql`, `Generator.WriteApplyDefaults` / `WriteRecoredClass` | Opt-in (off by default, needs `--trackModifiedColumns`, SQL Server only): writes `public void ApplyDefaults()` on entities whose columns have default constraints the generator can reproduce exactly, so `Rhino.Lib.Core` fills the columns a caller never assigned before it saves (create, PUT, bulk; never PATCH). Translated: numeric and bit constants, string constants, `getutcdate()` / `sysutcdatetime()` / `sysdatetimeoffset()` (as `DateTime.UtcNow` / `DateTimeOffset.UtcNow`). Anything else (`getdate()`, `newid()`, expressions, functions, sequences) is skipped with a `// default not applied:` comment. Never defaulted: primary keys, database-generated columns, ignored columns, and the audit-role columns (the library stamps those; found with the default `AuditColumns` aliases even when the section is absent). `Record<T>` gains `IsLoadedFromDatabase()` (set by PetaPoco's `OnLoaded`, so a row read from the database is never touched) and `IsColumnAssigned()`; `MarkColumnModified` then only starts tracking. The library finds the method by name. |
| `Validation/` (`CheckTranslator`, `RulePlanner`, `CSharpRulesWriter`), `SqlServerSchemaReader` (`CHECK_SQL`, `Column.MaxLength`/`DataType`/`Collation`/...), `GenerateCommand.Validation*` (`--validation`) | Opt-in second file, `Domain.Validation.cs`: one `XxxSchemaRules : CoreSchemaRules<Xxx>` per table that has rules, for `Rhino.Lib.Core` 10.6.0+. SQL Server only. See "Validation rules and TypeScript" below. |
| `TypeScript/` (`TypeScriptModelWriter`, `TypeScriptSchemaWriter`), `Templates/domain.formly.ts`, `GenerateCommand.TypeScript` | Opt-in `"TypeScript"` config section: `domain.model.ts` (tables), `domain-view.model.ts` (views), `domain.schema.ts` and `domain.formly.ts` (Formly 11 adapter), from the same schema read and the same rule model as the C# rules. |
| `Generator.ApplyCompressed` / `WriteColumn`, `GenerateColumnCommand.Compressed`, `GenerateCommand.CompressedAttribute`, `Column.Compressed` | A column listed with `"Compressed": true` under `Tables` is written as a `string` property with `[Rhino.Lib.Core.Compression.CoreCompressed]` (fully qualified; `"CompressedAttribute"` names another, e.g. the sibling library's), and `Rhino.Lib.Core` 11.1.0+ compresses it as SQL Server's `COMPRESS` does (GZip over UTF-16). Only `varbinary` (or, without the SQL type, a `byte[]` property): `binary(n)` pads the bytes, a computed column is never written; those keep their type and get a `// compressed:` comment. The string type also keeps the byte length out of the validation rules and makes the TypeScript property a `string`. |
| `GenerateColumnCommand.Sensitive`, `GenerateCommand.SensitiveAttribute`, `Column.Sensitive`, `TypeScriptModelWriter` | A column listed with `"Sensitive": true` gets `[Rhino.Lib.Core.Security.CoreSensitive]` (`"SensitiveAttribute"` names another, e.g. the sibling library's): Rhino.Lib.Core never filters, sorts, exports or records it, and from 11.1.0 its controllers leave it out of responses. The TypeScript model makes the property optional (`passwordHash?: string`), since a model read from the API may not carry it. |
| `GenerateCommand.ExplicitWiring` (`--explicitWiring`), `ValidationRegistrationName`, `Generator.WriteRecoredClass` / `WriteTable`, `CSharpRulesWriter.WriteRegistration` | Opt-in, needs `Rhino.Lib.Core` 11.4.0: `Record<T>` implements `ICoreTrackedEntity`, an entity that writes `ApplyDefaults()` implements `ICoreEntityDefaults` (not one whose defaults were all skipped), and `Domain.Validation.cs` ends with `{Name}SchemaRulesRegistration.Add{Name}SchemaRules(this CoreValidationBuilder)`, one `SchemaRules<T, TRules>()` per rules class (`Name` defaults to `Domain`; give each database its own). The interface names are written as text from `GenerateCommand.CoreDomainNamespace`, so the generator keeps no library reference. Off: the output is byte-for-byte what it was. |
| `Generator.WriteColumn`, `Column.IsDatabaseGenerated` (computed and rowversion columns) | A computed column, and a SQL Server `rowversion`/`timestamp` column (`Column.IsRowVersion`, from the SQL type, so another provider's date `timestamp` is not one), is written as `[ResultColumn(IncludeInAutoSelect.Yes)]` instead of `[Column]`: PetaPoco and the library's bulk merge then never write it (SQL Server refuses that), and it is still selected with the row. `InsertTemplate`/`UpdateTemplate` are not written for it. |
| `GenerateCommand.RowVersionConcurrency` (`--rowVersionConcurrency`), `RowVersionAttribute` | Opt-in, needs `Rhino.Lib.Core` 11.4.0: a rowversion column (already a result column) also gets `[Rhino.Lib.Core.Concurrency.CoreRowVersion]` (`"RowVersionAttribute"` names another, e.g. Rhino's), so the library rejects a PUT or PATCH carrying a stale version with a 409 and hands back the new version after every save. |
| `GeneratedHeader.cs` | Every generated file (C# and TypeScript) starts with the same "GENERATED CODE - DO NOT EDIT BY HAND" header: say where changes belong, never the connection string. |
| `PetaPoco.DBEntityGenerator.csproj` | `Tool=true` packs the app as a `dotnet tool` named `petapoco-generate` (package `Rhino.PetaPoco.DBEntityGenerator`). |
| `.github/workflows/publish-tool.yml` | Publishes that tool to the lawrep and BringPro GitHub Packages feeds. |
| `skills/rhino-generator/SKILL.md` | Agent skill for repositories that consume the tool. It ships in the tool package (`skills/rhino-generator/SKILL.md`, found after a global install under `~/.dotnet/tools/.store/rhino.petapoco.dbentitygenerator/<version>/rhino.petapoco.dbentitygenerator/<version>/skills/`, or with a local tool manifest under `~/.nuget/packages/rhino.petapoco.dbentitygenerator/<version>/skills/`); keep it in step with option changes. |

### Audit attributes

Add an `"AuditColumns"` section to the config file (it has no command-line form) to make the audit mapping explicit in the
generated file. Everything is optional; `{}` uses the defaults:

```json
"AuditColumns": {
  "Namespace": "Rhino.Lib.Core.Auditing",
  "SoftDelete": ["Deleted", "DeletedAt", "DeletedDate", "IsDeleted"],
  "Tables": {
    "dbo.Media":  { "SoftDelete": false },
    "dbo.Report": { "Modified": "Updated" },
    "dbo.Temp":   { "Audit": false }
  }
}
```

Role aliases default to the library's (`Created`, `Modified`, `CreatedBy`, `ModifiedBy`, `Deleted` and their usual variants) and can be
replaced per role with `"Created": [...]` and so on. A table with two candidates for a role gets a `// audit:` comment and no attribute
for that role; name the right column under `Tables`. Views get `[NoAudit]`, since a view can't be written to and its columns could look like audit columns the library rejects at startup.
If a table is listed under both `"Report"` and `"dbo.Report"`, the schema-qualified entry wins.

### Audit coverage report

Run it first, before enabling auditing or writing migrations. It changes nothing:

```bash
petapoco-generate --config ./bringpro.domain.json --auditReport -o file --outputFile ./audit-report.md
```

With `-o file` it writes `audit-report.md` and `audit-report.csv` (the `--outputFile` name with `.md` and `.csv` extensions); on the console
only the Markdown is shown. It uses the same `AuditColumns` aliases, per-table overrides and type rules as the attributes and the
migration, so what it reports is what the library will do. A table listed under **Problems** makes the library throw: for Created and Modified whenever
auditing starts, for CreatedBy and ModifiedBy only when a user provider is configured, and for the soft-delete marker only when soft delete is enabled.
Fix it with an `AuditColumns.Tables` entry or `"Audit": false`. A table is `full` when it has all four stamp roles; the marker is a separate choice.
The config's table and column `Ignore` entries are applied, and disabled indexes are left out. The unique-index section lists indexes on soft-delete tables
that a deleted row keeps occupying (they need `WHERE <marker> IS NULL` for a re-created record to succeed; an index that has the marker as a key
column is not listed, because a deleted row's key differs). "Hard-deletes today" is not
here: it needs the API's source, which the generator doesn't see.

To try it against a local database: start `mcr.microsoft.com/mssql/server`, restore or create the schema, and pass the connection string
through an environment variable (`-c "$DB_CONNECTION_STRING"`); never commit it.

### Audit migration script

For tables that should be audited but lack the columns, write a reviewable DbUp script (needs a connection; SQL Server only):

```bash
petapoco-generate --config ./bringpro.domain.json --auditMigration --tables dbo.Widget,dbo.Invoice --roles Created,Modified,CreatedBy,ModifiedBy -o file --outputFile ./Scripts/v.26.11.20/001_AuditColumns_XX.sql
```

Roles default to Created, Modified, CreatedBy and ModifiedBy; add `Deleted` for tables that should soft-delete. Only a type the library accepts for the role can be the dominant one (so `IsDeleted bit NOT NULL` is never copied for `Deleted`; the script falls back to `datetime2(3)`). New columns are nullable with no
backfill, so existing rows and other writers stay valid, and a table that already has a role (under any of its aliases) is skipped. Read the
`PRE-FLIGHT` lines at the top before applying: other applications that touch the table can't be detected. Roll out DEV, then UAT, then Production
like any other DbUp script, and regenerate the domain models afterwards so the new columns appear (with `AuditColumns` they get their attributes).
The script is built in memory and written only on success, and any requested table that is not found, ambiguous or a view fails the run (exit code 1, nothing written), so a partial script never lands where DbUp will pick it up.

## Validation rules and TypeScript

One rule model feeds every emitter, so the API and the front end validate the same thing. `SqlServerSchemaReader` reads lengths, nullability,
collations and enabled check constraints (`ReadCheckConstraints`, only when `--validation` or the TypeScript schema is on, so a plain run asks the
database for nothing new). `CheckTranslator` parses a constraint's stored definition into a `CheckPredicate`; `RulePlanner` builds a `TableRulePlan` per table;
`CSharpRulesWriter` and `TypeScriptSchemaWriter` render that plan. Nothing is derived twice.

Rules to keep:
- **Translate all of a constraint or none of it.** A half-translated rule could reject a value the database accepts. What is not understood (`LIKE`, UDFs,
  `isnull`, date literals, ordering of text, `IS NULL` inside a larger expression, accent-insensitive collations) is listed as a comment (C#) / `serverOnly`
  (TypeScript) and stays enforced by the database, which the library maps to a 400.
- **Exact literals only.** A number the C# rule and a JavaScript number cannot both hold exactly (above 2^53 - 1, or a fraction with more than 15 significant digits) is not translated; the database keeps enforcing it.
- **SQL semantics.** A check passes unless it is definitely false, so a NULL in a compared column passes. Text compares follow the column collation
  (`_CI_` ignores case, `_CS_`/`_BIN` do not) and ignore trailing spaces.
- **No rules for columns nobody fills in**: identity, computed, rowversion and the audit columns (auditing stamps them after validation).
  `MaximumLength` is plain, so a value that only differs by trailing spaces is rejected where SQL Server would trim it.
- Decimal precision/scale is written to the TypeScript schema but is not a C# rule yet (an overflow is a 400 from the database).
- The generator keeps no dependency on the library: C# attributes and rules are written as text.

C# rules: `petapoco-generate ... --validation` (or `"Validation": true` in the config) writes `Domain.Validation.cs` beside the domain file
(`--validationOutputFile`, `--validationNamespace`; `"ValidationOutputFile"`, `"ValidationNamespace"`). Without a file output it follows the domain text.

TypeScript: a `"TypeScript"` section in the config (no command-line form) turns it on. Paths are relative to the working directory, like `--outputFile`.

```json
"TypeScript": {
  "OutputDir": "../MyApp/src/app/shared/models/domain",
  "ModelFile": "domain.model.ts",
  "ViewFile": "domain-view.model.ts",
  "SchemaFile": "domain.schema.ts",
  "FormlyFile": "domain.formly.ts",
  "Schema": true,
  "Formly": true,
  "PropertyCase": "Json"
}
```

- Models keep the shape the front ends already have: `export interface Record<T>`, `interface X extends Record<X>` (without `TrackModifiedColumns`, no `extends`),
  properties in the C# class's order, `T | null` exactly where the C# property is nullable (so it follows `Nullable`). Views go to their own file, which imports `Record`.
  `PropertyCase: "Json"` (default) follows System.Text.Json's camelCase (`CITY` becomes `city`), which is what the API sends; `"FirstLetter"` keeps the names older
  domain files had (`cITY`), which only match the JSON for names with a single leading capital.
- `domain.schema.ts` is data (`as const`): per table the columns (`type`, `nullable`, `hasDefault`, `readOnly`, `maxLength`, `precision`/`scale`, date range, `checks`),
  `tableChecks`, `serverOnly`. Tables only; a view cannot be written.
- `domain.formly.ts` is a static adapter (embedded from `Templates/domain.formly.ts`, the one place to fix it) for **Formly 11** (`@ngx-formly/core` 11, Angular 22):
  `fieldsFor('Order', { overrides, include, exclude, includeReadOnly })`, `coreFormlyConfig` (messages, for `provideFormlyCore`) and `applyServerErrors(form, response.validationErrors)`.
  Per-field tweaks go in `overrides` in the app, never in a generated file. Change the template and regenerate to update every app.
- SQL Server only for the schema and Formly files; other providers get the models and a warning.

## Commands

```bash
# Build (the tool targets net11.0 only)
dotnet build PetaPoco.DBEntityGenerator.sln

# Run from source
dotnet run --project PetaPoco.DBEntityGenerator -- --help

# Pack the Rhino dotnet tool
dotnet pack PetaPoco.DBEntityGenerator/PetaPoco.DBEntityGenerator.csproj -c Release -p:Tool=true -o ./artifacts

# Unit tests (no database needed)
dotnet test PetaPoco.DBEntityGenerator.Tests

# Integration tests: the reader, the translator and a whole run against a real SQL Server 2025 (Docker required; local only, not in CI)
dotnet test PetaPoco.DBEntityGenerator.Tests.Integration
```

Before pushing, run the tests, build the solution and run `--help` from the packed tool (see "Verify a package locally").
The publish workflow runs the tests before packing.

The integration tests start one container through Testcontainers (the image is `linux/amd64`, so it is emulated on Apple Silicon; the first run is the slow one)
and reuse it afterwards. The SA password is random and kept in the local app-data folder (`Rhino.PetaPoco.DBEntityGenerator.Tests/sql-password.txt`), never in the repo;
`RHINO_TESTS_FRESH_DB=1` gives a throwaway container. `Schema.sql` holds the tables (every constraint shape the translator handles, plus the ones it must refuse).
The central test inserts many values and checks that the database accepts a row exactly when the translated rule does not say "definitely false": run it
after any change to `CheckTranslator`. Add a constraint shape to `Schema.sql` and to that test's sample list when the translator learns one.

## Releasing the tool to the private feed

The tool is published as **`Rhino.PetaPoco.DBEntityGenerator`** to `https://nuget.pkg.github.com/BringPro/index.json`.
The package id is deliberately different from upstream's `PetaPoco.DBEntityGenerator` on nuget.org, so a machine
with both feeds configured can never restore the wrong one.

### Automatic (preferred)

1. Bump `<RhinoToolVersion>` in `PetaPoco.DBEntityGenerator/PetaPoco.DBEntityGenerator.csproj`.
   Use upstream's version plus a fourth Rhino component, e.g. `0.1.8.1`, `0.1.8.2` (0.1.8.0 is the first build kept in step with the sibling fork).
2. Push to `master` (or merge a pull request into it). That publishes; you can also run the **Build and Publish NuGet Tool** workflow manually from the Actions tab.

`.github/workflows/publish-tool.yml` mirrors `Rhino.Lib.Core`'s `nuget.yml`: it reads `RhinoToolVersion`, packs with
`-p:Tool=true`, pushes the `.nupkg` to the lawrep and BringPro GitHub Packages feeds, and creates a GitHub release tagged with the version (with the
`.nupkg` attached). A push without a version bump fails early, before the build ("already published"); `--skip-duplicate` on the push
and the release step skipping existing tags are only safety nets. Restore reads nuget.org only (`nuget.config` clears other sources and maps every
package to it), and the run stops on a package with a known vulnerability (`dotnet list package --vulnerable --include-transitive`). Actions are pinned by
commit SHA (the tag in a trailing comment; update both together) and the workflow's own token is read-only (`permissions: contents: read`). It authenticates with the repository secret `DEPLOY_TOKEN`, the same
PAT `Rhino.Lib.Core` uses (needs `write:packages` and `contents: write`).
Add the secret under Settings → Secrets and variables → Actions if it is not there yet.

### Manual (from a dev machine)

```bash
dotnet pack PetaPoco.DBEntityGenerator/PetaPoco.DBEntityGenerator.csproj -c Release -p:Tool=true -o ./artifacts
dotnet nuget push ./artifacts/Rhino.PetaPoco.DBEntityGenerator.<version>.nupkg --source https://nuget.pkg.github.com/BringPro/index.json --api-key <PAT with write:packages>
```

### Verify a package locally

```bash
dotnet tool install --tool-path ./.tools Rhino.PetaPoco.DBEntityGenerator --add-source ./artifacts
./.tools/petapoco-generate --help
```

## Installing and running the tool

One-time feed setup (PAT needs `read:packages`):

```bash
dotnet nuget add source https://nuget.pkg.github.com/BringPro/index.json --name githubfeed --username <github-user> --password <PAT> --store-password-in-clear-text
```

Global install / update. From 0.1.8 the tool needs the .NET 11 SDK/runtime. With only .NET 10 installed, install fails with "Settings file 'DotnetToolSettings.xml' was not found"; install .NET 11. Rhino builds before 0.1.8.0 were published as `PetaPoco.DBEntityGenerator` (0.1.4.x, .NET 9), the same id as the upstream package on nuget.org; uninstall that one (`dotnet tool uninstall --global PetaPoco.DBEntityGenerator`) before installing this.

```bash
dotnet tool install --global Rhino.PetaPoco.DBEntityGenerator
dotnet tool update --global Rhino.PetaPoco.DBEntityGenerator
```

Or pin it per API repo, so every developer and CI agent generates with the same version:

```bash
dotnet new tool-manifest
dotnet tool install Rhino.PetaPoco.DBEntityGenerator
dotnet tool run petapoco-generate -- --help
```

With `--config`, a non-empty `-c`/`--connectionString` or `-p`/`--providerName` on the command line overrides the file's value, so the committed
config can leave the connection string out and the real one comes from an environment variable. (The other options only apply without `--config`.)

Database defaults (opt-in): add `--defaultsFromConstraints` (or `"DefaultsFromConstraints": true` in the config file) to write `ApplyDefaults()` for columns with default constraints. A value the caller assigned is always kept, including `false`, `0` and `null`; only an unassigned column gets its default. Requires `Rhino.Lib.Core` 10.9.0 or later to be called; with an older library the method is simply never called.

Validation rules (opt-in): add `--validation` (or `"Validation": true`) to also write `Domain.Validation.cs`; `Rhino.Lib.Core` 10.6.0 or later reads it.

Explicit wiring (opt-in): add `--explicitWiring` (or `"ExplicitWiring": true`) and the library reaches the generated code by type instead of by name or assembly scan
(`Record<T> : ICoreTrackedEntity`, `ICoreEntityDefaults` on entities with `ApplyDefaults()`, and `AddDomainSchemaRules()` at the end of the rules file). Requires
`Rhino.Lib.Core` 11.4.0 or later: the generated files do not compile against an older library. Startup then reads
`services.AddCoreValidation().AddDomainSchemaRules().Validator<Order, OrderValidator>()`.
A `"TypeScript"` config section also writes the front-end files (see "Validation rules and TypeScript").

Typical invocation from the consuming API's domain project folder:

```bash
petapoco-generate -p SqlServer -c "$DB_CONNECTION_STRING" -o file --namespace My.Api.Domain.Data --outputFile ./Domain.cs --trackModifiedColumns true
```

Never commit a real connection string - pass it from an environment variable or user secret.

### Moving an API off the old 0.1.3.x output

APIs generated with the old hand-copied `petapoco.dbentitygenerator/0.1.3.2` package (e.g. CertificationManagementAPI)
keep the same shape when regenerated: entities still inherit `Record<T>`, so code that references `Record<T>` keeps compiling,
and change tracking behaves as before. What changes:

- `modifiedColumns` is no longer serialized in API responses (`[System.Text.Json.Serialization.JsonIgnore]` on `Record<T>.ModifiedColumns`).
  Check that no client reads it. This covers System.Text.Json only; an API that serializes with Newtonsoft.Json still emits it.
- SQL Server `time` columns now map to `TimeSpan` (they were `DateTime`), from the upstream sync, so regenerating changes those property types.
- The old generator wrote the connection string, password included, into the `Domain.cs` header. This one writes only the database name,
  so the first regeneration removes it; rotate any password that was committed that way.
- `ignoreColumns` only applies to CLI runs and is empty by default, so no columns are dropped.

## Syncing with upstream

```bash
git remote add upstream https://github.com/hippasus/PetaPoco.DBEntityGenerator.git   # once
git fetch upstream
git checkout master
git merge upstream/master
```

Conflicts are almost always in `GenerateCommand.cs` and `Program.cs` where upstream adds a new option next to
`IgnoreColumns`: keep both. Then rebuild, pack with `-p:Tool=true`, run `--help`, and bump `RhinoToolVersion`
to the new upstream version plus `.1`.
