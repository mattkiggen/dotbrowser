using System.Globalization;
using System.Text;

namespace DotBrowser.Core.JavaScript;

internal enum JsTokenKind
{
    Eof,
    Number,
    String,
    TemplateNoSub,    // `hello`
    TemplateHead,     // `hello ${
    TemplateMiddle,   // } world ${
    TemplateTail,     // } end`
    Regex,            // /pattern/flags
    Identifier,

    // Keywords
    Var,
    Let,
    Const,
    Function,
    Return,
    If,
    Else,
    For,
    While,
    Do,
    Switch,
    Case,
    Default,
    Break,
    Continue,
    Try,
    Catch,
    Finally,
    Throw,
    New,
    This,
    Super,
    Class,
    Extends,
    Static,
    Get,
    Set,
    Typeof,
    Instanceof,
    In,
    Of,
    Delete,
    Void,
    True,
    False,
    Null,
    Async,
    Await,
    Yield,
    Import,

    // Punctuators & Operators
    LParen,           // (
    RParen,           // )
    LBrace,           // {
    RBrace,           // }
    LBracket,         // [
    RBracket,         // ]
    Dot,              // .
    Spread,           // ...
    OptionalChain,    // ?.
    Semicolon,        // ;
    Comma,            // ,
    Colon,            // :
    Question,         // ?
    Arrow,            // =>

    Plus,             // +
    Minus,            // -
    Star,             // *
    StarStar,         // **
    Slash,            // /
    Percent,          // %
    PlusPlus,         // ++
    MinusMinus,       // --

    Assign,           // =
    PlusAssign,       // +=
    MinusAssign,      // -=
    StarAssign,       // *=
    SlashAssign,      // /=
    PercentAssign,    // %=
    StarStarAssign,   // **=
    NullishAssign,    // ??=
    OrAssign,         // ||=
    AndAssign,        // &&=
    BitAndAssign,     // &=
    BitOrAssign,      // |=
    BitXorAssign,     // ^=
    ShlAssign,        // <<=
    ShrAssign,        // >>=
    UShrAssign,       // >>>=

    Eq,               // ==
    Neq,              // !=
    StrictEq,         // ===
    StrictNeq,        // !==
    Lt,               // <
    Lte,              // <=
    Gt,               // >
    Gte,              // >=

    And,              // &&
    Or,               // ||
    Nullish,          // ??
    Bang,             // !
    BitNot,           // ~
    BitAnd,           // &
    BitOr,            // |
    BitXor,           // ^
    Shl,              // <<
    Shr,              // >>
    UShr,             // >>>
}

internal readonly record struct JsToken(
    JsTokenKind Kind,
    string Text,
    double NumberValue,
    string? RegexFlags,
    int Line,
    int Column,
    bool PrecededByNewline,
    string? RawText = null);

internal sealed class JsLexer
{
    private readonly string _source;
    private int _pos;
    private int _line = 1;
    private int _col = 1;

    // Track template literal brace nesting so `}` closes a `${...}` expression
    private readonly Stack<int> _templateBraceDepths = new();
    private int _braceDepth;

    // Track paren/brace context for regex literal vs division disambiguation
    private readonly Stack<bool> _parenIsControlHeader = new();
    private bool _lastRParenWasControlHeader;
    private readonly Stack<bool> _braceIsBlock = new();
    private bool _lastRBraceWasBlock;

    private JsTokenKind _prevTokenKind = JsTokenKind.Semicolon;

    public JsLexer(string source)
    {
        _source = source ?? string.Empty;
    }

    public List<JsToken> Tokenize()
    {
        var tokens = new List<JsToken>();
        while (true)
        {
            var tok = NextToken();
            tokens.Add(tok);
            if (tok.Kind == JsTokenKind.LParen)
            {
                _parenIsControlHeader.Push(_prevTokenKind is JsTokenKind.If or JsTokenKind.For or JsTokenKind.While);
            }
            else if (tok.Kind == JsTokenKind.RParen)
            {
                _lastRParenWasControlHeader = _parenIsControlHeader.Count > 0 && _parenIsControlHeader.Pop();
            }
            else if (tok.Kind == JsTokenKind.LBrace)
            {
                var isBlock = _prevTokenKind is JsTokenKind.Eof or JsTokenKind.Semicolon or JsTokenKind.LBrace
                    or JsTokenKind.RBrace or JsTokenKind.Else or JsTokenKind.Try or JsTokenKind.Finally
                    or JsTokenKind.Do or JsTokenKind.Arrow or JsTokenKind.RParen;
                _braceIsBlock.Push(isBlock);
            }
            else if (tok.Kind == JsTokenKind.RBrace)
            {
                _lastRBraceWasBlock = _braceIsBlock.Count > 0 && _braceIsBlock.Pop();
            }

            _prevTokenKind = tok.Kind;
            if (tok.Kind == JsTokenKind.Eof)
            {
                break;
            }
        }

        return tokens;
    }

    private char Peek(int offset = 0)
    {
        var idx = _pos + offset;
        return idx >= 0 && idx < _source.Length ? _source[idx] : '\0';
    }

    private char Advance()
    {
        var ch = _source[_pos++];
        if (ch == '\n')
        {
            _line++;
            _col = 1;
        }
        else
        {
            _col++;
        }

        return ch;
    }

    private bool SkipWhitespaceAndComments()
    {
        var sawNewline = false;
        while (_pos < _source.Length)
        {
            var ch = Peek();
            if (ch == ' ' || ch == '\t' || ch == '\r' || ch == '\v' || ch == '\f' || ch == '\uFEFF')
            {
                Advance();
                continue;
            }

            if (ch == '\n' || ch == '\u2028' || ch == '\u2029')
            {
                sawNewline = true;
                Advance();
                continue;
            }

            // Single-line comment // or HTML comment <!--
            if ((ch == '/' && Peek(1) == '/') ||
                (ch == '<' && Peek(1) == '!' && Peek(2) == '-' && Peek(3) == '-'))
            {
                while (_pos < _source.Length && Peek() != '\n' && Peek() != '\r')
                {
                    Advance();
                }

                continue;
            }

            // HTML close comment --> at start of line
            if ((sawNewline || _pos == 0) && ch == '-' && Peek(1) == '-' && Peek(2) == '>')
            {
                while (_pos < _source.Length && Peek() != '\n' && Peek() != '\r')
                {
                    Advance();
                }

                continue;
            }

            // Multi-line comment /* ... */
            if (ch == '/' && Peek(1) == '*')
            {
                Advance();
                Advance();
                while (_pos < _source.Length)
                {
                    if (Peek() == '*' && Peek(1) == '/')
                    {
                        Advance();
                        Advance();
                        break;
                    }

                    if (Peek() == '\n')
                    {
                        sawNewline = true;
                    }

                    Advance();
                }

                continue;
            }

            // Hashbang #! at very start of script
            if (_pos == 0 && ch == '#' && Peek(1) == '!')
            {
                while (_pos < _source.Length && Peek() != '\n')
                {
                    Advance();
                }

                continue;
            }

            break;
        }

        return sawNewline;
    }

    private bool CanStartRegex() => _prevTokenKind switch
    {
        JsTokenKind.RParen => _lastRParenWasControlHeader,
        JsTokenKind.RBrace => _lastRBraceWasBlock,
        JsTokenKind.Identifier or JsTokenKind.Number or JsTokenKind.String or
        JsTokenKind.Regex or JsTokenKind.TemplateNoSub or JsTokenKind.TemplateTail or
        JsTokenKind.True or JsTokenKind.False or JsTokenKind.Null or JsTokenKind.This or
        JsTokenKind.RBracket or
        JsTokenKind.PlusPlus or JsTokenKind.MinusMinus => false,
        _ => true,
    };

    private JsToken NextToken()
    {
        var sawNewline = SkipWhitespaceAndComments();
        var startLine = _line;
        var startCol = _col;

        if (_pos >= _source.Length)
        {
            return new JsToken(JsTokenKind.Eof, string.Empty, 0, null, startLine, startCol, sawNewline);
        }

        var ch = Peek();

        // Check closing brace of template expression
        if (ch == '}' && _templateBraceDepths.Count > 0 && _braceDepth == _templateBraceDepths.Peek())
        {
            _templateBraceDepths.Pop();
            Advance(); // consume '}'
            return ReadTemplatePart(isHead: false, startLine, startCol, sawNewline);
        }

        // Template literal start
        if (ch == '`')
        {
            Advance(); // consume '`'
            return ReadTemplatePart(isHead: true, startLine, startCol, sawNewline);
        }

        // String literal
        if (ch == '"' || ch == '\'')
        {
            return ReadString(startLine, startCol, sawNewline);
        }

        // Number literal
        if (char.IsAsciiDigit(ch) || (ch == '.' && char.IsAsciiDigit(Peek(1))))
        {
            return ReadNumber(startLine, startCol, sawNewline);
        }

        // Private class identifier (#field)
        if (ch == '#' && IsIdentStart(Peek(1)))
        {
            Advance();
            var privSb = new StringBuilder();
            privSb.Append('#');
            while (_pos < _source.Length && IsIdentPart(Peek()))
            {
                privSb.Append(Advance());
            }
            return new JsToken(JsTokenKind.Identifier, privSb.ToString(), 0, null, startLine, startCol, sawNewline);
        }

        // Identifier or keyword
        if (IsIdentStart(ch))
        {
            return ReadIdentifier(startLine, startCol, sawNewline);
        }

        // Regex literal vs division
        if (ch == '/' && CanStartRegex())
        {
            return ReadRegex(startLine, startCol, sawNewline);
        }

        // Punctuators & operators
        return ReadOperator(startLine, startCol, sawNewline);
    }

    private JsToken ReadTemplatePart(bool isHead, int line, int col, bool sawNewline)
    {
        var sb = new StringBuilder();
        var rawSb = new StringBuilder();
        while (_pos < _source.Length)
        {
            var ch = Peek();
            if (ch == '`')
            {
                Advance();
                var kind = isHead ? JsTokenKind.TemplateNoSub : JsTokenKind.TemplateTail;
                return new JsToken(kind, sb.ToString(), 0, null, line, col, sawNewline, rawSb.ToString());
            }

            if (ch == '$' && Peek(1) == '{')
            {
                Advance();
                Advance();
                _templateBraceDepths.Push(_braceDepth);
                var kind = isHead ? JsTokenKind.TemplateHead : JsTokenKind.TemplateMiddle;
                return new JsToken(kind, sb.ToString(), 0, null, line, col, sawNewline, rawSb.ToString());
            }

            if (ch == '\\')
            {
                var escStart = _pos;
                Advance();
                if (_pos < _source.Length && (Peek() == '\n' || Peek() == '\r'))
                {
                    if (Advance() == '\r' && Peek() == '\n')
                    {
                        Advance();
                    }

                    rawSb.Append("\\\n");
                    continue;
                }

                sb.Append(ReadEscapeChar());
                rawSb.Append(_source, escStart, _pos - escStart);
                continue;
            }

            if (ch == '\r')
            {
                Advance();
                if (Peek() == '\n')
                {
                    Advance();
                }

                sb.Append('\n');
                rawSb.Append('\n');
                continue;
            }

            var c = Advance();
            sb.Append(c);
            rawSb.Append(c);
        }

        return new JsToken(
            isHead ? JsTokenKind.TemplateNoSub : JsTokenKind.TemplateTail,
            sb.ToString(),
            0,
            null,
            line,
            col,
            sawNewline,
            rawSb.ToString());
    }

    private JsToken ReadString(int line, int col, bool sawNewline)
    {
        var quote = Advance();
        var sb = new StringBuilder();
        while (_pos < _source.Length)
        {
            var ch = Advance();
            if (ch == quote)
            {
                return new JsToken(JsTokenKind.String, sb.ToString(), 0, null, line, col, sawNewline);
            }

            if (ch == '\\')
            {
                if (_pos < _source.Length && (Peek() == '\n' || Peek() == '\r'))
                {
                    if (Advance() == '\r' && Peek() == '\n')
                    {
                        Advance();
                    }

                    continue;
                }

                sb.Append(ReadEscapeChar());
                continue;
            }

            sb.Append(ch);
        }

        return new JsToken(JsTokenKind.String, sb.ToString(), 0, null, line, col, sawNewline);
    }

    private string ReadEscapeChar()
    {
        if (_pos >= _source.Length)
        {
            return string.Empty;
        }

        var ch = Advance();
        return ch switch
        {
            'n' => "\n",
            'r' => "\r",
            't' => "\t",
            'b' => "\b",
            'f' => "\f",
            'v' => "\v",
            '0' => "\0",
            '\\' => "\\",
            '\'' => "'",
            '"' => "\"",
            '`' => "`",
            '$' => "$",
            'x' => ReadHexEscape(2),
            'u' => ReadUnicodeEscape(),
            _ => ch.ToString(),
        };
    }

    private string ReadHexEscape(int count)
    {
        var hex = new StringBuilder(count);
        for (var i = 0; i < count && _pos < _source.Length; i++)
        {
            hex.Append(Advance());
        }

        return int.TryParse(hex.ToString(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)
            ? ((char)code).ToString()
            : hex.ToString();
    }

    private string ReadUnicodeEscape()
    {
        if (Peek() == '{')
        {
            Advance();
            var hex = new StringBuilder();
            while (_pos < _source.Length && Peek() != '}')
            {
                hex.Append(Advance());
            }

            if (Peek() == '}')
            {
                Advance();
            }

            if (int.TryParse(hex.ToString(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var cp))
            {
                if (cp >= 0 && cp <= 0xFFFF) return ((char)cp).ToString();
                if (cp > 0xFFFF && cp <= 0x10FFFF) return char.ConvertFromUtf32(cp);
            }

            return string.Empty;
        }

        return ReadHexEscape(4);
    }

    private JsToken ReadNumber(int line, int col, bool sawNewline)
    {
        var sb = new StringBuilder();
        if (Peek() == '0' && (Peek(1) is 'x' or 'X' or 'b' or 'B' or 'o' or 'O'))
        {
            sb.Append(Advance());
            var prefix = Advance();
            sb.Append(prefix);
            while (_pos < _source.Length && (IsHexDigit(Peek()) || Peek() == '_'))
            {
                var c = Advance();
                if (c != '_')
                {
                    sb.Append(c);
                }
            }

            var text = sb.ToString();
            var val = JsValue.ParseJsNumber(text);
            return new JsToken(JsTokenKind.Number, text, val, null, line, col, sawNewline);
        }

        while (_pos < _source.Length && (char.IsAsciiDigit(Peek()) || Peek() == '_'))
        {
            var c = Advance();
            if (c != '_')
            {
                sb.Append(c);
            }
        }

        if (Peek() == '.')
        {
            sb.Append(Advance());
            while (_pos < _source.Length && (char.IsAsciiDigit(Peek()) || Peek() == '_'))
            {
                var c = Advance();
                if (c != '_')
                {
                    sb.Append(c);
                }
            }
        }

        if (Peek() is 'e' or 'E')
        {
            sb.Append(Advance());
            if (Peek() is '+' or '-')
            {
                sb.Append(Advance());
            }

            while (_pos < _source.Length && (char.IsAsciiDigit(Peek()) || Peek() == '_'))
            {
                var c = Advance();
                if (c != '_')
                {
                    sb.Append(c);
                }
            }
        }

        // Optional BigInt suffix 'n' (treat as number in DotJS)
        if (Peek() == 'n')
        {
            Advance();
        }

        var numText = sb.ToString();
        double.TryParse(numText, NumberStyles.Float, CultureInfo.InvariantCulture, out var numVal);
        return new JsToken(JsTokenKind.Number, numText, numVal, null, line, col, sawNewline);
    }

    private JsToken ReadRegex(int line, int col, bool sawNewline)
    {
        Advance(); // consume opening '/'
        var pattern = new StringBuilder();
        var inCharClass = false;
        while (_pos < _source.Length)
        {
            var ch = Advance();
            if (ch == '\\' && _pos < _source.Length)
            {
                pattern.Append(ch);
                pattern.Append(Advance());
                continue;
            }

            if (ch == '[')
            {
                inCharClass = true;
            }
            else if (ch == ']')
            {
                inCharClass = false;
            }
            else if (ch == '/' && !inCharClass)
            {
                break;
            }

            pattern.Append(ch);
        }

        var flags = new StringBuilder();
        while (_pos < _source.Length && char.IsAsciiLetter(Peek()))
        {
            flags.Append(Advance());
        }

        return new JsToken(JsTokenKind.Regex, pattern.ToString(), 0, flags.ToString(), line, col, sawNewline);
    }

    private JsToken ReadIdentifier(int line, int col, bool sawNewline)
    {
        var sb = new StringBuilder();
        while (_pos < _source.Length && IsIdentPart(Peek()))
        {
            sb.Append(Advance());
        }

        var text = sb.ToString();
        var kind = text switch
        {
            "var" => JsTokenKind.Var,
            "let" => JsTokenKind.Let,
            "const" => JsTokenKind.Const,
            "function" => JsTokenKind.Function,
            "return" => JsTokenKind.Return,
            "if" => JsTokenKind.If,
            "else" => JsTokenKind.Else,
            "for" => JsTokenKind.For,
            "while" => JsTokenKind.While,
            "do" => JsTokenKind.Do,
            "switch" => JsTokenKind.Switch,
            "case" => JsTokenKind.Case,
            "default" => JsTokenKind.Default,
            "break" => JsTokenKind.Break,
            "continue" => JsTokenKind.Continue,
            "try" => JsTokenKind.Try,
            "catch" => JsTokenKind.Catch,
            "finally" => JsTokenKind.Finally,
            "throw" => JsTokenKind.Throw,
            "new" => JsTokenKind.New,
            "this" => JsTokenKind.This,
            "super" => JsTokenKind.Super,
            "class" => JsTokenKind.Class,
            "extends" => JsTokenKind.Extends,
            "static" => JsTokenKind.Static,
            "typeof" => JsTokenKind.Typeof,
            "instanceof" => JsTokenKind.Instanceof,
            "in" => JsTokenKind.In,
            "of" => JsTokenKind.Of,
            "delete" => JsTokenKind.Delete,
            "void" => JsTokenKind.Void,
            "true" => JsTokenKind.True,
            "false" => JsTokenKind.False,
            "null" => JsTokenKind.Null,
            "async" => JsTokenKind.Async,
            "await" => JsTokenKind.Await,
            "yield" => JsTokenKind.Yield,
            "import" => JsTokenKind.Import,
            _ => JsTokenKind.Identifier,
        };

        return new JsToken(kind, text, 0, null, line, col, sawNewline);
    }

    private JsToken ReadOperator(int line, int col, bool sawNewline)
    {
        var ch = Advance();
        switch (ch)
        {
            case '(': return Tok(JsTokenKind.LParen, "(");
            case ')': return Tok(JsTokenKind.RParen, ")");
            case '{':
                _braceDepth++;
                return Tok(JsTokenKind.LBrace, "{");
            case '}':
                _braceDepth = Math.Max(0, _braceDepth - 1);
                return Tok(JsTokenKind.RBrace, "}");
            case '[': return Tok(JsTokenKind.LBracket, "[");
            case ']': return Tok(JsTokenKind.RBracket, "]");
            case ';': return Tok(JsTokenKind.Semicolon, ";");
            case ',': return Tok(JsTokenKind.Comma, ",");
            case ':': return Tok(JsTokenKind.Colon, ":");
            case '~': return Tok(JsTokenKind.BitNot, "~");

            case '.':
                if (Peek() == '.' && Peek(1) == '.')
                {
                    Advance();
                    Advance();
                    return Tok(JsTokenKind.Spread, "...");
                }

                return Tok(JsTokenKind.Dot, ".");

            case '?':
                if (Peek() == '?')
                {
                    Advance();
                    if (Peek() == '=')
                    {
                        Advance();
                        return Tok(JsTokenKind.NullishAssign, "??=");
                    }

                    return Tok(JsTokenKind.Nullish, "??");
                }

                if (Peek() == '.' && !char.IsAsciiDigit(Peek(1)))
                {
                    Advance();
                    return Tok(JsTokenKind.OptionalChain, "?.");
                }

                return Tok(JsTokenKind.Question, "?");

            case '+':
                if (Peek() == '+') { Advance(); return Tok(JsTokenKind.PlusPlus, "++"); }
                if (Peek() == '=') { Advance(); return Tok(JsTokenKind.PlusAssign, "+="); }
                return Tok(JsTokenKind.Plus, "+");

            case '-':
                if (Peek() == '-') { Advance(); return Tok(JsTokenKind.MinusMinus, "--"); }
                if (Peek() == '=') { Advance(); return Tok(JsTokenKind.MinusAssign, "-="); }
                return Tok(JsTokenKind.Minus, "-");

            case '*':
                if (Peek() == '*')
                {
                    Advance();
                    if (Peek() == '=') { Advance(); return Tok(JsTokenKind.StarStarAssign, "**="); }
                    return Tok(JsTokenKind.StarStar, "**");
                }

                if (Peek() == '=') { Advance(); return Tok(JsTokenKind.StarAssign, "*="); }
                return Tok(JsTokenKind.Star, "*");

            case '/':
                if (Peek() == '=') { Advance(); return Tok(JsTokenKind.SlashAssign, "/="); }
                return Tok(JsTokenKind.Slash, "/");

            case '%':
                if (Peek() == '=') { Advance(); return Tok(JsTokenKind.PercentAssign, "%="); }
                return Tok(JsTokenKind.Percent, "%");

            case '=':
                if (Peek() == '>') { Advance(); return Tok(JsTokenKind.Arrow, "=>"); }
                if (Peek() == '=')
                {
                    Advance();
                    if (Peek() == '=') { Advance(); return Tok(JsTokenKind.StrictEq, "==="); }
                    return Tok(JsTokenKind.Eq, "==");
                }

                return Tok(JsTokenKind.Assign, "=");

            case '!':
                if (Peek() == '=')
                {
                    Advance();
                    if (Peek() == '=') { Advance(); return Tok(JsTokenKind.StrictNeq, "!=="); }
                    return Tok(JsTokenKind.Neq, "!=");
                }

                return Tok(JsTokenKind.Bang, "!");

            case '<':
                if (Peek() == '<')
                {
                    Advance();
                    if (Peek() == '=') { Advance(); return Tok(JsTokenKind.ShlAssign, "<<="); }
                    return Tok(JsTokenKind.Shl, "<<");
                }

                if (Peek() == '=') { Advance(); return Tok(JsTokenKind.Lte, "<="); }
                return Tok(JsTokenKind.Lt, "<");

            case '>':
                if (Peek() == '>')
                {
                    Advance();
                    if (Peek() == '>')
                    {
                        Advance();
                        if (Peek() == '=') { Advance(); return Tok(JsTokenKind.UShrAssign, ">>>="); }
                        return Tok(JsTokenKind.UShr, ">>>");
                    }

                    if (Peek() == '=') { Advance(); return Tok(JsTokenKind.ShrAssign, ">>="); }
                    return Tok(JsTokenKind.Shr, ">>");
                }

                if (Peek() == '=') { Advance(); return Tok(JsTokenKind.Gte, ">="); }
                return Tok(JsTokenKind.Gt, ">");

            case '&':
                if (Peek() == '&')
                {
                    Advance();
                    if (Peek() == '=') { Advance(); return Tok(JsTokenKind.AndAssign, "&&="); }
                    return Tok(JsTokenKind.And, "&&");
                }

                if (Peek() == '=') { Advance(); return Tok(JsTokenKind.BitAndAssign, "&="); }
                return Tok(JsTokenKind.BitAnd, "&");

            case '|':
                if (Peek() == '|')
                {
                    Advance();
                    if (Peek() == '=') { Advance(); return Tok(JsTokenKind.OrAssign, "||="); }
                    return Tok(JsTokenKind.Or, "||");
                }

                if (Peek() == '=') { Advance(); return Tok(JsTokenKind.BitOrAssign, "|="); }
                return Tok(JsTokenKind.BitOr, "|");

            case '^':
                if (Peek() == '=') { Advance(); return Tok(JsTokenKind.BitXorAssign, "^="); }
                return Tok(JsTokenKind.BitXor, "^");

            default:
                return Tok(JsTokenKind.Identifier, ch.ToString());
        }

        JsToken Tok(JsTokenKind k, string t) => new(k, t, 0, null, line, col, sawNewline);
    }

    private static bool IsIdentStart(char ch) =>
        char.IsLetter(ch) || ch == '_' || ch == '$';

    private static bool IsIdentPart(char ch) =>
        char.IsLetterOrDigit(ch) || ch == '_' || ch == '$';

    private static bool IsHexDigit(char ch) =>
        char.IsAsciiDigit(ch) || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F');
}
