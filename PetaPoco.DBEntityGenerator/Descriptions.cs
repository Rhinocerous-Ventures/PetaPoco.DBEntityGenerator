namespace PetaPoco.DBEntityGenerator
{
    using System.Collections.Generic;
    using System.Linq;

    public class Table
    {
        public List<Column> Columns { get; set; }
        public string Name { get; set; }
        public string Schema { get; set; }
        public bool IsView { get; set; }
        public string CleanName { get; set; }
        public string ClassName { get; set; }
        public string SequenceName { get; set; }
        public bool Ignore { get; set; }

        /// <summary>Check constraints the database enforces on this table. Filled by the SQL Server reader, and only when <see cref="SchemaReaders.SchemaReader.ReadCheckConstraints"/> is set.</summary>
        public List<CheckConstraint> CheckConstraints { get; } = new List<CheckConstraint>();

        public Column PK
        {
            get
            {
                return this.Columns.SingleOrDefault(x => x.IsPK);
            }
        }

        public Column GetColumn(string columnName)
        {
            return Columns.Single(x => string.Compare(x.Name, columnName, true) == 0);
        }

        public Column this[string columnName]
        {
            get
            {
                return GetColumn(columnName);
            }
        }
    }

    public class Column
    {
        public string Name { get; set; }
        public string PropertyName { get; set; }
        public string PropertyType { get; set; }

        /// <summary>The SQL type as declared, for example datetime, datetime2(3) or int. Filled by the SQL Server reader only.</summary>
        public string SqlType { get; set; }

        /// <summary>The column's default constraint as the database reports it, for example <c>((0))</c> or <c>(getutcdate())</c>. Filled by the SQL Server reader only.</summary>
        public string DefaultSql { get; set; }

        /// <summary>The database type name without length or precision, for example nvarchar or datetime2. Filled by the SQL Server reader only.</summary>
        public string DataType { get; set; }

        /// <summary>Character or byte length of a (n)char/(n)varchar/binary column; -1 for max. Null for other types and when unknown. SQL Server reader only.</summary>
        public int? MaxLength { get; set; }

        /// <summary>Precision and scale of a decimal/numeric column. SQL Server reader only.</summary>
        public int? NumericPrecision { get; set; }
        public int? NumericScale { get; set; }

        /// <summary>The column's collation, for example <c>SQL_Latin1_General_CP1_CI_AS</c>; null for non-text columns. SQL Server reader only.</summary>
        public string Collation { get; set; }

        public bool IsComputed { get; set; }

        /// <summary>A SQL Server <c>rowversion</c> (<c>timestamp</c>) column: the database sets it on every write and refuses an explicit value.</summary>
        public bool IsRowVersion
        {
            get
            {
                var type = (DataType ?? string.Empty).ToLowerInvariant();
                return type == "timestamp" || type == "rowversion";
            }
        }

        /// <summary>Read with the row, never written: computed and rowversion columns.</summary>
        public bool IsDatabaseGenerated => IsComputed || IsRowVersion;

        public bool IsPK { get; set; }
        public bool IsNullable { get; set; }
        public bool IsAutoIncrement { get; set; }
        public bool Ignore { get; set; }
        public bool ForceToUtc { get; set; }
        public string InsertTemplate { get; set; }
        public string UpdateTemplate { get; set; }
        public string[] CustomAttributes { get; set; }

        /// <summary>The column is a <c>varbinary</c> listed with <c>"Compressed": true</c>: written as a <c>string</c> property with the library's compressed attribute.</summary>
        public bool Compressed { get; set; }

        /// <summary>Why a column listed as compressed was left as it is (not varbinary); written as a <c>// compressed:</c> comment.</summary>
        public string CompressedProblem { get; set; }

        /// <summary>Listed with <c>"Sensitive": true</c>: the property gets the library's sensitive attribute and is optional in TypeScript.</summary>
        public bool Sensitive { get; set; }
    }

    /// <summary>One enabled check constraint, with the definition as SQL Server stores it, for example <c>([Quantity]&gt;(0))</c>.</summary>
    public class CheckConstraint
    {
        public string Name { get; set; }

        /// <summary>The column of a column-level constraint; null for a table-level one.</summary>
        public string ColumnName { get; set; }

        public string Definition { get; set; }
    }

    public class Tables : List<Table>
    {
        public Tables()
        {
        }

        public Table GetTable(string tableName)
        {
            return this.Single(x => string.Compare(x.Name, tableName, true) == 0);
        }

        public Table this[string tableName]
        {
            get
            {
                return GetTable(tableName);
            }
        }

    }
}
