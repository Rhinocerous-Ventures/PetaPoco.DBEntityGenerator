namespace PetaPoco.DBEntityGenerator.SchemaReaders
{
    using System.Data.Common;

    public abstract class SchemaReader
    {
        public abstract Tables ReadSchema(DbConnection connection, DbProviderFactory factory);

        public IOutput Outer { get; set; }

        /// <summary>Also read the table's check constraints (SQL Server only; other readers ignore it). Off by default so a plain run asks the database for nothing new.</summary>
        public bool ReadCheckConstraints { get; set; }

        public void WriteLine(string o)
        {
            Outer.WriteLine(o);
        }

        protected string CleanUp(string text)
        {
            return Helpers.CleanUp(text);
        }
    }
}
