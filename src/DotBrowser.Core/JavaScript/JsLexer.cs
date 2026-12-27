using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace DotBrowser.Core.JavaScript;

internal enum JsTokenKind : byte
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

internal readonly struct JsToken
{
    private const byte FlagPrecededByNewline = 1;
    private const byte FlagFollowedByArrow = 2;

    public readonly double NumberValue;
    public readonly string Text;
    public readonly string? Extra; // RegexFlags for Regex, RawText for Template*
    public readonly int StartPos;
    public readonly int EndPos;
    public readonly JsTokenKind Kind;
    private readonly byte _flags;

    public bool PrecededByNewline => (_flags & FlagPrecededByNewline) != 0;
    public bool FollowedByArrow => (_flags & FlagFollowedByArrow) != 0;
    public string? RegexFlags => Kind == JsTokenKind.Regex ? Extra : null;
    public string? RawText => Extra;

    public JsToken(
        JsTokenKind kind,
        string text,
        double numberValue,
        string? extra,
        int startPos,
        int endPos,
        bool precededByNewline,
        bool followedByArrow = false)
    {
        Kind = kind;
        Text = text;
        NumberValue = numberValue;
        Extra = extra;
        StartPos = startPos;
        EndPos = endPos;
        _flags = (byte)((precededByNewline ? FlagPrecededByNewline : 0) | (followedByArrow ? FlagFollowedByArrow : 0));
    }

    private JsToken(JsTokenKind kind, string text, double numberValue, string? extra, int startPos, int endPos, byte flags)
    {
        Kind = kind;
        Text = text;
        NumberValue = numberValue;
        Extra = extra;
        StartPos = startPos;
        EndPos = endPos;
        _flags = flags;
    }

    public JsToken WithFollowedByArrow() =>
        new(Kind, Text, NumberValue, Extra, StartPos, EndPos, (byte)(_flags | FlagFollowedByArrow));
}

internal sealed class JsLexer
{
    private static readonly SearchValues<char> TemplateSpecialChars = SearchValues.Create("`$\\\r");

    private readonly string _source;
    private readonly int _startOffset;
    private readonly int _endOffset;
    private int _pos;

    // Per-lexer identifier interning cache (eliminates duplicate string allocations across minified bundles)
    private readonly Dictionary<string, string> _identIntern;

    // Track template literal brace nesting so `}` closes a `${...}` expression
    private readonly Stack<int> _templateBraceDepths = new();
    private int _braceDepth;

    // Track paren/brace context for regex literal vs division disambiguation & O(1) arrow paren tagging
    private readonly Stack<bool> _parenIsControlHeader = new();
    private readonly Stack<int> _parenTokenIndices = new();
    private bool _lastRParenWasControlHeader;
    private readonly Stack<bool> _braceIsBlock = new();
    private bool _lastRBraceWasBlock;

    private JsTokenKind _prevTokenKind = JsTokenKind.Semicolon;

    public JsLexer(string source)
        : this(source ?? string.Empty, 0, (source ?? string.Empty).Length)
    {
    }

    public JsLexer(string source, int startOffset, int endOffset)
    {
        _source = source ?? string.Empty;
        _startOffset = Math.Clamp(startOffset, 0, _source.Length);
        _endOffset = Math.Clamp(endOffset, _startOffset, _source.Length);
        _pos = _startOffset;
        var spanLen = _endOffset - _startOffset;
        _identIntern = new Dictionary<string, string>(spanLen > 4096 ? 256 : 32, StringComparer.Ordinal);
    }

    public List<JsToken> Tokenize()
    {
        var spanLen = _endOffset - _startOffset;
        var tokens = new List<JsToken>(Math.Max(16, spanLen / 4));
        var lastClosedParenIdx = -1;

        while (true)
        {
            var tok = NextToken();
            if (lastClosedParenIdx >= 0)
            {
                if (tok.Kind == JsTokenKind.Arrow && !tok.PrecededByNewline)
                {
                    tokens[lastClosedParenIdx] = tokens[lastClosedParenIdx].WithFollowedByArrow();
                }

                lastClosedParenIdx = -1;
            }

            var tokIdx = tokens.Count;
            tokens.Add(tok);

            if (tok.Kind == JsTokenKind.LParen)
            {
                _parenIsControlHeader.Push(_prevTokenKind is JsTokenKind.If or JsTokenKind.For or JsTokenKind.While);
                _parenTokenIndices.Push(tokIdx);
            }
            else if (tok.Kind == JsTokenKind.RParen)
            {
                _lastRParenWasControlHeader = _parenIsControlHeader.Count > 0 && _parenIsControlHeader.Pop();
                lastClosedParenIdx = _parenTokenIndices.Count > 0 ? _parenTokenIndices.Pop() : -1;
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private char Peek(int offset = 0)
    {
        var idx = _pos + offset;
        return idx >= _startOffset && idx < _endOffset ? _source[idx] : '\0';
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private char Advance() => _source[_pos++];

    private bool SkipWhitespaceAndComments()
    {
        var src = _source;
        var end = _endOffset;
        var pos = _pos;
        var sawNewline = false;

        while (pos < end)
        {
            var ch = src[pos];
            if (ch == ' ' || ch == '\t' || ch == '\r' || ch == '\v' || ch == '\f' || ch == '\uFEFF')
            {
                pos++;
                continue;
            }

            if (ch == '\n' || ch == '\u2028' || ch == '\u2029')
            {
                sawNewline = true;
                pos++;
                continue;
            }

            if (ch == '/' && pos + 1 < end)
            {
                var next = src[pos + 1];
                if (next == '/')
                {
                    pos += 2;
                    var nlIdx = src.AsSpan(pos, end - pos).IndexOfAny('\n', '\r');
                    pos = nlIdx >= 0 ? pos + nlIdx : end;
                    continue;
                }

                if (next == '*')
                {
                    pos += 2;
                    var closeIdx = src.AsSpan(pos, end - pos).IndexOf("*/", StringComparison.Ordinal);
                    if (closeIdx >= 0)
                    {
                        if (!sawNewline && src.AsSpan(pos, closeIdx).IndexOf('\n') >= 0)
                        {
                            sawNewline = true;
                        }

                        pos += closeIdx + 2;
                    }
                    else
                    {
                        pos = end;
                    }

                    continue;
                }
            }

            // HTML comment <!--
            if (ch == '<' && pos + 3 < end && src[pos + 1] == '!' && src[pos + 2] == '-' && src[pos + 3] == '-')
            {
                pos += 4;
                var nlIdx = src.AsSpan(pos, end - pos).IndexOfAny('\n', '\r');
                pos = nlIdx >= 0 ? pos + nlIdx : end;
                continue;
            }

            // HTML close comment --> at start of line
            if ((sawNewline || pos == _startOffset) && ch == '-' && pos + 2 < end && src[pos + 1] == '-' && src[pos + 2] == '>')
            {
                pos += 3;
                var nlIdx = src.AsSpan(pos, end - pos).IndexOfAny('\n', '\r');
                pos = nlIdx >= 0 ? pos + nlIdx : end;
                continue;
            }

            // Hashbang #! at very start of script
            if (pos == _startOffset && ch == '#' && pos + 1 < end && src[pos + 1] == '!')
            {
                pos += 2;
                var nlIdx = src.AsSpan(pos, end - pos).IndexOf('\n');
                pos = nlIdx >= 0 ? pos + nlIdx : end;
                continue;
            }

            break;
        }

        _pos = pos;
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
        var startPos = _pos;

        if (startPos >= _endOffset)
        {
            return new JsToken(JsTokenKind.Eof, string.Empty, 0, null, startPos, startPos, sawNewline);
        }

        var ch = _source[startPos];

        // Check closing brace of template expression
        if (ch == '}' && _templateBraceDepths.Count > 0 && _braceDepth == _templateBraceDepths.Peek())
        {
            _templateBraceDepths.Pop();
            _pos++; // consume '}'
            return ReadTemplatePart(isHead: false, startPos, sawNewline);
        }

        // Template literal start
        if (ch == '`')
        {
            _pos++; // consume '`'
            return ReadTemplatePart(isHead: true, startPos, sawNewline);
        }

        // String literal
        if (ch == '"' || ch == '\'')
        {
            return ReadString(startPos, sawNewline);
        }

        // Number literal
        if (char.IsAsciiDigit(ch) || (ch == '.' && startPos + 1 < _endOffset && char.IsAsciiDigit(_source[startPos + 1])))
        {
            return ReadNumber(startPos, sawNewline);
        }

        // Identifier or keyword (ASCII fast path first)
        if (IsIdentStart(ch))
        {
            return ReadIdentifier(startPos, sawNewline);
        }

        // Private class identifier (#field)
        if (ch == '#' && startPos + 1 < _endOffset && IsIdentStart(_source[startPos + 1]))
        {
            var p = startPos + 2;
            while (p < _endOffset && IsIdentPart(_source[p]))
            {
                p++;
            }

            _pos = p;
            var text = InternSpan(_source.AsSpan(startPos, p - startPos));
            return new JsToken(JsTokenKind.Identifier, text, 0, null, startPos, p, sawNewline);
        }

        // Regex literal vs division
        if (ch == '/' && CanStartRegex())
        {
            return ReadRegex(startPos, sawNewline);
        }

        // Punctuators & operators
        return ReadOperator(startPos, sawNewline);
    }

    private JsToken ReadTemplatePart(bool isHead, int startPos, bool sawNewline)
    {
        var contentStart = _pos;
        var span = _source.AsSpan(contentStart, _endOffset - contentStart);

        // Fast path: no escapes, no \r, and no '$' before closing '`' or '${'
        var scanPos = 0;
        while (scanPos < span.Length)
        {
            var rel = span.Slice(scanPos).IndexOfAny(TemplateSpecialChars);
            if (rel < 0)
            {
                _pos = _endOffset;
                var unterm = _source.Substring(contentStart, _endOffset - contentStart);
                return new JsToken(isHead ? JsTokenKind.TemplateNoSub : JsTokenKind.TemplateTail, unterm, 0, unterm, startPos, _pos, sawNewline);
            }

            var hitIdx = scanPos + rel;
            var hit = span[hitIdx];
            if (hit == '`')
            {
                var str = hitIdx == 0 ? string.Empty : _source.Substring(contentStart, hitIdx);
                _pos = contentStart + hitIdx + 1;
                var kind = isHead ? JsTokenKind.TemplateNoSub : JsTokenKind.TemplateTail;
                return new JsToken(kind, str, 0, str, startPos, _pos, sawNewline);
            }

            if (hit == '$')
            {
                if (hitIdx + 1 < span.Length && span[hitIdx + 1] == '{')
                {
                    var str = hitIdx == 0 ? string.Empty : _source.Substring(contentStart, hitIdx);
                    _pos = contentStart + hitIdx + 2;
                    _templateBraceDepths.Push(_braceDepth);
                    var kind = isHead ? JsTokenKind.TemplateHead : JsTokenKind.TemplateMiddle;
                    return new JsToken(kind, str, 0, str, startPos, _pos, sawNewline);
                }

                scanPos = hitIdx + 1;
                continue;
            }

            // Encountered '\\' or '\r': fall through to StringBuilder path starting at hitIdx
            break;
        }

        // Slow path with escapes / CR normalization
        var sb = new StringBuilder(32);
        var rawSb = new StringBuilder(32);
        if (scanPos > 0)
        {
            var prefix = _source.AsSpan(contentStart, scanPos);
            sb.Append(prefix);
            rawSb.Append(prefix);
            _pos = contentStart + scanPos;
        }

        while (_pos < _endOffset)
        {
            var ch = _source[_pos];
            if (ch == '`')
            {
                _pos++;
                var kind = isHead ? JsTokenKind.TemplateNoSub : JsTokenKind.TemplateTail;
                return new JsToken(kind, sb.ToString(), 0, rawSb.ToString(), startPos, _pos, sawNewline);
            }

            if (ch == '$' && _pos + 1 < _endOffset && _source[_pos + 1] == '{')
            {
                _pos += 2;
                _templateBraceDepths.Push(_braceDepth);
                var kind = isHead ? JsTokenKind.TemplateHead : JsTokenKind.TemplateMiddle;
                return new JsToken(kind, sb.ToString(), 0, rawSb.ToString(), startPos, _pos, sawNewline);
            }

            if (ch == '\\')
            {
                var escStart = _pos;
                _pos++;
                if (_pos < _endOffset && (_source[_pos] == '\n' || _source[_pos] == '\r'))
                {
                    if (_source[_pos++] == '\r' && _pos < _endOffset && _source[_pos] == '\n')
                    {
                        _pos++;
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
                _pos++;
                if (_pos < _endOffset && _source[_pos] == '\n')
                {
                    _pos++;
                }

                sb.Append('\n');
                rawSb.Append('\n');
                continue;
            }

            var c = _source[_pos++];
            sb.Append(c);
            rawSb.Append(c);
        }

        return new JsToken(
            isHead ? JsTokenKind.TemplateNoSub : JsTokenKind.TemplateTail,
            sb.ToString(),
            0,
            rawSb.ToString(),
            startPos,
            _pos,
            sawNewline);
    }

    private JsToken ReadString(int startPos, bool sawNewline)
    {
        var quote = _source[_pos++];
        var contentStart = _pos;
        var rest = _source.AsSpan(contentStart, _endOffset - contentStart);
        var idx = rest.IndexOfAny(quote, '\\');
        if (idx >= 0 && rest[idx] == quote)
        {
            _pos = contentStart + idx + 1;
            var str = idx == 0 ? string.Empty : _source.Substring(contentStart, idx);
            return new JsToken(JsTokenKind.String, str, 0, null, startPos, _pos, sawNewline);
        }

        if (idx < 0)
        {
            _pos = _endOffset;
            return new JsToken(JsTokenKind.String, _source.Substring(contentStart, _endOffset - contentStart), 0, null, startPos, _pos, sawNewline);
        }

        // Contains escape character: seed StringBuilder with clean prefix
        var sb = new StringBuilder(idx + 16);
        if (idx > 0)
        {
            sb.Append(rest.Slice(0, idx));
        }

        _pos = contentStart + idx;
        while (_pos < _endOffset)
        {
            var ch = _source[_pos++];
            if (ch == quote)
            {
                return new JsToken(JsTokenKind.String, sb.ToString(), 0, null, startPos, _pos, sawNewline);
            }

            if (ch == '\\')
            {
                if (_pos < _endOffset && (_source[_pos] == '\n' || _source[_pos] == '\r'))
                {
                    if (_source[_pos++] == '\r' && _pos < _endOffset && _source[_pos] == '\n')
                    {
                        _pos++;
                    }

                    continue;
                }

                sb.Append(ReadEscapeChar());
                continue;
            }

            sb.Append(ch);
        }

        return new JsToken(JsTokenKind.String, sb.ToString(), 0, null, startPos, _pos, sawNewline);
    }

    private string ReadEscapeChar()
    {
        if (_pos >= _endOffset)
        {
            return string.Empty;
        }

        var ch = _source[_pos++];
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
        var start = _pos;
        var avail = Math.Min(count, _endOffset - start);
        _pos = start + avail;
        var span = _source.AsSpan(start, avail);
        return int.TryParse(span, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)
            ? ((char)code).ToString()
            : span.ToString();
    }

    private string ReadUnicodeEscape()
    {
        if (_pos < _endOffset && _source[_pos] == '{')
        {
            _pos++;
            var start = _pos;
            while (_pos < _endOffset && _source[_pos] != '}')
            {
                _pos++;
            }

            var span = _source.AsSpan(start, _pos - start);
            if (_pos < _endOffset && _source[_pos] == '}')
            {
                _pos++;
            }

            if (int.TryParse(span, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var cp))
            {
                if (cp >= 0 && cp <= 0xFFFF) return ((char)cp).ToString();
                if (cp > 0xFFFF && cp <= 0x10FFFF) return char.ConvertFromUtf32(cp);
            }

            return string.Empty;
        }

        return ReadHexEscape(4);
    }

    private JsToken ReadNumber(int startPos, bool sawNewline)
    {
        var src = _source;
        var end = _endOffset;
        var pos = startPos;

        // Hex / binary / octal literals
        if (src[pos] == '0' && pos + 1 < end && (src[pos + 1] is 'x' or 'X' or 'b' or 'B' or 'o' or 'O'))
        {
            var radixChar = src[pos + 1];
            pos += 2;
            var hasSep = false;
            var digitStart = pos;
            while (pos < end)
            {
                var c = src[pos];
                if (IsHexDigit(c))
                {
                    pos++;
                }
                else if (c == '_')
                {
                    hasSep = true;
                    pos++;
                }
                else
                {
                    break;
                }
            }

            if (pos < end && src[pos] == 'n')
            {
                pos++;
            }

            _pos = pos;
            var numSlice = !hasSep
                ? src.AsSpan(startPos, pos - startPos - (src[pos - 1] == 'n' ? 1 : 0))
                : StripUnderscores(src.AsSpan(startPos, pos - startPos - (src[pos - 1] == 'n' ? 1 : 0)));
            var val = ParseRadixNumber(radixChar, numSlice.Slice(2));
            return new JsToken(JsTokenKind.Number, string.Empty, val, null, startPos, pos, sawNewline);
        }

        // Fast path: plain decimal integer (zero StringBuilder, zero string, zero double.TryParse)
        long intAcc = 0;
        var digits = 0;
        var hasSeparator = false;
        while (pos < end)
        {
            var c = src[pos];
            if ((uint)(c - '0') <= 9u)
            {
                if (digits < 15)
                {
                    intAcc = intAcc * 10 + (c - '0');
                }

                digits++;
                pos++;
            }
            else if (c == '_')
            {
                hasSeparator = true;
                pos++;
            }
            else
            {
                break;
            }
        }

        var isFloat = false;
        if (pos < end && src[pos] == '.')
        {
            isFloat = true;
            pos++;
            while (pos < end)
            {
                var c = src[pos];
                if ((uint)(c - '0') <= 9u)
                {
                    pos++;
                }
                else if (c == '_')
                {
                    hasSeparator = true;
                    pos++;
                }
                else
                {
                    break;
                }
            }
        }

        if (pos < end && (src[pos] == 'e' || src[pos] == 'E'))
        {
            isFloat = true;
            pos++;
            if (pos < end && (src[pos] == '+' || src[pos] == '-'))
            {
                pos++;
            }

            while (pos < end)
            {
                var c = src[pos];
                if ((uint)(c - '0') <= 9u)
                {
                    pos++;
                }
                else if (c == '_')
                {
                    hasSeparator = true;
                    pos++;
                }
                else
                {
                    break;
                }
            }
        }

        var numEnd = pos;
        if (pos < end && src[pos] == 'n')
        {
            pos++;
        }

        _pos = pos;

        if (!isFloat && digits > 0 && digits <= 15)
        {
            return new JsToken(JsTokenKind.Number, string.Empty, (double)intAcc, null, startPos, pos, sawNewline);
        }

        var span = hasSeparator
            ? StripUnderscores(src.AsSpan(startPos, numEnd - startPos))
            : src.AsSpan(startPos, numEnd - startPos);
        double.TryParse(span, NumberStyles.Float, CultureInfo.InvariantCulture, out var numVal);
        return new JsToken(JsTokenKind.Number, string.Empty, numVal, null, startPos, pos, sawNewline);
    }

    private static ReadOnlySpan<char> StripUnderscores(ReadOnlySpan<char> span)
    {
        var sb = new StringBuilder(span.Length);
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] != '_') sb.Append(span[i]);
        }

        return sb.ToString().AsSpan();
    }

    private static double ParseRadixNumber(char radixChar, ReadOnlySpan<char> digits)
    {
        if (digits.IsEmpty) return double.NaN;
        if (radixChar is 'x' or 'X')
        {
            if (long.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex))
            {
                return hex;
            }

            double acc = 0;
            for (var i = 0; i < digits.Length; i++)
            {
                var c = digits[i];
                var d = c <= '9' ? c - '0' : (c <= 'F' ? c - 'A' + 10 : c - 'a' + 10);
                if ((uint)d >= 16u) return double.NaN;
                acc = acc * 16 + d;
            }

            return acc;
        }

        var radix = radixChar is 'b' or 'B' ? 2 : 8;
        double acc2 = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var d = digits[i] - '0';
            if ((uint)d >= (uint)radix) return double.NaN;
            acc2 = acc2 * radix + d;
        }

        return acc2;
    }

    private JsToken ReadRegex(int startPos, bool sawNewline)
    {
        var src = _source;
        var end = _endOffset;
        var pos = startPos + 1; // skip opening '/'
        var patStart = pos;
        var inCharClass = false;
        while (pos < end)
        {
            var ch = src[pos++];
            if (ch == '\\' && pos < end)
            {
                pos++;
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
        }

        var patEnd = (pos > patStart && src[pos - 1] == '/') ? pos - 1 : pos;
        var flagStart = pos;
        while (pos < end && char.IsAsciiLetter(src[pos]))
        {
            pos++;
        }

        _pos = pos;
        var pattern = src.Substring(patStart, patEnd - patStart);
        var flags = pos > flagStart ? InternSpan(src.AsSpan(flagStart, pos - flagStart)) : string.Empty;
        return new JsToken(JsTokenKind.Regex, pattern, 0, flags, startPos, pos, sawNewline);
    }

    private JsToken ReadIdentifier(int startPos, bool sawNewline)
    {
        var src = _source;
        var end = _endOffset;
        var pos = startPos + 1;
        while (pos < end && IsIdentPart(src[pos]))
        {
            pos++;
        }

        _pos = pos;
        var span = src.AsSpan(startPos, pos - startPos);

        // Match keywords directly on ReadOnlySpan<char> (zero allocation!)
        JsTokenKind kind;
        string text;
        switch (span.Length)
        {
            case 2:
                if (span.SequenceEqual("if")) { kind = JsTokenKind.If; text = "if"; }
                else if (span.SequenceEqual("in")) { kind = JsTokenKind.In; text = "in"; }
                else if (span.SequenceEqual("do")) { kind = JsTokenKind.Do; text = "do"; }
                else if (span.SequenceEqual("of")) { kind = JsTokenKind.Of; text = "of"; }
                else { kind = JsTokenKind.Identifier; text = InternSpan(span); }
                break;
            case 3:
                if (span.SequenceEqual("var")) { kind = JsTokenKind.Var; text = "var"; }
                else if (span.SequenceEqual("let")) { kind = JsTokenKind.Let; text = "let"; }
                else if (span.SequenceEqual("for")) { kind = JsTokenKind.For; text = "for"; }
                else if (span.SequenceEqual("new")) { kind = JsTokenKind.New; text = "new"; }
                else if (span.SequenceEqual("try")) { kind = JsTokenKind.Try; text = "try"; }
                else { kind = JsTokenKind.Identifier; text = InternSpan(span); }
                break;
            case 4:
                if (span.SequenceEqual("this")) { kind = JsTokenKind.This; text = "this"; }
                else if (span.SequenceEqual("true")) { kind = JsTokenKind.True; text = "true"; }
                else if (span.SequenceEqual("null")) { kind = JsTokenKind.Null; text = "null"; }
                else if (span.SequenceEqual("else")) { kind = JsTokenKind.Else; text = "else"; }
                else if (span.SequenceEqual("case")) { kind = JsTokenKind.Case; text = "case"; }
                else if (span.SequenceEqual("void")) { kind = JsTokenKind.Void; text = "void"; }
                else { kind = JsTokenKind.Identifier; text = InternSpan(span); }
                break;
            case 5:
                if (span.SequenceEqual("const")) { kind = JsTokenKind.Const; text = "const"; }
                else if (span.SequenceEqual("false")) { kind = JsTokenKind.False; text = "false"; }
                else if (span.SequenceEqual("throw")) { kind = JsTokenKind.Throw; text = "throw"; }
                else if (span.SequenceEqual("catch")) { kind = JsTokenKind.Catch; text = "catch"; }
                else if (span.SequenceEqual("break")) { kind = JsTokenKind.Break; text = "break"; }
                else if (span.SequenceEqual("while")) { kind = JsTokenKind.While; text = "while"; }
                else if (span.SequenceEqual("class")) { kind = JsTokenKind.Class; text = "class"; }
                else if (span.SequenceEqual("super")) { kind = JsTokenKind.Super; text = "super"; }
                else if (span.SequenceEqual("async")) { kind = JsTokenKind.Async; text = "async"; }
                else if (span.SequenceEqual("await")) { kind = JsTokenKind.Await; text = "await"; }
                else if (span.SequenceEqual("yield")) { kind = JsTokenKind.Yield; text = "yield"; }
                else { kind = JsTokenKind.Identifier; text = InternSpan(span); }
                break;
            case 6:
                if (span.SequenceEqual("return")) { kind = JsTokenKind.Return; text = "return"; }
                else if (span.SequenceEqual("typeof")) { kind = JsTokenKind.Typeof; text = "typeof"; }
                else if (span.SequenceEqual("switch")) { kind = JsTokenKind.Switch; text = "switch"; }
                else if (span.SequenceEqual("delete")) { kind = JsTokenKind.Delete; text = "delete"; }
                else if (span.SequenceEqual("static")) { kind = JsTokenKind.Static; text = "static"; }
                else if (span.SequenceEqual("import")) { kind = JsTokenKind.Import; text = "import"; }
                else { kind = JsTokenKind.Identifier; text = InternSpan(span); }
                break;
            case 7:
                if (span.SequenceEqual("default")) { kind = JsTokenKind.Default; text = "default"; }
                else if (span.SequenceEqual("finally")) { kind = JsTokenKind.Finally; text = "finally"; }
                else if (span.SequenceEqual("extends")) { kind = JsTokenKind.Extends; text = "extends"; }
                else { kind = JsTokenKind.Identifier; text = InternSpan(span); }
                break;
            case 8:
                if (span.SequenceEqual("function")) { kind = JsTokenKind.Function; text = "function"; }
                else if (span.SequenceEqual("continue")) { kind = JsTokenKind.Continue; text = "continue"; }
                else { kind = JsTokenKind.Identifier; text = InternSpan(span); }
                break;
            case 10:
                if (span.SequenceEqual("instanceof")) { kind = JsTokenKind.Instanceof; text = "instanceof"; }
                else { kind = JsTokenKind.Identifier; text = InternSpan(span); }
                break;
            default:
                kind = JsTokenKind.Identifier;
                text = InternSpan(span);
                break;
        }

        return new JsToken(kind, text, 0, null, startPos, pos, sawNewline);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private string InternSpan(ReadOnlySpan<char> span)
    {
        var lookup = _identIntern.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(span, out var existing))
        {
            return existing;
        }

        var str = span.ToString();
        if (_identIntern.Count < 16384)
        {
            _identIntern[str] = str;
        }

        return str;
    }

    private JsToken ReadOperator(int startPos, bool sawNewline)
    {
        var ch = _source[_pos++];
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
                    _pos += 2;
                    return Tok(JsTokenKind.Spread, "...");
                }

                return Tok(JsTokenKind.Dot, ".");

            case '?':
                if (Peek() == '?')
                {
                    _pos++;
                    if (Peek() == '=')
                    {
                        _pos++;
                        return Tok(JsTokenKind.NullishAssign, "??=");
                    }

                    return Tok(JsTokenKind.Nullish, "??");
                }

                if (Peek() == '.' && !char.IsAsciiDigit(Peek(1)))
                {
                    _pos++;
                    return Tok(JsTokenKind.OptionalChain, "?.");
                }

                return Tok(JsTokenKind.Question, "?");

            case '+':
                if (Peek() == '+') { _pos++; return Tok(JsTokenKind.PlusPlus, "++"); }
                if (Peek() == '=') { _pos++; return Tok(JsTokenKind.PlusAssign, "+="); }
                return Tok(JsTokenKind.Plus, "+");

            case '-':
                if (Peek() == '-') { _pos++; return Tok(JsTokenKind.MinusMinus, "--"); }
                if (Peek() == '=') { _pos++; return Tok(JsTokenKind.MinusAssign, "-="); }
                return Tok(JsTokenKind.Minus, "-");

            case '*':
                if (Peek() == '*')
                {
                    _pos++;
                    if (Peek() == '=') { _pos++; return Tok(JsTokenKind.StarStarAssign, "**="); }
                    return Tok(JsTokenKind.StarStar, "**");
                }

                if (Peek() == '=') { _pos++; return Tok(JsTokenKind.StarAssign, "*="); }
                return Tok(JsTokenKind.Star, "*");

            case '/':
                if (Peek() == '=') { _pos++; return Tok(JsTokenKind.SlashAssign, "/="); }
                return Tok(JsTokenKind.Slash, "/");

            case '%':
                if (Peek() == '=') { _pos++; return Tok(JsTokenKind.PercentAssign, "%="); }
                return Tok(JsTokenKind.Percent, "%");

            case '=':
                if (Peek() == '>') { _pos++; return Tok(JsTokenKind.Arrow, "=>"); }
                if (Peek() == '=')
                {
                    _pos++;
                    if (Peek() == '=') { _pos++; return Tok(JsTokenKind.StrictEq, "==="); }
                    return Tok(JsTokenKind.Eq, "==");
                }

                return Tok(JsTokenKind.Assign, "=");

            case '!':
                if (Peek() == '=')
                {
                    _pos++;
                    if (Peek() == '=') { _pos++; return Tok(JsTokenKind.StrictNeq, "!=="); }
                    return Tok(JsTokenKind.Neq, "!=");
                }

                return Tok(JsTokenKind.Bang, "!");

            case '<':
                if (Peek() == '<')
                {
                    _pos++;
                    if (Peek() == '=') { _pos++; return Tok(JsTokenKind.ShlAssign, "<<="); }
                    return Tok(JsTokenKind.Shl, "<<");
                }

                if (Peek() == '=') { _pos++; return Tok(JsTokenKind.Lte, "<="); }
                return Tok(JsTokenKind.Lt, "<");

            case '>':
                if (Peek() == '>')
                {
                    _pos++;
                    if (Peek() == '>')
                    {
                        _pos++;
                        if (Peek() == '=') { _pos++; return Tok(JsTokenKind.UShrAssign, ">>>="); }
                        return Tok(JsTokenKind.UShr, ">>>");
                    }

                    if (Peek() == '=') { _pos++; return Tok(JsTokenKind.ShrAssign, ">>="); }
                    return Tok(JsTokenKind.Shr, ">>");
                }

                if (Peek() == '=') { _pos++; return Tok(JsTokenKind.Gte, ">="); }
                return Tok(JsTokenKind.Gt, ">");

            case '&':
                if (Peek() == '&')
                {
                    _pos++;
                    if (Peek() == '=') { _pos++; return Tok(JsTokenKind.AndAssign, "&&="); }
                    return Tok(JsTokenKind.And, "&&");
                }

                if (Peek() == '=') { _pos++; return Tok(JsTokenKind.BitAndAssign, "&="); }
                return Tok(JsTokenKind.BitAnd, "&");

            case '|':
                if (Peek() == '|')
                {
                    _pos++;
                    if (Peek() == '=') { _pos++; return Tok(JsTokenKind.OrAssign, "||="); }
                    return Tok(JsTokenKind.Or, "||");
                }

                if (Peek() == '=') { _pos++; return Tok(JsTokenKind.BitOrAssign, "|="); }
                return Tok(JsTokenKind.BitOr, "|");

            case '^':
                if (Peek() == '=') { _pos++; return Tok(JsTokenKind.BitXorAssign, "^="); }
                return Tok(JsTokenKind.BitXor, "^");

            default:
                return Tok(JsTokenKind.Identifier, ch.ToString());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        JsToken Tok(JsTokenKind k, string t) => new(k, t, 0, null, startPos, _pos, sawNewline);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsIdentStart(char ch) =>
        (uint)(ch - 'a') <= 25u || (uint)(ch - 'A') <= 25u || ch == '_' || ch == '$' || (ch >= 128 && char.IsLetter(ch));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsIdentPart(char ch) =>
        (uint)(ch - 'a') <= 25u || (uint)(ch - 'A') <= 25u || (uint)(ch - '0') <= 9u || ch == '_' || ch == '$' || (ch >= 128 && char.IsLetterOrDigit(ch));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsHexDigit(char ch) =>
        (uint)(ch - '0') <= 9u || (uint)(ch - 'a') <= 5u || (uint)(ch - 'A') <= 5u;
}
