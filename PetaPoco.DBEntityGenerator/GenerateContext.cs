namespace PetaPoco.DBEntityGenerator
{
    using System;

    public class GenerateContext
    {
        public Func<string, string> EscapeSqlIdentifier { get; set; } = sqlIdentifier => $"[{sqlIdentifier}]";

        public GenerateCommand Command { get; set; }

        /// <summary>True when the schema reader knows check constraints and column lengths (SQL Server).</summary>
        public bool SupportsRules { get; set; }
    }
}
