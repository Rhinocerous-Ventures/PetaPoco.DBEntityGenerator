namespace PetaPoco.DBEntityGenerator.SchemaReaders
{
    using System;
    using System.Collections.Generic;
    using System.Data;
    using System.Data.Common;
    using System.Linq;

    public class SqlServerSchemaReader : SchemaReader
    {
        private const string DefaultSettingColumn = "DefaultSetting";

        public override Tables ReadSchema(DbConnection connection, DbProviderFactory factory)
        {
            var result = new Tables();

            _connection = connection;
            _factory = factory;

            var cmd = _factory.CreateCommand();
            cmd.Connection = connection;
            cmd.CommandText = TABLE_SQL;

            //pull the tables in a reader
            using (cmd)
            {

                using (var rdr = cmd.ExecuteReader())
                {
                    while (rdr.Read())
                    {
                        Table tbl = new Table();
                        tbl.Name = rdr["TABLE_NAME"].ToString();
                        tbl.Schema = rdr["TABLE_SCHEMA"].ToString();
                        tbl.IsView = string.Compare(rdr["TABLE_TYPE"].ToString(), "View", true) == 0;
                        tbl.CleanName = CleanUp(tbl.Name);
                        tbl.ClassName = Inflector.MakeSingular(tbl.CleanName);

                        result.Add(tbl);
                    }
                }
            }

            foreach (var tbl in result)
            {
                tbl.Columns = LoadColumns(tbl);

                // Mark the primary key
                string PrimaryKey = GetPK(tbl.Name, tbl.Schema);
                var pkColumn = tbl.Columns.SingleOrDefault(x => x.Name.ToLower().Trim() == PrimaryKey.ToLower().Trim());
                if (pkColumn != null)
                {
                    pkColumn.IsPK = true;
                }
            }

            if (ReadCheckConstraints)
            {
                LoadCheckConstraints(result);
            }

            return result;
        }

        DbConnection _connection;
        DbProviderFactory _factory;


        List<Column> LoadColumns(Table tbl)
        {

            using (var cmd = _factory.CreateCommand())
            {
                cmd.Connection = _connection;
                cmd.CommandText = COLUMN_SQL;

                var p = cmd.CreateParameter();
                p.ParameterName = "@tableName";
                p.Value = tbl.Name;
                cmd.Parameters.Add(p);

                p = cmd.CreateParameter();
                p.ParameterName = "@schemaName";
                p.Value = tbl.Schema;
                cmd.Parameters.Add(p);

                var result = new List<Column>();
                using (IDataReader rdr = cmd.ExecuteReader())
                {
                    while (rdr.Read())
                    {
                        Column col = new Column();
                        col.Name = rdr["ColumnName"].ToString();
                        col.PropertyName = CleanUp(col.Name);
                        col.PropertyType = GetPropertyType(rdr["DataType"].ToString());
                        col.SqlType = BuildSqlType(rdr["DataType"].ToString(), rdr["MaxLength"], rdr["DatePrecision"], rdr["NumPrecision"], rdr["NumScale"]);
                        col.IsNullable = rdr["IsNullable"].ToString() == "YES";
                        col.DataType = rdr["DataType"].ToString();
                        col.MaxLength = IsNull(rdr["MaxLength"]) ? (int?)null : Convert.ToInt32(rdr["MaxLength"]);
                        col.NumericPrecision = IsNull(rdr["NumPrecision"]) ? (int?)null : Convert.ToInt32(rdr["NumPrecision"]);
                        col.NumericScale = IsNull(rdr["NumScale"]) ? (int?)null : Convert.ToInt32(rdr["NumScale"]);
                        col.Collation = IsNull(rdr["Collation"]) ? null : rdr["Collation"].ToString();
                        col.IsComputed = !IsNull(rdr["IsComputed"]) && Convert.ToInt32(rdr["IsComputed"]) == 1;
                        col.DefaultSql = DBNull.Value.Equals(rdr[DefaultSettingColumn]) ? null : (string)rdr[DefaultSettingColumn];
                        col.IsAutoIncrement = ((int)rdr["IsIdentity"]) == 1 ||
                                (!DBNull.Value.Equals(rdr[DefaultSettingColumn]) && ((string)rdr[DefaultSettingColumn] == "(newsequentialid())" ||
                                (string)rdr[DefaultSettingColumn] == "(newid())"));
                        result.Add(col);
                    }
                }

                return result;
            }
        }

        /// <summary>One query for the whole database; enabled constraints only (a disabled one is not enforced).</summary>
        void LoadCheckConstraints(Tables tables)
        {
            using (var cmd = _factory.CreateCommand())
            {
                cmd.Connection = _connection;
                cmd.CommandText = CHECK_SQL;

                using (var rdr = cmd.ExecuteReader())
                {
                    while (rdr.Read())
                    {
                        var schema = rdr["SchemaName"].ToString();
                        var table = rdr["TableName"].ToString();
                        var tbl = tables.FirstOrDefault(t => string.Equals(t.Schema, schema, StringComparison.OrdinalIgnoreCase) && string.Equals(t.Name, table, StringComparison.OrdinalIgnoreCase));
                        if (tbl == null) continue;

                        tbl.CheckConstraints.Add(new CheckConstraint
                        {
                            Name = rdr["ConstraintName"].ToString(),
                            ColumnName = IsNull(rdr["ColumnName"]) ? null : rdr["ColumnName"].ToString(),
                            Definition = rdr["Definition"].ToString()
                        });
                    }
                }
            }
        }

        string GetPK(string table, string schema)
        {
            string sql = @"SELECT c.name AS ColumnName
                FROM sys.indexes AS i 
                INNER JOIN sys.index_columns AS ic ON i.object_id = ic.object_id AND i.index_id = ic.index_id 
                INNER JOIN sys.objects AS o ON i.object_id = o.object_id 
                INNER JOIN sys.schemas AS s ON o.schema_id = s.schema_id
                LEFT OUTER JOIN sys.columns AS c ON ic.object_id = c.object_id AND c.column_id = ic.column_id
                WHERE (i.is_primary_key = 1) AND (s.name = @schemaName) AND (o.name = @tableName)";

            using (var cmd = _factory.CreateCommand())
            {
                cmd.Connection = _connection;
                cmd.CommandText = sql;

                var p = cmd.CreateParameter();
                p.ParameterName = "@tableName";
                p.Value = table;
                cmd.Parameters.Add(p);

                var pSchema = cmd.CreateParameter();
                pSchema.ParameterName = "@schemaName";
                pSchema.Value = schema;
                cmd.Parameters.Add(pSchema);

                var result = cmd.ExecuteScalar();

                if (result != null)
                    return result.ToString();
            }

            return "";
        }

        /// <summary>
        /// The type as it is declared, with the length or precision it needs: a bare nvarchar in a column definition is nvarchar(1),
        /// so a script that copies this type must keep the size.
        /// </summary>
        internal static string BuildSqlType(string dataType, object maxLength, object datePrecision, object numericPrecision, object numericScale)
        {
            switch (dataType)
            {
                case "char":
                case "varchar":
                case "nchar":
                case "nvarchar":
                case "binary":
                case "varbinary":
                    if (IsNull(maxLength)) return dataType;
                    var length = Convert.ToInt32(maxLength);
                    return length < 0 ? dataType + "(max)" : string.Format("{0}({1})", dataType, length);
                case "decimal":
                case "numeric":
                    return DecimalType(dataType, numericPrecision, numericScale);
                case "datetime2":
                case "datetimeoffset":
                case "time":
                    // datetime reports a precision of 3 but is declared bare, so only these keep one
                    return IsNull(datePrecision) ? dataType : string.Format("{0}({1})", dataType, Convert.ToInt32(datePrecision));
                default:
                    return dataType;
            }
        }

        private static string DecimalType(string dataType, object precision, object scale)
        {
            if (IsNull(precision)) return dataType;

            var digitsAfterPoint = IsNull(scale) ? 0 : Convert.ToInt32(scale);
            return string.Format("{0}({1},{2})", dataType, Convert.ToInt32(precision), digitsAfterPoint);
        }

        static bool IsNull(object value)
        {
            return value == null || DBNull.Value.Equals(value);
        }

        string GetPropertyType(string sqlType)
        {
            string sysType = "string";
            switch (sqlType)
            {
                case "bigint":
                    sysType = "long";
                    break;
                case "smallint":
                    sysType = "short";
                    break;
                case "int":
                    sysType = "int";
                    break;
                case "uniqueidentifier":
                    sysType = "Guid";
                    break;
                case "smalldatetime":
                case "datetime":
                case "datetime2":
                case "date":
                    sysType = "DateTime";
                    break;
                case "time":
                    sysType = "TimeSpan";
                    break;
                case "datetimeoffset":
                    sysType = "DateTimeOffset";
                    break;
                case "float":
                    sysType = "double";
                    break;
                case "real":
                    sysType = "float";
                    break;
                case "numeric":
                case "smallmoney":
                case "decimal":
                case "money":
                    sysType = "decimal";
                    break;
                case "tinyint":
                    sysType = "byte";
                    break;
                case "bit":
                    sysType = "bool";
                    break;
                case "image":
                case "binary":
                case "varbinary":
                case "timestamp":
                    sysType = "byte[]";
                    break;
                case "geography":
                    sysType = "Microsoft.SqlServer.Types.SqlGeography";
                    break;
                case "geometry":
                    sysType = "Microsoft.SqlServer.Types.SqlGeometry";
                    break;
            }

            return sysType;
        }

        const string TABLE_SQL = @"SELECT *
            FROM  INFORMATION_SCHEMA.TABLES
            WHERE TABLE_TYPE='BASE TABLE' OR TABLE_TYPE='VIEW'
            ORDER BY TABLE_SCHEMA,TABLE_TYPE,TABLE_NAME";

        const string CHECK_SQL = @"SELECT s.name AS SchemaName, o.name AS TableName, cc.name AS ConstraintName, c.name AS ColumnName, cc.definition AS Definition
            FROM sys.check_constraints cc
            INNER JOIN sys.objects o ON o.object_id = cc.parent_object_id
            INNER JOIN sys.schemas s ON s.schema_id = o.schema_id
            LEFT OUTER JOIN sys.columns c ON c.object_id = cc.parent_object_id AND c.column_id = cc.parent_column_id AND cc.parent_column_id <> 0
            WHERE cc.is_disabled = 0
            ORDER BY s.name, o.name, cc.name";

        const string COLUMN_SQL = @"SELECT 
            TABLE_CATALOG AS [Database],
            TABLE_SCHEMA AS Owner, 
            TABLE_NAME AS TableName, 
            COLUMN_NAME AS ColumnName, 
            ORDINAL_POSITION AS OrdinalPosition, 
            COLUMN_DEFAULT AS DefaultSetting, 
            IS_NULLABLE AS IsNullable, DATA_TYPE AS DataType, 
            CHARACTER_MAXIMUM_LENGTH AS MaxLength, 
            DATETIME_PRECISION AS DatePrecision,
            NUMERIC_PRECISION AS NumPrecision,
            NUMERIC_SCALE AS NumScale,
            COLLATION_NAME AS Collation,
            COLUMNPROPERTY(object_id(QUOTENAME(TABLE_SCHEMA) + '.' + QUOTENAME(TABLE_NAME)), COLUMN_NAME, 'IsIdentity') AS IsIdentity,
            COLUMNPROPERTY(object_id(QUOTENAME(TABLE_SCHEMA) + '.' + QUOTENAME(TABLE_NAME)), COLUMN_NAME, 'IsComputed') as IsComputed
        FROM  INFORMATION_SCHEMA.COLUMNS
        WHERE TABLE_NAME=@tableName AND TABLE_SCHEMA=@schemaName
        ORDER BY OrdinalPosition ASC";
    }
}
