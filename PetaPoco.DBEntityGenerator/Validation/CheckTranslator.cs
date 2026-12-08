using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PetaPoco.DBEntityGenerator.Validation
{
    /// <summary>
    /// Translates the definition of a SQL Server check constraint into a <see cref="ICheckPredicate"/>. SQL Server stores definitions in a normalized
    /// form (<c>([Qty]&gt;(0))</c>, an IN list as ORs), which is what makes a pattern translator practical.
    /// Supported: comparisons of a column with a number, a string, another column or <c>len(...)</c> of a column (<c>ltrim</c>/<c>rtrim</c> allowed),
    /// combined with AND, OR, NOT and parentheses, and a whole definition that is <c>[c] IS NOT NULL</c>.
    /// All or nothing: a definition that is not understood completely translates to nothing, because a half-translated rule could reject a value the
    /// database accepts. Anything left out is still enforced by the database.
    /// </summary>
    internal static class CheckTranslator
    {
        private static readonly Regex NumberText = new Regex(@"^-?\d+(\.\d+)?$", RegexOptions.Compiled);
        private const string ColumnPrefix = "column [";
        private static readonly string[] Integral = { "int", "long", "short", "byte" };

        /// <param name="definition">The definition as <c>sys.check_constraints.definition</c> returns it.</param>
        /// <param name="resolveColumn">The mapped column with this database name, or null when it is unknown or left out of the generated class.</param>
        public static CheckTranslation Translate(string definition, Func<string, Column> resolveColumn)
        {
            ICheckPredicate parsed;
            string failure;
            if (!Parser.TryParse(definition, out parsed, out failure))
            {
                return new CheckTranslation { NotTranslated = failure };
            }

            var nullTest = parsed as NullTestPredicate;
            if (nullTest != null)
            {
                if (nullTest.Negated && resolveColumn(nullTest.Column) != null)
                {
                    return new CheckTranslation { RequiredColumn = nullTest.Column };
                }

                return new CheckTranslation { NotTranslated = nullTest.Negated ? NotMapped(nullTest.Column) : "IS NULL as a whole constraint is not supported" };
            }

            var reason = Validate(parsed, resolveColumn);
            return reason == null ? new CheckTranslation { Predicate = parsed } : new CheckTranslation { NotTranslated = reason };
        }

        /// <summary>Whether text comparison on this collation ignores case, or null when it is a kind this translator does not reproduce (accent-insensitive, unknown).</summary>
        internal static bool? IgnoresCase(string collation)
        {
            if (string.IsNullOrWhiteSpace(collation)) return null;

            var name = collation.ToUpperInvariant();
            if (name.Contains("_BIN")) return false;
            if (name.Contains("_AI")) return null;
            if (name.Contains("_CS")) return false;
            if (name.Contains("_CI")) return true;
            return null;
        }

        internal static string FamilyOf(string propertyType)
        {
            switch (propertyType)
            {
                case "string": return "text";
                case "int":
                case "long":
                case "short":
                case "byte":
                case "decimal":
                case "double":
                case "float": return "number";
                case "bool": return "bool";
                case "DateTime":
                case "DateTimeOffset":
                case "TimeSpan": return "date";
                case "Guid": return "guid";
                default: return null;
            }
        }

        private static string Validate(ICheckPredicate predicate, Func<string, Column> resolveColumn)
        {
            var junction = predicate as JunctionPredicate;
            if (junction != null)
            {
                foreach (var item in junction.Items)
                {
                    var reason = Validate(item, resolveColumn);
                    if (reason != null) return reason;
                }

                return null;
            }

            var not = predicate as NotPredicate;
            if (not != null) return Validate(not.Inner, resolveColumn);

            if (predicate is NullTestPredicate) return "IS NULL inside a larger expression is not supported";

            return ValidateComparison((ComparisonPredicate)predicate, resolveColumn);
        }

        private sealed class Side
        {
            /// <summary>The column of a plain column operand; null for a literal or a length.</summary>
            public Column Column;

            /// <summary>The operand involves a column (a plain one, or the length of one).</summary>
            public bool HasColumn;

            public string Family;
        }

        private static string ValidateComparison(ComparisonPredicate cmp, Func<string, Column> resolveColumn)
        {
            Side left, right;
            var reason = Describe(cmp.Left, resolveColumn, out left);
            if (reason != null) return reason;
            reason = Describe(cmp.Right, resolveColumn, out right);
            if (reason != null) return reason;

            return left.HasColumn || right.HasColumn ? CheckSides(cmp, left, right) : "a comparison without a column is not supported";
        }

        private static string CheckSides(ComparisonPredicate cmp, Side left, Side right)
        {
            if (left.Family == "bool" && cmp.Right.Kind == OperandKind.Number) return BoolLiteral(cmp, cmp.Right);
            if (right.Family == "bool" && cmp.Left.Kind == OperandKind.Number) return BoolLiteral(cmp, cmp.Left);
            if (left.Family != right.Family) return "comparing a " + left.Family + " with a " + right.Family + " is not supported";

            switch (left.Family)
            {
                case "text":
                    return cmp.Op == CompareOp.Eq || cmp.Op == CompareOp.Ne ? TextCollation(cmp, left.Column, right.Column) : "ordering text depends on the collation";
                case "bool":
                case "guid":
                    return cmp.Op == CompareOp.Eq || cmp.Op == CompareOp.Ne ? null : "only = and <> apply to this type";
                case "date":
                    return left.Column != null && right.Column != null && left.Column.PropertyType == right.Column.PropertyType ? null : "date and time literals are not supported";
                default:
                    return NumberTypes(left.Column, right.Column);
            }
        }

        private static string Describe(Operand operand, Func<string, Column> resolveColumn, out Side side)
        {
            side = new Side();

            switch (operand.Kind)
            {
                case OperandKind.Number:
                    side.Family = NumberText.IsMatch(operand.Literal) ? "number" : null;
                    if (side.Family == null) return "number '" + operand.Literal + "' is not supported";
                    return IsExactInJson(operand.Literal) ? null : "number '" + operand.Literal + "' is too large or too precise to compare exactly in C# and JavaScript";
                case OperandKind.Text:
                    side.Family = "text";
                    return null;
                default:
                    return DescribeColumn(operand, resolveColumn, side);
            }
        }

        private static string DescribeColumn(Operand operand, Func<string, Column> resolveColumn, Side side)
        {
            var column = resolveColumn(operand.Column);
            if (column == null) return NotMapped(operand.Column);

            side.HasColumn = true;
            var family = FamilyOf(column.PropertyType);

            if (operand.Kind == OperandKind.Length)
            {
                side.Family = "number";
                return family == "text" ? null : "len() of a column that is not text is not supported";
            }

            side.Column = column;
            side.Family = family;
            return family == null ? ColumnPrefix + operand.Column + "] has type " + column.PropertyType + ", which this translator does not know" : null;
        }

        // The C# rule and the TypeScript rule must agree with the database, so a literal both can hold exactly (a JavaScript number: up to 2^53 - 1 and 15
        // significant digits when it has a fraction) is translated and anything else stays with the database. This also keeps it inside long and decimal.
        internal static bool IsExactInJson(string literal)
        {
            var unsigned = literal.TrimStart('-');
            var dot = unsigned.IndexOf('.');
            var whole = (dot < 0 ? unsigned : unsigned.Substring(0, dot)).TrimStart('0');
            var fraction = dot < 0 ? string.Empty : unsigned.Substring(dot + 1);

            if (whole.Length > 16 || (whole.Length == 16 && string.CompareOrdinal(whole, "9007199254740991") > 0)) return false;
            return fraction.Length == 0 || whole.Length + fraction.Length <= 15;
        }

        private static string NotMapped(string columnName)
        {
            return ColumnPrefix + columnName + "] is not mapped";
        }

        private static string BoolLiteral(ComparisonPredicate cmp, Operand literal)
        {
            if (cmp.Op != CompareOp.Eq && cmp.Op != CompareOp.Ne) return "only = and <> apply to a bit column";
            return literal.Literal == "0" || literal.Literal == "1" ? null : "a bit column is compared with 0 or 1";
        }

        private static string TextCollation(ComparisonPredicate cmp, Column leftColumn, Column rightColumn)
        {
            bool? left = null, right = null;
            if (leftColumn != null && cmp.Left.Kind == OperandKind.Column) left = IgnoresCase(leftColumn.Collation);
            if (rightColumn != null && cmp.Right.Kind == OperandKind.Column) right = IgnoresCase(rightColumn.Collation);

            var hasLeft = leftColumn != null && cmp.Left.Kind == OperandKind.Column;
            var hasRight = rightColumn != null && cmp.Right.Kind == OperandKind.Column;
            if ((hasLeft && left == null) || (hasRight && right == null)) return "the column collation is unknown or accent-insensitive";
            if (hasLeft && hasRight && left != right) return "the two columns use different collations";

            cmp.IgnoreCase = hasLeft ? left.Value : right.Value;
            return null;
        }

        private static string NumberTypes(Column left, Column right)
        {
            if (left == null || right == null) return null;
            if (left.PropertyType == right.PropertyType) return null;
            if (Integral.Contains(left.PropertyType) && Integral.Contains(right.PropertyType)) return null;
            return "columns of type " + left.PropertyType + " and " + right.PropertyType + " are not compared";
        }

        private sealed class NullTestPredicate : ICheckPredicate
        {
            public string Column;
            public bool Negated;

            public void CollectColumns(ICollection<string> columns)
            {
                if (!columns.Contains(Column)) columns.Add(Column);
            }
        }

        private enum TokenKind { Open, Close, Column, Number, Text, Word, Operator, Minus, Other, End }

        private sealed class Token
        {
            public TokenKind Kind;
            public string Value;
        }

        private sealed class Parser
        {
            private readonly List<Token> _tokens = new List<Token>();
            private int _position;
            private int _furthest = -1;
            private string _furthestMessage = "the definition is not understood";

            public static bool TryParse(string definition, out ICheckPredicate predicate, out string failure)
            {
                predicate = null;
                failure = null;

                var parser = new Parser();
                try
                {
                    parser.Tokenize(definition ?? string.Empty);
                    var result = parser.ParseOr();
                    if (parser.Peek().Kind != TokenKind.End) throw parser.Fail("unexpected '" + parser.Peek().Value + "'");
                    predicate = result;
                    return true;
                }
                catch (CheckParseException ex)
                {
                    failure = parser._furthest >= 0 ? parser._furthestMessage : ex.Message;
                    return false;
                }
            }

            private void Tokenize(string text)
            {
                var i = 0;
                while (i < text.Length)
                {
                    i = char.IsWhiteSpace(text[i]) ? i + 1 : ReadToken(text, i);
                }

                Add(TokenKind.End, "the end of the definition");
            }

            private int ReadToken(string text, int i)
            {
                var c = text[i];
                switch (c)
                {
                    case '(': return Single(TokenKind.Open, c, i);
                    case ')': return Single(TokenKind.Close, c, i);
                    case '-': return Single(TokenKind.Minus, c, i);
                    case '[': return ReadDelimited(text, i, ']', TokenKind.Column);
                    case '\'': return ReadDelimited(text, i, '\'', TokenKind.Text);
                    case '=':
                    case '<':
                    case '>':
                    case '!': return ReadOperator(text, i);
                }

                if ((c == 'N' || c == 'n') && i + 1 < text.Length && text[i + 1] == '\'') return ReadDelimited(text, i + 1, '\'', TokenKind.Text);
                if (char.IsDigit(c)) return ReadNumber(text, i);
                if (char.IsLetter(c)) return ReadWord(text, i);
                return Single(TokenKind.Other, c, i);
            }

            private int Single(TokenKind kind, char c, int i)
            {
                Add(kind, c.ToString());
                return i + 1;
            }

            private void Add(TokenKind kind, string value)
            {
                _tokens.Add(new Token { Kind = kind, Value = value });
            }

            // A doubled closing delimiter is an escaped one: ]] inside [..], '' inside '..'.
            private int ReadDelimited(string text, int start, char close, TokenKind kind)
            {
                var sb = new StringBuilder();
                var i = start + 1;
                while (i < text.Length)
                {
                    if (text[i] == close)
                    {
                        if (i + 1 < text.Length && text[i + 1] == close) { sb.Append(close); i += 2; continue; }
                        Add(kind, sb.ToString());
                        return i + 1;
                    }

                    sb.Append(text[i]);
                    i++;
                }

                throw new CheckParseException("the definition ends inside a quoted name or string");
            }

            private int ReadNumber(string text, int start)
            {
                var i = start;
                while (i < text.Length && char.IsDigit(text[i])) i++;
                if (i + 1 < text.Length && text[i] == '.' && char.IsDigit(text[i + 1]))
                {
                    i++;
                    while (i < text.Length && char.IsDigit(text[i])) i++;
                }

                if (i < text.Length && (char.IsLetter(text[i]) || text[i] == '.')) throw new CheckParseException("the number '" + text.Substring(start, i - start + 1) + "' is not supported");
                Add(TokenKind.Number, text.Substring(start, i - start));
                return i;
            }

            private int ReadWord(string text, int start)
            {
                var i = start;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
                Add(TokenKind.Word, text.Substring(start, i - start).ToUpperInvariant());
                return i;
            }

            private int ReadOperator(string text, int start)
            {
                var two = start + 1 < text.Length ? text.Substring(start, 2) : null;
                if (two == "<=" || two == ">=" || two == "<>" || two == "!=")
                {
                    Add(TokenKind.Operator, two);
                    return start + 2;
                }

                var one = text[start].ToString();
                if (one == "=" || one == "<" || one == ">")
                {
                    Add(TokenKind.Operator, one);
                    return start + 1;
                }

                Add(TokenKind.Other, one);
                return start + 1;
            }

            private Token Peek()
            {
                return _tokens[_position];
            }

            private Token Next()
            {
                return _tokens[_position++];
            }

            private CheckParseException Fail(string message)
            {
                // The first failure at the furthest point is the useful one; the retry as an operand then fails there with a vaguer message.
                if (_position > _furthest)
                {
                    _furthest = _position;
                    _furthestMessage = message;
                }

                return new CheckParseException(message);
            }

            private bool IsWord(string word)
            {
                return Peek().Kind == TokenKind.Word && Peek().Value == word;
            }

            private void Expect(TokenKind kind, string what)
            {
                if (Peek().Kind != kind) throw Fail("expected " + what + " but found '" + Peek().Value + "'");
                _position++;
            }

            private ICheckPredicate ParseOr()
            {
                var first = ParseAnd();
                if (!IsWord("OR")) return first;

                var junction = new JunctionPredicate { IsAnd = false };
                junction.Items.Add(first);
                while (IsWord("OR"))
                {
                    _position++;
                    junction.Items.Add(ParseAnd());
                }

                return junction;
            }

            private ICheckPredicate ParseAnd()
            {
                var first = ParseNot();
                if (!IsWord("AND")) return first;

                var junction = new JunctionPredicate { IsAnd = true };
                junction.Items.Add(first);
                while (IsWord("AND"))
                {
                    _position++;
                    junction.Items.Add(ParseNot());
                }

                return junction;
            }

            private ICheckPredicate ParseNot()
            {
                if (!IsWord("NOT")) return ParsePrimary();

                _position++;
                return new NotPredicate { Inner = ParseNot() };
            }

            // '(' starts either a group of conditions or a parenthesized operand such as (0) on the left of a comparison; try the group first.
            private ICheckPredicate ParsePrimary()
            {
                if (Peek().Kind == TokenKind.Open)
                {
                    var start = _position;
                    try
                    {
                        _position++;
                        var inner = ParseOr();
                        Expect(TokenKind.Close, "')'");
                        return inner;
                    }
                    catch (CheckParseException)
                    {
                        _position = start;
                    }
                }

                return ParseComparison();
            }

            private ICheckPredicate ParseComparison()
            {
                var left = ParseOperand();

                if (IsWord("IS"))
                {
                    _position++;
                    var negated = false;
                    if (IsWord("NOT")) { _position++; negated = true; }
                    if (!IsWord("NULL")) throw Fail("expected NULL after IS");
                    _position++;
                    if (left.Kind != OperandKind.Column) throw Fail("IS NULL applies to a column only");
                    return new NullTestPredicate { Column = left.Column, Negated = negated };
                }

                if (Peek().Kind == TokenKind.Word && Peek().Value != "AND" && Peek().Value != "OR") throw Fail("'" + Peek().Value.ToLowerInvariant() + "' is not supported");
                if (Peek().Kind != TokenKind.Operator) throw Fail("expected a comparison but found '" + Peek().Value + "'");

                var op = Next().Value;
                var right = ParseOperand();
                return new ComparisonPredicate { Left = left, Op = ToOp(op), Right = right };
            }

            private static CompareOp ToOp(string text)
            {
                switch (text)
                {
                    case "=": return CompareOp.Eq;
                    case "<>":
                    case "!=": return CompareOp.Ne;
                    case ">": return CompareOp.Gt;
                    case ">=": return CompareOp.Ge;
                    case "<": return CompareOp.Lt;
                    default: return CompareOp.Le;
                }
            }

            private Operand ParseOperand()
            {
                var token = Peek();
                switch (token.Kind)
                {
                    case TokenKind.Number:
                        _position++;
                        return new Operand { Kind = OperandKind.Number, Literal = token.Value };
                    case TokenKind.Text:
                        _position++;
                        return new Operand { Kind = OperandKind.Text, Literal = token.Value };
                    case TokenKind.Column:
                        _position++;
                        return new Operand { Kind = OperandKind.Column, Column = token.Value };
                    case TokenKind.Minus:
                        _position++;
                        var negated = ParseOperand();
                        if (negated.Kind != OperandKind.Number) throw Fail("only a number can be negated");
                        negated.Literal = negated.Literal.StartsWith("-", StringComparison.Ordinal) ? negated.Literal.Substring(1) : "-" + negated.Literal;
                        return negated;
                    case TokenKind.Open:
                        _position++;
                        var inner = ParseOperand();
                        Expect(TokenKind.Close, "')'");
                        return inner;
                    case TokenKind.Word:
                        if (token.Value == "LEN")
                        {
                            _position++;
                            Expect(TokenKind.Open, "'(' after len");
                            var length = ParseLengthArgument();
                            Expect(TokenKind.Close, "')'");
                            return length;
                        }

                        throw Fail("the function " + token.Value.ToLowerInvariant() + " is not supported");
                    default:
                        throw Fail("expected a column or a value but found '" + token.Value + "'");
                }
            }

            private Operand ParseLengthArgument()
            {
                if (Peek().Kind == TokenKind.Column)
                {
                    return new Operand { Kind = OperandKind.Length, Column = Next().Value };
                }

                if (Peek().Kind == TokenKind.Open)
                {
                    _position++;
                    var inner = ParseLengthArgument();
                    Expect(TokenKind.Close, "')'");
                    return inner;
                }

                if (IsWord("LTRIM") || IsWord("RTRIM"))
                {
                    var leading = IsWord("LTRIM");
                    _position++;
                    Expect(TokenKind.Open, "'(' after trim");
                    var inner = ParseLengthArgument();
                    Expect(TokenKind.Close, "')'");
                    // len() already ignores trailing spaces, so only ltrim changes the answer.
                    if (leading) inner.TrimLeading = true;
                    return inner;
                }

                throw Fail("len() of anything but a column (optionally trimmed) is not supported");
            }
        }
    }

    /// <summary>A definition that cannot be translated; the message says why. Never leaves the translator.</summary>
    public sealed class CheckParseException : Exception
    {
        public CheckParseException(string message) : base(message)
        {
        }
    }
}
