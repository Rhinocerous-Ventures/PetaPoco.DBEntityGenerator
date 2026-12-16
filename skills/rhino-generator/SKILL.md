---
name: rhino-generator
description: Use when generating, regenerating or configuring domain entities from a SQL Server database with petapoco-generate (the Rhino.PetaPoco.DBEntityGenerator dotnet tool): Domain.cs, Domain.Validation.cs, ApplyDefaults, TrackModifiedColumns, and the TypeScript output. Triggers on petapoco-generate, DBEntityGenerator, Domain.cs, schema rules, regenerate entities, new table or column.
---

# petapoco-generate: domain generator playbook

Consuming APIs never hand-write entity classes. They generate them from the database with Rhino's fork of the PetaPoco generator,
the dotnet tool `Rhino.PetaPoco.DBEntityGenerator` (command `petapoco-generate`) on the BringPro GitHub Packages feed.

Authoritative details (release, install, upstream sync, every option) are in that repo's `AGENTS.md`
(`Rhinocerous-Ventures/PetaPoco.DBEntityGenerator`). Read it for options not covered here and do not guess flag names.

## Rules

- **Never edit generated files** (`Domain.cs`, `Domain.Validation.cs`, generated TypeScript). The next run overwrites them.
- Extend entities with `partial` classes in separate files: computed properties, `[Ignore]` members, extra attributes via metadata types.
- Change the **database** through a DbUp migration script (the only way schema changes are made), then regenerate. Do not patch the output to match a wish.
- Commit regenerated files together with the migration that caused them, so the diff shows cause and effect.

## Install and run

```bash
dotnet tool install --global Rhino.PetaPoco.DBEntityGenerator  # or a local tool manifest: dotnet new tool-manifest
petapoco-generate --help                                              # confirm option names for the installed version
petapoco-generate --config ./<app>.domain.json                        # the repo's generator config; without --config the tool uses its CLI defaults
```

From 0.1.8 the tool needs the .NET 11 SDK/runtime. With only .NET 10 installed, install fails with "Settings file 'DotnetToolSettings.xml' was not found"; install .NET 11. Uninstall the old `PetaPoco.DBEntityGenerator` tool first (`dotnet tool uninstall --global PetaPoco.DBEntityGenerator`).

The tool needs the BringPro feed credentials (same `githubfeed` source the library uses). Config lives in the consuming repo
(a JSON file next to the project); look for it before creating a new one.

## Options that matter for Rhino.Lib.Core

| Setting | Effect | Why the library wants it |
|---|---|---|
| `TrackModifiedColumns` | Entities inherit a generated `Record<T>` whose `ModifiedColumns` records assigned properties | PATCH updates only those columns. The library finds the property by name, so any base class works. |
| `--validation` / `"Validation": true` | Writes `Domain.Validation.cs`: one `XxxSchemaRules : CoreSchemaRules<Xxx>` per table from lengths, NOT NULL and translated CHECK constraints | Feeds `AddCoreValidation`. |
| `--defaultsFromConstraints` | Writes `ApplyDefaults()` for columns with a database default (needs `TrackModifiedColumns`) | `CoreDataService` calls it before validating a create, PUT or bulk row. A PATCH never does. |
| `--explicitWiring` / `"ExplicitWiring": true` (Rhino.Lib.Core 11.4.0+) | `Record<T>` implements `ICoreTrackedEntity`, entities with `ApplyDefaults()` implement `ICoreEntityDefaults`, and `Domain.Validation.cs` ends with `AddDomainSchemaRules()` (`"ValidationRegistrationName"` changes `Domain`, one name per database) | The library uses the interfaces instead of finding members by name, and startup registers the rules with `services.AddCoreValidation().AddDomainSchemaRules().Validator<T, TValidator>()` instead of scanning assemblies. List every hand-written validator: an unlisted one is not registered. |
| `--rowVersionConcurrency` / `"RowVersionConcurrency": true` (Rhino.Lib.Core 11.4.0+) | A `rowversion` column gets `[CoreRowVersion]` | Optimistic concurrency: a PUT/PATCH sending a stale version is a 409 and writes nothing; every save returns the new version. Requests without it are not checked. |
| `"Compressed": true` on a column under `Tables` | A `varbinary` column becomes a `string` property with `[CoreCompressed]` (anything else keeps its type and gets a `// compressed:` comment) | The library compresses on write and decompresses on read in SQL Server's `COMPRESS` format, so `CAST(DECOMPRESS(col) AS NVARCHAR(MAX))` still reads it. The column can't be filtered, sorted or merged on. |
| `"Sensitive": true` on a column under `Tables` | The property gets `[CoreSensitive]`, and the TypeScript property is optional | The library never filters, sorts, exports or records it, and its controllers leave it out of responses (password hashes, tokens, secrets). A PUT that leaves it out keeps the stored value. |
| `"TypeScript"` section | Writes `domain.model.ts`, `domain-view.model.ts`, `domain.schema.ts` and a Formly 11 adapter | Same rule model as the backend validation. |

**With `--config`, set options in the JSON** (`"Validation": true`, `"DefaultsFromConstraints": true`, ...). The CLI flags for them
are ignored when a config file is used; only `-c` (connection) and `-p` (provider) can override it. Pass the connection string from an
environment variable, never commit it.

Computed and `rowversion` columns are written as `[ResultColumn(IncludeInAutoSelect.Yes)]`: read with the row, never written (an insert, PUT or bulk merge used to fail on them; a rowversion needed `"Ignore": true` before 0.1.8.4).

To compress a large text column: add a `varbinary(max)` column in a DbUp script, copy with `UPDATE t SET XCompressed = COMPRESS(X)`, list it in the config,
regenerate, then drop the old column in a later script once nothing reads it. A computed `X AS CONVERT(nvarchar(max), DECOMPRESS(XCompressed))` keeps
ad-hoc SQL and reports readable in between.

```json
"Tables": { "v2.ActivityEvents": { "Columns": { "PayloadCompressed": { "Compressed": true } } } }
```

Primary keys that are not identity columns are generated with `AutoIncrement=false`; an empty `Guid` key of that kind gets
`Guid.CreateVersion7()` on insert, so no `Guid.NewGuid()` in controllers.

## Playbook: new table or column

1. Write the migration as a **DbUp** script: a new numbered `.sql` file (e.g. `012_AddProductPrice.sql`) embedded in the app assembly,
   run at startup by `app.MigrateCoreDatabase(o => o.ScriptsFrom(assembly))`. Never alter the schema by hand or with ad-hoc SQL,
   and never edit a script that has already run anywhere: add a new one. Make scripts additive and safe to run once, in order.
2. Run the app (or the migration step) against the local dev database so DbUp applies it, then point the generator at that database.
3. Run `petapoco-generate`. Review the diff: new entity, changed `SchemaRules`, `ApplyDefaults`, TypeScript if enabled.
4. If the table has audit columns, check their names match what `AddCoreAuditing` finds (`Created`/`Modified` aliases or `[AuditColumn]`);
   anything odd is a startup error there, not here.
5. Build. Add a controller (`rhino-backend`) and run the tests.

## Playbook: add audit columns to existing tables

Run `petapoco-generate --config ./<app>.domain.json --auditReport` first (read-only coverage report: ambiguous columns, tables with none). For tables that lack the columns,
`petapoco-generate --config ./<app>.domain.json --auditMigration --tables dbo.X,dbo.Y -o file --outputFile ./Scripts/<version>/001_AuditColumns.sql` writes a reviewable **DbUp** script.
Read its `PRE-FLIGHT` lines, roll it out DEV, UAT, then Production like any DbUp script, and regenerate afterwards.

## Playbook: a rule the generator can't express

- Put it in a hand-written `CoreValidator<T>` using `Schema<XxxSchemaRules>(s => s.Replace/Remove/RemoveTable)` and
  `WhenCreating/WhenUpdating/WhenPatching`. Do not edit `Domain.Validation.cs`.
- A new database default belongs in the database (a default constraint), then regenerate, not in a hook.

## Troubleshooting

- Generated property names or types look wrong: fix the column or the generator config, not the output.
- Validation rejects a value the database accepts: a CHECK constraint was translated too strictly. Check the generated rule, then
  open an issue in the generator repo rather than hand-editing.
- PATCH writes nothing: `TrackModifiedColumns` is off or the body assigned no property.
