using System.Collections.Generic;

namespace PetaPoco.DBEntityGenerator.Validation
{
    internal enum CompareOp { Eq, Ne, Gt, Ge, Lt, Le }

    internal enum OperandKind { Column, Number, Text, Length }

    /// <summary>One side of a comparison: a column, a literal, or the length of a column (SQL <c>len</c>, which ignores trailing spaces).</summary>
    internal sealed class Operand
    {
        public OperandKind Kind;

        /// <summary>The database column name for <see cref="OperandKind.Column"/> and <see cref="OperandKind.Length"/>.</summary>
        public string Column;

        /// <summary>The number as written (<c>-1</c>, <c>0.5</c>) or the unescaped text of a string literal.</summary>
        public string Literal;

        /// <summary>For <see cref="OperandKind.Length"/>: <c>ltrim</c> was applied, so leading spaces do not count either.</summary>
        public bool TrimLeading;
    }

    /// <summary>
    /// A check constraint the generator understood completely. Every emitter (C# rules, the TypeScript schema) renders this one tree, so the
    /// rules cannot disagree. Semantics are SQL's: a check passes when it is not definitely false, so a row with a NULL in a compared column passes.
    /// </summary>
    internal interface ICheckPredicate
    {
        void CollectColumns(ICollection<string> columns);
    }

    internal sealed class ComparisonPredicate : ICheckPredicate
    {
        public Operand Left;
        public CompareOp Op;
        public Operand Right;

        /// <summary>For a text comparison: the column collation ignores case. Set by the translator.</summary>
        public bool IgnoreCase;

        public void CollectColumns(ICollection<string> columns)
        {
            Add(columns, Left);
            Add(columns, Right);
        }

        private static void Add(ICollection<string> columns, Operand operand)
        {
            if (operand.Column != null && !columns.Contains(operand.Column)) columns.Add(operand.Column);
        }
    }

    internal sealed class JunctionPredicate : ICheckPredicate
    {
        public bool IsAnd;
        public List<ICheckPredicate> Items = new List<ICheckPredicate>();

        public void CollectColumns(ICollection<string> columns)
        {
            foreach (var item in Items) item.CollectColumns(columns);
        }
    }

    internal sealed class NotPredicate : ICheckPredicate
    {
        public ICheckPredicate Inner;

        public void CollectColumns(ICollection<string> columns)
        {
            Inner.CollectColumns(columns);
        }
    }

    /// <summary>What a check translated to, or why it did not. Exactly one of the two is set.</summary>
    internal sealed class CheckTranslation
    {
        public ICheckPredicate Predicate;

        /// <summary>True when the whole definition is <c>[column] IS NOT NULL</c>; <see cref="Predicate"/> is then null.</summary>
        public string RequiredColumn;

        public string NotTranslated;
    }
}
