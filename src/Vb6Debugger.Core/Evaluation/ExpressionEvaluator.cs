using System.Globalization;
using Vb6Debugger.Core.Model;

namespace Vb6Debugger.Core.Evaluation;

public sealed record EvaluationResult(bool Success, Vb6Value? Value, string? Error)
{
    public static EvaluationResult FromValue(Vb6Value value) => new(true, value, null);
    public static EvaluationResult Failure(string error) => new(false, null, error);
}

/// <summary>
/// Evaluates a VB6-flavoured watch expression against a decoded stack frame.
/// Supports literals, parameters, locals, <c>Me</c>, <c>Me.member</c>, bare member
/// names, parentheses, unary sign, and the VB6 operator precedence table
/// (<c>^</c>; unary <c>-</c>; <c>* /</c>; <c>\</c>; <c>Mod</c>; <c>+ -</c>;
/// <c>&amp;</c>; <c>= &lt;&gt; &lt; &lt;= &gt; &gt;=</c>; <c>Not</c>; <c>And</c>;
/// <c>Or</c>; <c>Xor</c>; <c>Eqv</c>; <c>Imp</c>). Nested member access is accepted
/// by the grammar but fails with an explicit "not decoded" error when the
/// intermediate object has not been decoded (the engine does not currently decode
/// sub-object members). Assignments stay disabled.
/// </summary>
public sealed class ExpressionEvaluator
{
    /// <summary>
    /// Checks an expression's SYNTAX (and the forms the evaluator can never resolve) without a frame:
    /// null when it parses, otherwise the error. Names are not resolved, so a typo in a variable name
    /// still passes; it is reported when the expression runs. Used to reject a broken breakpoint
    /// condition when it is set instead of letting it fail open (stop every time) at run time.
    /// </summary>
    public static string? Validate(string expression)
    {
        string text = (expression ?? string.Empty).Trim();
        if (text.Length == 0) return "expression is empty";
        try
        {
            var frame = new StackFrame
            {
                ReturnAddress = IntPtr.Zero, FramePointer = IntPtr.Zero, StackPointer = IntPtr.Zero, FunctionName = "(validate)",
            };
            new Parser(new Lexer(text).Tokenize(), frame, syntaxOnly: true).Parse();
            return null;
        }
        catch (ExpressionError ex)
        {
            return ex.Message;
        }
    }

    public EvaluationResult Evaluate(string expression, StackFrame frame)
    {
        string text = expression.Trim();
        if (text.Length == 0)
            return EvaluationResult.Failure("expression is empty");

        try
        {
            var parser = new Parser(new Lexer(text).Tokenize(), frame);
            Vb6Value value = parser.Parse();
            return EvaluationResult.FromValue(value);
        }
        catch (ExpressionError ex)
        {
            return EvaluationResult.Failure(ex.Message);
        }
    }
}

internal sealed class ExpressionError : Exception
{
    public ExpressionError(string message) : base(message) { }
}

internal enum TokenKind
{
    Number,
    String,
    Ident,
    Op,
    LParen,
    RParen,
    Dot,
    Comma,
    End,
}

internal readonly record struct Token(TokenKind Kind, string Text, string? Ident, Vb6Value? Literal)
{
    public static Token Number(string text) => new(TokenKind.Number, text, null, null);
    public static Token Str(Vb6Value value) => new(TokenKind.String, string.Empty, null, value);
    public static Token Identifier(string name) => new(TokenKind.Ident, name, name, null);
    public static Token Op(string text) => new(TokenKind.Op, text, null, null);
    public static Token LParenOp => new(TokenKind.LParen, "(", null, null);
    public static Token RParenOp => new(TokenKind.RParen, ")", null, null);
    public static Token DotOp => new(TokenKind.Dot, ".", null, null);
    public static Token CommaOp => new(TokenKind.Comma, ",", null, null);
    public static Token EndOfInput => new(TokenKind.End, string.Empty, null, null);
}

internal sealed class Lexer
{
    private readonly string _text;
    private int _pos;

    public Lexer(string text) => _text = text;

    public List<Token> Tokenize()
    {
        var tokens = new List<Token>();
        while (true)
        {
            SkipWhitespace();
            if (_pos >= _text.Length)
            {
                tokens.Add(Token.EndOfInput);
                return tokens;
            }

            char c = _text[_pos];
            if (c == '"')
            {
                tokens.Add(Token.Str(ReadString()));
                continue;
            }
            if (IsDigit(c))
            {
                tokens.Add(Token.Number(ReadNumber()));
                continue;
            }
            if (c == '&' && _pos + 1 < _text.Length && (_text[_pos + 1] is 'H' or 'h' or 'O' or 'o'))
            {
                tokens.Add(Token.Number(ReadRadixNumber()));
                continue;
            }
            if (IsIdentStart(c))
            {
                tokens.Add(Token.Identifier(ReadIdentifier()));
                continue;
            }

            switch (c)
            {
                case '(':
                    tokens.Add(Token.LParenOp);
                    _pos++;
                    break;
                case ')':
                    tokens.Add(Token.RParenOp);
                    _pos++;
                    break;
                case '.':
                    tokens.Add(Token.DotOp);
                    _pos++;
                    break;
                case ',':
                    tokens.Add(Token.CommaOp);
                    _pos++;
                    break;
                case '=':
                    tokens.Add(Token.Op("="));
                    _pos++;
                    break;
                case '<':
                    if (_pos + 1 < _text.Length && _text[_pos + 1] == '>') { tokens.Add(Token.Op("<>")); _pos += 2; }
                    else if (_pos + 1 < _text.Length && _text[_pos + 1] == '=') { tokens.Add(Token.Op("<=")); _pos += 2; }
                    else { tokens.Add(Token.Op("<")); _pos++; }
                    break;
                case '>':
                    if (_pos + 1 < _text.Length && _text[_pos + 1] == '=') { tokens.Add(Token.Op(">=")); _pos += 2; }
                    else { tokens.Add(Token.Op(">")); _pos++; }
                    break;
                case '+':
                case '-':
                case '*':
                case '/':
                case '^':
                case '\\':
                case '&':
                    tokens.Add(Token.Op(c.ToString()));
                    _pos++;
                    break;
                default:
                    throw new ExpressionError($"unexpected character '{c}' at position {_pos + 1}");
            }
        }
    }

    private void SkipWhitespace()
    {
        while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos])) _pos++;
    }

    private Vb6Value ReadString()
    {
        if (_text[_pos] != '"') throw new ExpressionError("expected string");
        _pos++;
        var sb = new System.Text.StringBuilder();
        while (_pos < _text.Length)
        {
            char c = _text[_pos];
            if (c == '"')
            {
                if (_pos + 1 < _text.Length && _text[_pos + 1] == '"')
                {
                    sb.Append('"');
                    _pos += 2;
                    continue;
                }
                _pos++;
                return Vb6Value.Create(Vb6DataType.String, sb.ToString());
            }
            sb.Append(c);
            _pos++;
        }
        throw new ExpressionError("unterminated string literal");
    }

    private static bool IsDigit(char c) => c is >= '0' and <= '9';

    private static bool IsIdentStart(char c) => IsAsciiLetter(c) || c == '_';

    private static bool IsAsciiLetter(char c) =>
        (c is >= 'A' and <= 'Z') || (c is >= 'a' and <= 'z');

    private static bool IsIdentChar(char c) => IsAsciiLetter(c) || IsDigit(c) || c == '_';

    private string ReadNumber()
    {
        int start = _pos;
        while (_pos < _text.Length && IsDigit(_text[_pos])) _pos++;
        if (_pos < _text.Length && _text[_pos] == '.')
        {
            int probe = _pos + 1;
            if (probe < _text.Length && IsDigit(_text[probe]))
            {
                _pos++;
                while (_pos < _text.Length && IsDigit(_text[_pos])) _pos++;
            }
        }
        if (_pos < _text.Length && (_text[_pos] is 'E' or 'e'))
        {
            int probe = _pos + 1;
            if (probe < _text.Length && (_text[probe] is '+' or '-')) probe++;
            if (probe < _text.Length && IsDigit(_text[probe]))
            {
                _pos = probe;
                while (_pos < _text.Length && IsDigit(_text[_pos])) _pos++;
            }
        }
        return _text[start.._pos];
    }

    private string ReadRadixNumber()
    {
        int start = _pos;
        char prefix = _text[_pos + 1];
        _pos += 2;
        while (_pos < _text.Length &&
               (IsAsciiLetter(_text[_pos]) || IsDigit(_text[_pos])))
        {
            char digit = _text[_pos];
            bool hexDigit = prefix is 'H' or 'h'
                ? digit is >= 'A' and <= 'F' or >= 'a' and <= 'f' or >= '0' and <= '9'
                : digit is >= '0' and <= '7';
            if (!hexDigit) break;
            _pos++;
        }
        return _text[start.._pos];
    }

    private string ReadIdentifier()
    {
        int start = _pos;
        while (_pos < _text.Length && IsIdentChar(_text[_pos])) _pos++;
        if (_pos < _text.Length && _text[_pos] is '!' or '#' or '$' or '%')
        {
            _pos++;
        }
        else if (_pos < _text.Length && _text[_pos] == '&' &&
                 (_pos + 1 >= _text.Length || _text[_pos + 1] is not ('H' or 'h' or 'O' or 'o')))
        {
            _pos++;
        }
        return _text[start.._pos];
    }
}

internal sealed class Parser
{
    private static readonly HashSet<string> BooleanLiteralNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "True", "False",
    };

    private static readonly HashSet<string> NullLiteralNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Nothing", "Empty", "Null",
    };

    private readonly List<Token> _tokens;
    private readonly StackFrame _frame;
    private readonly bool _syntaxOnly;
    private int _index;

    /// <summary>Stands for "any value" while only the syntax is checked; every operator passes it through.</summary>
    private static readonly Vb6Value Placeholder = Vb6Value.Create(Vb6DataType.Variant, "<syntax-only>");

    private static bool IsPlaceholder(Vb6Value value) => ReferenceEquals(value, Placeholder);

    public Parser(List<Token> tokens, StackFrame frame, bool syntaxOnly = false)
    {
        _tokens = tokens;
        _frame = frame;
        _syntaxOnly = syntaxOnly;
    }

    public Vb6Value Parse()
    {
        Vb6Value value = ParseImp();
        Token next = Peek();
        if (next.Kind != TokenKind.End)
            throw new ExpressionError($"unexpected token '{next.Text}' at end of expression");
        return value;
    }

    private Token Peek() => _tokens[_index];
    private Token Next() => _tokens[_index++];
    private bool IsIdent(string name) => Peek().Kind == TokenKind.Ident &&
        string.Equals(Peek().Ident, name, StringComparison.OrdinalIgnoreCase);

    private Vb6Value ParseImp()
    {
        Vb6Value left = ParseEqv();
        while (IsIdent("Imp"))
        {
            Next();
            Vb6Value right = ParseEqv();
            left = LogicOp(left, right, LogicKind.Imp);
        }
        return left;
    }

    private Vb6Value ParseEqv()
    {
        Vb6Value left = ParseXor();
        while (IsIdent("Eqv"))
        {
            Next();
            Vb6Value right = ParseXor();
            left = LogicOp(left, right, LogicKind.Eqv);
        }
        return left;
    }

    private Vb6Value ParseXor()
    {
        Vb6Value left = ParseOr();
        while (IsIdent("Xor"))
        {
            Next();
            Vb6Value right = ParseOr();
            left = LogicOp(left, right, LogicKind.Xor);
        }
        return left;
    }

    private Vb6Value ParseOr()
    {
        Vb6Value left = ParseAnd();
        while (IsIdent("Or"))
        {
            Next();
            Vb6Value right = ParseAnd();
            left = LogicOp(left, right, LogicKind.Or);
        }
        return left;
    }

    private Vb6Value ParseAnd()
    {
        Vb6Value left = ParseComparable();
        while (IsIdent("And"))
        {
            Next();
            Vb6Value right = ParseComparable();
            left = LogicOp(left, right, LogicKind.And);
        }
        return left;
    }

    private Vb6Value ParseComparable()
    {
        if (IsIdent("Not"))
        {
            Next();
            Vb6Value operand = ParseComparable();
            return NotOp(operand);
        }
        return ParseComparison();
    }

    private Vb6Value ParseComparison()
    {
        Vb6Value left = ParseConcat();
        Token op = Peek();
        if (op.Kind == TokenKind.Op && (op.Text is "=" or "<>" or "<" or "<=" or ">" or ">="))
        {
            Next();
            Vb6Value right = ParseConcat();
            return Compare(left, right, op.Text);
        }
        return left;
    }

    private Vb6Value ParseConcat()
    {
        Vb6Value left = ParseAdditive();
        while (Peek().Kind == TokenKind.Op && Peek().Text == "&")
        {
            Next();
            Vb6Value right = ParseAdditive();
            left = IsPlaceholder(left) || IsPlaceholder(right)
                ? Placeholder
                : Vb6Value.Create(Vb6DataType.String, ToVb6String(left) + ToVb6String(right));
        }
        return left;
    }

    private Vb6Value ParseAdditive()
    {
        Vb6Value left = ParseMultiplicative();
        while (Peek().Kind == TokenKind.Op && (Peek().Text is "+" or "-"))
        {
            bool isPlus = Peek().Text == "+";
            Next();
            Vb6Value right = ParseMultiplicative();
            left = NumericBinary(left, right, isPlus ? "add" : "sub");
        }
        return left;
    }

    private Vb6Value ParseMultiplicative()
    {
        Vb6Value left = ParseIntDiv();
        while (Peek().Kind == TokenKind.Op && (Peek().Text is "*" or "/"))
        {
            bool isMultiply = Peek().Text == "*";
            Next();
            Vb6Value right = ParseIntDiv();
            left = isMultiply ? NumericBinary(left, right, "mul") : Divide(left, right);
        }
        return left;
    }

    private Vb6Value ParseIntDiv()
    {
        Vb6Value left = ParseMod();
        while (Peek().Kind == TokenKind.Op && Peek().Text == "\\")
        {
            Next();
            Vb6Value right = ParseMod();
            if (IsPlaceholder(left) || IsPlaceholder(right)) { left = Placeholder; continue; }
            long divisor = ToLong(right);
            if (divisor == 0) throw new ExpressionError("division by zero");
            left = Vb6Value.Create(Vb6DataType.Long, ToLong(left) / divisor);
        }
        return left;
    }

    private Vb6Value ParseMod()
    {
        Vb6Value left = ParseUnary();
        while (IsIdent("Mod"))
        {
            Next();
            Vb6Value right = ParseUnary();
            if (IsPlaceholder(left) || IsPlaceholder(right)) { left = Placeholder; continue; }
            long divisor = ToLong(right);
            if (divisor == 0) throw new ExpressionError("division by zero");
            left = Vb6Value.Create(Vb6DataType.Long, ToLong(left) % divisor);
        }
        return left;
    }

    private Vb6Value ParseUnary()
    {
        Token op = Peek();
        if (op.Kind == TokenKind.Op && (op.Text is "-" or "+"))
        {
            Next();
            Vb6Value operand = ParseUnary();
            return op.Text == "+" ? operand : Negate(operand);
        }
        return ParsePower();
    }

    private Vb6Value ParsePower()
    {
        Vb6Value basis = ParsePrimary();
        if (Peek().Kind == TokenKind.Op && Peek().Text == "^")
        {
            Next();
            Vb6Value exponent = ParseUnary();
            if (IsPlaceholder(basis) || IsPlaceholder(exponent)) return Placeholder;
            return Vb6Value.Create(Vb6DataType.Double, Math.Pow(ToDouble(basis), ToDouble(exponent)));
        }
        return basis;
    }

    private Vb6Value ParsePrimary()
    {
        Token token = Peek();
        switch (token.Kind)
        {
            case TokenKind.Number:
                Next();
                return ParseNumber(token);
            case TokenKind.String:
                Next();
                return token.Literal!;
            case TokenKind.LParen:
                Next();
                Vb6Value inside = ParseImp();
                if (Peek().Kind != TokenKind.RParen)
                    throw new ExpressionError("missing closing parenthesis");
                Next();
                return inside;
            case TokenKind.Dot:
                throw new ExpressionError("'.' must follow a name");
            case TokenKind.Ident:
                return ParseReference();
            default:
                throw new ExpressionError($"expected an expression but found '{token.Text}'");
        }
    }

    private Vb6Value ParseNumber(Token token)
    {
        string text = token.Text;
        if (text.Length > 1 && text[0] == '&' && (text[1] is 'H' or 'h'))
        {
            if (long.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hex))
                return Vb6Value.Create(Vb6DataType.Long, hex);
            throw new ExpressionError($"invalid hex literal '{text}'");
        }
        if (text.Length > 1 && text[0] == '&' && (text[1] is 'O' or 'o'))
        {
            string digits = text[2..];
            long octal = 0;
            foreach (char digit in digits)
            {
                if (digit is < '0' or > '7') throw new ExpressionError($"invalid octal literal '{text}'");
                octal = octal * 8 + (digit - '0');
            }
            return Vb6Value.Create(Vb6DataType.Long, octal);
        }
        if (text.IndexOfAny(new[] { '.', 'E', 'e' }) >= 0)
        {
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
                return Vb6Value.Create(Vb6DataType.Double, number);
            throw new ExpressionError($"invalid numeric literal '{text}'");
        }
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long integer))
            return Vb6Value.Create(Vb6DataType.Long, integer);
        throw new ExpressionError($"invalid numeric literal '{text}'");
    }

    /// <summary>A reference, followed by any number of array subscripts: <c>a(2)</c>, <c>Me.m_rows(1, 3)</c>.</summary>
    private Vb6Value ParseReference()
    {
        string? subscriptedName = Peek().Ident;
        Vb6Value value = ParseReferenceCore();
        while (_syntaxOnly && Peek().Kind == TokenKind.LParen)
        {
            Next();
            ParseArgumentList(); // subscripts are checked for syntax only
        }
        while (Peek().Kind == TokenKind.LParen && value.Raw is Vb6ArrayInfo array)
        {
            Next();
            var indices = ParseArgumentList();
            if (!array.TryGetElement(indices.Select(ToSubscript).ToArray(), out var element, out string error))
                throw new ExpressionError($"{subscriptedName ?? "array"}: {error}");
            value = element!;
        }
        return value;
    }

    /// <summary>Parses "expr, expr, ... )" after an opening parenthesis that was already consumed.</summary>
    private List<Vb6Value> ParseArgumentList()
    {
        var arguments = new List<Vb6Value>();
        if (Peek().Kind == TokenKind.RParen)
            throw new ExpressionError("expected an argument before ')'");
        while (true)
        {
            arguments.Add(ParseImp());
            if (Peek().Kind == TokenKind.Comma)
            {
                Next();
                continue;
            }
            if (Peek().Kind != TokenKind.RParen)
                throw new ExpressionError("missing closing parenthesis");
            Next();
            return arguments;
        }
    }

    private static int ToSubscript(Vb6Value value)
    {
        long index = ToLong(value);
        if (index is < int.MinValue or > int.MaxValue)
            throw new ExpressionError($"subscript out of range: {index}");
        return (int)index;
    }

    /// <summary><c>LBound(a[, n])</c> / <c>UBound(a[, n])</c>; dimensions are numbered from 1 like VB6.</summary>
    private Vb6Value ParseBoundFunction(string name)
    {
        Next(); // '('
        var arguments = ParseArgumentList();
        if (arguments.Count is < 1 or > 2)
            throw new ExpressionError($"{name} takes an array and an optional dimension");
        if (arguments[0].Raw is not Vb6ArrayInfo array)
            throw new ExpressionError($"{name}: argument is not an array");
        if (array.Unallocated)
            throw new ExpressionError($"{name}: array is not allocated");
        if (array.Dimensions.Count == 0)
            throw new ExpressionError($"{name}: {array.Note ?? "array descriptor is invalid"}");

        long dimension = arguments.Count == 2 ? ToLong(arguments[1]) : 1;
        if (dimension < 1 || dimension > array.Dimensions.Count)
            throw new ExpressionError($"{name}: dimension {dimension} out of range (array has {array.Dimensions.Count})");

        var bound = array.Dimensions[(int)dimension - 1];
        long result = name.Equals("LBound", StringComparison.OrdinalIgnoreCase) ? bound.LBound : bound.UBound;
        return Vb6Value.Create(Vb6DataType.Long, result);
    }

    private Vb6Value ParseReferenceCore()
    {
        Token first = Next();
        string bareName = (first.Ident ?? string.Empty).TrimEnd('!', '#', '$', '%');

        if (Peek().Kind == TokenKind.LParen &&
            (bareName.Equals("LBound", StringComparison.OrdinalIgnoreCase) ||
             bareName.Equals("UBound", StringComparison.OrdinalIgnoreCase)))
        {
            if (_syntaxOnly)
            {
                Next();
                ParseArgumentList();
                return Placeholder;
            }
            return ParseBoundFunction(bareName);
        }

        bool followedByDot = Peek().Kind == TokenKind.Dot;

        if (!followedByDot && BooleanLiteralNames.Contains(bareName))
            return Vb6Value.Create(Vb6DataType.Boolean, bareName.Equals("True", StringComparison.OrdinalIgnoreCase));
        if (!followedByDot && NullLiteralNames.Contains(bareName))
        {
            return bareName switch
            {
                var name when name.Equals("Nothing", StringComparison.OrdinalIgnoreCase) =>
                    Vb6Value.Create(Vb6DataType.Object, null),
                var name when name.Equals("Empty", StringComparison.OrdinalIgnoreCase) =>
                    Vb6Value.Create(Vb6DataType.Empty, null),
                _ => Vb6Value.Create(Vb6DataType.Null, null),
            };
        }

        if (_syntaxOnly)
        {
            if (followedByDot)
            {
                Next(); // the dot
                Token member = Peek();
                if (member.Kind != TokenKind.Ident)
                    throw new ExpressionError($"expected a member name after '{bareName}.'");
                Next();
                if (Peek().Kind == TokenKind.Dot)
                    throw new ExpressionError($"nested member of '{member.Ident}' is not decoded (sub-object members are not available)");
            }
            return Placeholder;
        }

        if (followedByDot)
        {
            Next(); // consume the dot
            if (string.Equals(bareName, "Me", StringComparison.OrdinalIgnoreCase))
                return ResolveMeMember();

            var ownerMembers = ResolveSymbolObjectMembers(bareName) ?? ModuleAsObject(bareName);
            if (ownerMembers == null)
                throw new ExpressionError($"cannot access a member of '{bareName}' (only Me and standard modules expose decoded members)");
            return ResolveObjectMember(ownerMembers, bareName);
        }

        if (string.Equals(bareName, "Me", StringComparison.OrdinalIgnoreCase))
            return MeValue();

        Vb6Value? symbol = ResolveSymbol(bareName);
        if (symbol != null) return symbol;

        return ResolveBareMember(bareName);
    }

    /// <summary>
    /// The frame's Me: the decoded top-frame object, else the object the frame's own Me slot decoded to.
    /// Outer frames have no top-frame Me, but their Me local is read from the frame's own EBP.
    /// </summary>
    private Vb6ObjectRef? CurrentMe() => _frame.MeObject ?? ResolveSymbolObjectMembers("Me");

    private Vb6Value MeValue()
    {
        if (CurrentMe() is not { } me)
            throw new ExpressionError("Me is unavailable on this frame");
        return Vb6Value.Create(Vb6DataType.Object, me.Address, BitConverter.GetBytes(me.Address.ToInt64()));
    }

    private Vb6Value? ResolveSymbol(string name)
    {
        foreach (var parameter in _frame.Parameters)
        {
            if (string.Equals(parameter.Name, name, StringComparison.OrdinalIgnoreCase))
                return parameter.Value ?? throw new ExpressionError($"parameter {name} is unavailable: {parameter.Note}");
        }
        foreach (var local in _frame.Locals)
        {
            if (string.Equals(local.Name, name, StringComparison.OrdinalIgnoreCase))
                return local.Value ?? throw new ExpressionError($"local {name} is unavailable: {local.Note}");
        }

        // a variable of a standard module, by its bare name (Module.name works too, see ModuleAsObject)
        var matches = _frame.ModuleVariables
            .Where(v => v.Name.EndsWith("." + name, StringComparison.OrdinalIgnoreCase) && v.Name.Length > name.Length + 1)
            .ToList();
        if (matches.Count > 1)
            throw new ExpressionError($"'{name}' is declared in several modules ({string.Join(", ", matches.Select(m => m.Name))}): qualify it as Module.{name}");
        if (matches.Count == 1)
            return matches[0].Value ?? throw new ExpressionError($"module variable {matches[0].Name} is unavailable: {matches[0].Note}");
        return null;
    }

    /// <summary>The variables of the standard module <paramref name="moduleName"/> as an object whose members are the variables, or null.</summary>
    private Vb6ObjectRef? ModuleAsObject(string moduleName)
    {
        string prefix = moduleName + ".";
        var members = _frame.ModuleVariables
            .Where(v => v.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(v => new LocalInfo
            {
                Name = v.Name[prefix.Length..], DataType = v.DataType, TypeName = v.TypeName, Value = v.Value, Address = v.Address,
                Note = v.Note, ObjectMembers = v.ObjectMembers,
            })
            .ToList();
        return members.Count == 0 ? null : new Vb6ObjectRef { Address = IntPtr.Zero, TypeName = moduleName, Members = members };
    }

    private Vb6ObjectRef? ResolveSymbolObjectMembers(string name)
    {
        foreach (var parameter in _frame.Parameters)
            if (string.Equals(parameter.Name, name, StringComparison.OrdinalIgnoreCase))
                return parameter.ObjectMembers;
        foreach (var local in _frame.Locals)
            if (string.Equals(local.Name, name, StringComparison.OrdinalIgnoreCase))
                return local.ObjectMembers;
        return null;
    }

    private Vb6Value ResolveObjectMember(Vb6ObjectRef owner, string ownerName)
    {
        Token member = Peek();
        if (member.Kind != TokenKind.Ident)
            throw new ExpressionError($"expected a member name after '{ownerName}.'");
        Next();
        string memberName = (member.Ident ?? string.Empty).TrimEnd('!', '#', '$', '%');
        Vb6Value value = FindMember(owner, memberName);

        if (Peek().Kind == TokenKind.Dot)
            throw new ExpressionError($"nested member of '{memberName}' is not decoded (sub-object members are not available)");
        return value;
    }

    private Vb6Value ResolveMeMember()
    {
        if (CurrentMe() is not { } me)
            throw new ExpressionError("Me is unavailable on this frame");
        return ResolveObjectMember(me, "Me");
    }

    private Vb6Value ResolveBareMember(string member)
    {
        if (CurrentMe() is not { } me)
            throw new ExpressionError($"member not found: {member} (Me is unavailable on this frame)");
        return FindMember(me, member);
    }

    private static Vb6Value FindMember(Vb6ObjectRef me, string member)
    {
        foreach (var candidate in me.Members)
        {
            if (string.Equals(candidate.Name, member, StringComparison.OrdinalIgnoreCase))
            {
                if (candidate.Value != null)
                    return candidate.Value;
                throw new ExpressionError($"member {member} is unavailable: {candidate.Note}");
            }
        }
        throw new ExpressionError($"member not found on {me.TypeName}: {member}");
    }

    private static Vb6Value Negate(Vb6Value operand)
    {
        if (IsPlaceholder(operand)) return Placeholder;
        switch (operand.DataType)
        {
            case Vb6DataType.Long:
                return Vb6Value.Create(Vb6DataType.Long, -(long)operand.Raw!);
            case Vb6DataType.Integer:
            case Vb6DataType.Byte:
                return Vb6Value.Create(Vb6DataType.Integer, -(short)(long)Convert.ToInt64(operand.Raw));
            case Vb6DataType.Single:
                return Vb6Value.Create(Vb6DataType.Single, -Convert.ToSingle(operand.Raw));
            case Vb6DataType.Double:
                return Vb6Value.Create(Vb6DataType.Double, -Convert.ToDouble(operand.Raw));
            case Vb6DataType.Currency:
                return Vb6Value.Create(Vb6DataType.Currency, -Convert.ToDecimal(operand.Raw));
            default:
                throw new ExpressionError($"type mismatch: cannot negate {operand.TypeName}");
        }
    }

    private static Vb6Value NumericBinary(Vb6Value left, Vb6Value right, string operation)
    {
        if (IsPlaceholder(left) || IsPlaceholder(right)) return Placeholder;
        int leftRank = NumericRank(left);
        int rightRank = NumericRank(right);
        if (leftRank < 0 || rightRank < 0)
            throw new ExpressionError($"type mismatch: cannot apply '{OperationName(operation)}' to {left.TypeName} and {right.TypeName}");

        int rank = Math.Max(leftRank, rightRank);
        if (rank <= 2)
        {
            long a = Convert.ToInt64(left.Raw);
            long b = Convert.ToInt64(right.Raw);
            long value = operation switch
            {
                "add" => a + b,
                "sub" => a - b,
                _ => a * b,
            };
            return Vb6Value.Create(rank == 2 ? Vb6DataType.Long : Vb6DataType.Integer, value);
        }

        double a2 = ToDouble(left);
        double b2 = ToDouble(right);
        double value2 = operation switch
        {
            "add" => a2 + b2,
            "sub" => a2 - b2,
            _ => a2 * b2,
        };
        if (rank == 3 && left.DataType == Vb6DataType.Single && right.DataType == Vb6DataType.Single)
            return Vb6Value.Create(Vb6DataType.Single, (float)value2);
        return Vb6Value.Create(Vb6DataType.Double, value2);
    }

    private static Vb6Value Divide(Vb6Value left, Vb6Value right)
    {
        if (IsPlaceholder(left) || IsPlaceholder(right)) return Placeholder;
        double divisor = ToDouble(right);
        if (divisor == 0) throw new ExpressionError("division by zero");
        double quotient = ToDouble(left) / divisor;
        if (left.DataType == Vb6DataType.Single && right.DataType == Vb6DataType.Single)
            return Vb6Value.Create(Vb6DataType.Single, (float)quotient);
        return Vb6Value.Create(Vb6DataType.Double, quotient);
    }

    private static string OperationName(string operation) => operation switch
    {
        "add" => "+",
        "sub" => "-",
        "mul" => "*",
        _ => operation,
    };

    private static int NumericRank(Vb6Value value) => value.DataType switch
    {
        Vb6DataType.Byte => 0,
        Vb6DataType.Integer => 1,
        Vb6DataType.Long => 2,
        Vb6DataType.Single => 3,
        Vb6DataType.Currency => 3,
        Vb6DataType.Double => 4,
        _ => -1,
    };

    private static double ToDouble(Vb6Value value) => value.DataType switch
    {
        Vb6DataType.Boolean => (bool)value.Raw! ? 1 : 0,
        Vb6DataType.Byte => Convert.ToDouble(value.Raw),
        Vb6DataType.Integer => Convert.ToDouble(value.Raw),
        Vb6DataType.Long => Convert.ToDouble(value.Raw),
        Vb6DataType.Single => Convert.ToDouble(value.Raw),
        Vb6DataType.Double => Convert.ToDouble(value.Raw),
        Vb6DataType.Currency => Convert.ToDouble(Convert.ToDecimal(value.Raw)),
        _ => throw new ExpressionError($"type mismatch: cannot convert {value.TypeName} to a number"),
    };

    private static long ToLong(Vb6Value value) => value.DataType switch
    {
        Vb6DataType.Boolean => (bool)value.Raw! ? -1 : 0,
        Vb6DataType.Byte => Convert.ToInt64(value.Raw),
        Vb6DataType.Integer => Convert.ToInt64(value.Raw),
        Vb6DataType.Long => Convert.ToInt64(value.Raw),
        Vb6DataType.Single => (long)Math.Round(Convert.ToDouble(value.Raw), MidpointRounding.AwayFromZero),
        Vb6DataType.Double => (long)Math.Round(Convert.ToDouble(value.Raw), MidpointRounding.AwayFromZero),
        Vb6DataType.Currency => Convert.ToInt64(Convert.ToDecimal(value.Raw)),
        _ => throw new ExpressionError($"type mismatch: cannot convert {value.TypeName} to a whole number"),
    };

    private static string ToVb6String(Vb6Value value)
    {
        if (value.Raw is null) return string.Empty;
        return value.DataType switch
        {
            Vb6DataType.String => (string)value.Raw,
            Vb6DataType.Boolean => (bool)value.Raw ? "True" : "False",
            _ when value.Raw is IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => Convert.ToString(value.Raw, CultureInfo.InvariantCulture) ?? string.Empty,
        };
    }

    private static Vb6Value Compare(Vb6Value left, Vb6Value right, string op)
    {
        if (IsPlaceholder(left) || IsPlaceholder(right)) return Placeholder;
        bool result;
        if (IsNumeric(left) && IsNumeric(right))
        {
            double a = ToDouble(left);
            double b = ToDouble(right);
            result = op switch
            {
                "=" => a == b,
                "<>" => a != b,
                "<" => a < b,
                "<=" => a <= b,
                ">" => a > b,
                ">=" => a >= b,
                _ => throw new ExpressionError($"unknown comparison operator '{op}'"),
            };
        }
        else if (left.DataType == Vb6DataType.String && right.DataType == Vb6DataType.String)
        {
            // A null BSTR is the empty string in VB6 (vbNullString = ""): never compare a raw null.
            int cmp = string.CompareOrdinal((string?)left.Raw ?? string.Empty, (string?)right.Raw ?? string.Empty);
            result = RelationalFromOrdinal(cmp, op);
        }
        else if (left.DataType == Vb6DataType.Boolean && right.DataType == Vb6DataType.Boolean)
        {
            bool a = (bool)left.Raw!;
            bool b = (bool)right.Raw!;
            result = op switch
            {
                "=" => a == b,
                "<>" => a != b,
                _ => throw new ExpressionError($"type mismatch: comparison '{op}' is not valid for Boolean values"),
            };
        }
        else if (left.DataType == Vb6DataType.Object && right.DataType == Vb6DataType.Object)
        {
            long a = left.Raw is IntPtr p1 ? p1.ToInt64() : 0;
            long b = right.Raw is IntPtr p2 ? p2.ToInt64() : 0;
            result = op switch
            {
                "=" => a == b,
                "<>" => a != b,
                _ => throw new ExpressionError($"type mismatch: comparison '{op}' is not valid for object references"),
            };
        }
        else if (IsNullish(left) || IsNullish(right))
        {
            if (op is "=" or "<>")
            {
                bool bothNull = IsNullish(left) && IsNullish(right);
                result = op == "=" ? bothNull : !bothNull;
            }
            else
            {
                throw new ExpressionError($"invalid comparison '{op}' with Null or Empty value");
            }
        }
        else
        {
            throw new ExpressionError($"type mismatch: cannot compare {left.TypeName} with {right.TypeName}");
        }
        return Vb6Value.Create(Vb6DataType.Boolean, result);
    }

    private static bool RelationalFromOrdinal(int cmp, string op) => op switch
    {
        "=" => cmp == 0,
        "<>" => cmp != 0,
        "<" => cmp < 0,
        "<=" => cmp <= 0,
        ">" => cmp > 0,
        ">=" => cmp >= 0,
        _ => throw new ExpressionError($"unknown comparison operator '{op}'"),
    };

    private static bool IsNumeric(Vb6Value value) => NumericRank(value) >= 0;

    private static bool IsNullish(Vb6Value value) =>
        value.Raw is null &&
        (value.DataType is Vb6DataType.Null or Vb6DataType.Empty or Vb6DataType.Variant or Vb6DataType.Object);

    internal enum LogicKind
    {
        And,
        Or,
        Xor,
        Eqv,
        Imp,
    }

    private static Vb6Value LogicOp(Vb6Value left, Vb6Value right, LogicKind kind)
    {
        if (IsPlaceholder(left) || IsPlaceholder(right)) return Placeholder;
        if (IsIntegral(left) && IsIntegral(right))
        {
            long a = Convert.ToInt64(left.Raw);
            long b = Convert.ToInt64(right.Raw);
            long value = kind switch
            {
                LogicKind.And => a & b,
                LogicKind.Or => a | b,
                LogicKind.Xor => a ^ b,
                LogicKind.Eqv => ~(a ^ b),
                LogicKind.Imp => ~a | b,
                _ => throw new ExpressionError("unknown logical operator"),
            };
            return Vb6Value.Create(Vb6DataType.Long, value);
        }

        bool x = IsTruthy(left);
        bool y = IsTruthy(right);
        bool result = kind switch
        {
            LogicKind.And => x && y,
            LogicKind.Or => x || y,
            LogicKind.Xor => x ^ y,
            LogicKind.Eqv => x == y,
            LogicKind.Imp => !x || y,
            _ => throw new ExpressionError("unknown logical operator"),
        };
        return Vb6Value.Create(Vb6DataType.Boolean, result);
    }

    private static Vb6Value NotOp(Vb6Value operand)
    {
        if (IsPlaceholder(operand)) return Placeholder;
        if (IsIntegral(operand))
            return Vb6Value.Create(Vb6DataType.Long, ~Convert.ToInt64(operand.Raw));
        if (operand.DataType == Vb6DataType.Boolean)
            return Vb6Value.Create(Vb6DataType.Boolean, !(bool)operand.Raw!);
        throw new ExpressionError($"type mismatch: Not requires an integer or Boolean value, not {operand.TypeName}");
    }

    private static bool IsIntegral(Vb6Value value) =>
        value.DataType is Vb6DataType.Byte or Vb6DataType.Integer or Vb6DataType.Long;

    private static bool IsTruthy(Vb6Value value)
    {
        if (value.Raw is null) return false;
        return value.DataType switch
        {
            Vb6DataType.Boolean => (bool)value.Raw,
            _ when IsIntegral(value) => Convert.ToInt64(value.Raw) != 0,
            Vb6DataType.Single => Convert.ToDouble(value.Raw) != 0,
            Vb6DataType.Double => Convert.ToDouble(value.Raw) != 0,
            Vb6DataType.Currency => Convert.ToDecimal(value.Raw) != 0,
            _ => throw new ExpressionError($"type mismatch: cannot treat {value.TypeName} as a Boolean"),
        };
    }
}