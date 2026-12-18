namespace PetaPoco.DBEntityGenerator
{
    using System;
    using System.Collections.Generic;

    public class GenerateCommand
    {
        public string ProviderName { get; set; }

        public string ConnectionString { get; set; }

        public string SchemaName { get; set; }

        public string ClassPrefix { get; set; }
        public string ClassSuffix { get; set; }

        public bool IncludeViews { get; set; }

        public string[] ExcludePrefix { get; set; }

        public string Namespace { get; set; }
        public string[] UsingNamespaces { get; set; }

        public bool ExplicitColumns { get; set; }
        public bool TrackModifiedColumns { get; set; }
        public bool Nullable { get; set; }
        public string IgnoreColumns { get; set; }

        /// <summary>
        /// Opt-in. Writes <c>ApplyDefaults()</c> on entities whose columns have default constraints the generator understands (constants and UTC time functions), so
        /// Rhino.Lib.Core fills them for the columns a caller never assigned. Needs <see cref="TrackModifiedColumns"/>. SQL Server only.
        /// </summary>
        public bool DefaultsFromConstraints { get; set; }

        /// <summary>
        /// The attribute written on a column listed with <c>"Compressed": true</c>, fully qualified so the generated file needs no extra <c>using</c>.
        /// Defaults to <see cref="DefaultCompressedAttribute"/>; Rhino uses <c>Rhino.Lib.Core.Compression.CoreCompressed</c>.
        /// </summary>
        public string CompressedAttribute { get; set; }

        public const string DefaultCompressedAttribute = "Rhino.Lib.Core.Compression.CoreCompressed";

        /// <summary>
        /// The attribute written on a column listed with <c>"Sensitive": true</c>, fully qualified. Defaults to <see cref="DefaultSensitiveAttribute"/>;
        /// Rhino uses <c>Rhino.Lib.Core.Security.CoreSensitive</c>.
        /// </summary>
        public string SensitiveAttribute { get; set; }

        public const string DefaultSensitiveAttribute = "Rhino.Lib.Core.Security.CoreSensitive";

        /// <summary>
        /// Opt-in, needs Rhino.Lib.Core 11.4.0. A SQL Server <c>rowversion</c> column also gets <see cref="RowVersionAttribute"/>, so the library rejects a PUT or
        /// PATCH that carries a stale version (409) and hands back the new version after every save.
        /// </summary>
        public bool RowVersionConcurrency { get; set; }

        /// <summary>
        /// The attribute written on a rowversion column with <see cref="RowVersionConcurrency"/>, fully qualified. Defaults to <see cref="DefaultRowVersionAttribute"/>;
        /// Rhino uses <c>Rhino.Lib.Core.Concurrency.CoreRowVersion</c>.
        /// </summary>
        public string RowVersionAttribute { get; set; }

        public const string DefaultRowVersionAttribute = "Rhino.Lib.Core.Concurrency.CoreRowVersion";

        /// <summary>Optional. When present, audit attributes are written; see <see cref="AuditColumnsConfig"/>.</summary>
        public AuditColumnsConfig AuditColumns { get; set; }

        /// <summary>
        /// Also write the validation rules (<c>XxxSchemaRules : CoreSchemaRules&lt;Xxx&gt;</c>) for Rhino.Lib.Core, derived from lengths, nullability and check
        /// constraints, into <see cref="ValidationOutputFile"/>. SQL Server only. Off by default; the domain file is the same either way.
        /// </summary>
        public bool Validation { get; set; }

        /// <summary>Where the rules go. Without it they follow the domain file (<c>Domain.cs</c> gives <c>Domain.Validation.cs</c>), or the console output.</summary>
        public string ValidationOutputFile { get; set; }

        /// <summary>Namespace of the rules classes; the domain namespace when empty.</summary>
        public string ValidationNamespace { get; set; }

        /// <summary>
        /// Opt-in, needs Rhino.Lib.Core 11.4.0. Wires the generated code to the library by type instead of by name: <c>Record&lt;T&gt;</c> implements
        /// <c>ICoreTrackedEntity</c>, an entity with <c>ApplyDefaults()</c> implements <c>ICoreEntityDefaults</c>, and the rules file ends with
        /// <c>Add{ValidationRegistrationName}SchemaRules()</c>, an extension of <c>CoreValidationBuilder</c> that registers every rules class.
        /// </summary>
        public bool ExplicitWiring { get; set; }

        /// <summary>With <see cref="ExplicitWiring"/>: the name in <c>Add{Name}SchemaRules()</c> and its class. Defaults to <see cref="DefaultValidationRegistrationName"/>; give each database its own when an API generates several.</summary>
        public string ValidationRegistrationName { get; set; }

        public const string DefaultValidationRegistrationName = "Domain";

        /// <summary>Where the library's entity interfaces live; written as text, fully qualified, so the generator keeps no reference to the library.</summary>
        public const string CoreDomainNamespace = "Rhino.Lib.Core.Models.Domain";

        /// <summary>Optional. When present, the domain is also written as TypeScript; see <see cref="TypeScriptConfig"/>. There is no command-line form.</summary>
        public TypeScriptConfig TypeScript { get; set; }

        public AutoValueDictionary<string, GenerateTableCommand> Tables { get; set; }

        public GenerateCommand()
        {
            Tables = new AutoValueDictionary<string, GenerateTableCommand>(StringComparer.InvariantCultureIgnoreCase);

            ExplicitColumns = true;
            TrackModifiedColumns = true;
        }
    }

    /// <summary>
    /// The <c>"TypeScript"</c> section of the config file. Tables are written to <see cref="ModelFile"/> and views to <see cref="ViewFile"/>, in the shape
    /// the domain files already have (<c>interface X extends Record&lt;X&gt;</c>, camelCase, <c>T | null</c>). <see cref="SchemaFile"/> carries the column
    /// and check-constraint rules as plain data, and <see cref="FormlyFile"/> turns them into Formly fields. All names are relative to <see cref="OutputDir"/>.
    /// </summary>
    public class TypeScriptConfig
    {
        public string OutputDir { get; set; }

        public string ModelFile { get; set; } = "domain.model.ts";

        public string ViewFile { get; set; } = "domain-view.model.ts";

        public string SchemaFile { get; set; } = "domain.schema.ts";

        public string FormlyFile { get; set; } = "domain.formly.ts";

        /// <summary>Write <see cref="SchemaFile"/> (SQL Server only, since it reads lengths and check constraints). On by default.</summary>
        public bool Schema { get; set; } = true;

        /// <summary>Write <see cref="FormlyFile"/>, the Formly adapter for the schema. Needs <see cref="Schema"/>. On by default.</summary>
        public bool Formly { get; set; } = true;

        /// <summary>
        /// <c>Json</c> (default) follows System.Text.Json's camelCase, which is what the API sends (<c>CITY</c> becomes <c>city</c>).
        /// <c>FirstLetter</c> lowercases only the first letter, as older generated domain files were written (<c>CITY</c> becomes <c>cITY</c>), which does not match the JSON for names with several capitals.
        /// </summary>
        public string PropertyCase { get; set; } = "Json";
    }

    public class GenerateTableCommand
    {
        public bool Ignore { get; set; }

        public string ClassName { get; set; }

        public AutoValueDictionary<string, GenerateColumnCommand> Columns { get; set; }

        public GenerateTableCommand()
        {
            Columns = new AutoValueDictionary<string, GenerateColumnCommand>(StringComparer.InvariantCultureIgnoreCase);
        }
    }

    public class GenerateColumnCommand
    {
        public bool Ignore { get; set; }
        public bool ForceToUtc { get; set; }

        public string PropertyName { get; set; }

        public string PropertyType { get; set; }

        public string InsertTemplate { get; set; }

        public string UpdateTemplate { get; set; }

        public string[] CustomAttributes { get; set; }

        /// <summary>
        /// The column is a <c>varbinary</c> holding text compressed the way SQL Server's <c>COMPRESS</c> does it (GZip over UTF-16): the property is written as
        /// <c>string</c> with <see cref="GenerateCommand.CompressedAttribute"/>, and the library compresses and decompresses it. Any other column type is left as it is,
        /// with a <c>// compressed:</c> comment.
        /// </summary>
        public bool Compressed { get; set; }

        /// <summary>
        /// The column holds a secret (a password hash, a token): the property gets <see cref="GenerateCommand.SensitiveAttribute"/>, so Rhino.Lib.Core never
        /// filters, sorts, exports or records it and its controllers leave it out of their responses. The TypeScript property becomes optional.
        /// </summary>
        public bool Sensitive { get; set; }
    }
}
