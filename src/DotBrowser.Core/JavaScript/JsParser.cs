using System.Buffers;
using System.Text;
using System.Text.Json;

namespace DotBrowser.Core.JavaScript;

internal readonly record struct JsSourceSlice(string Source, int StartPos, int EndPos, bool IsMethod = false);

internal enum JsVarKind
{
    Var,
    Let,
    Const,
}

internal enum JsPropKind
{
    Init,
    Get,
    Set,
    Method,
}

// ---------- Patterns (for declarations, params, destructuring) ----------

internal abstract record JsPattern;
internal sealed record JsIdentPattern(string Name) : JsPattern;
internal sealed record JsDefaultPattern(JsPattern Pattern, JsExpr DefaultValue) : JsPattern;
internal sealed record JsArrayPattern(IReadOnlyList<JsPattern?> Elements, JsPattern? Rest) : JsPattern;
internal sealed record JsObjectPatternProp(string Key, JsExpr? ComputedKey, JsPattern Target) ;
internal sealed record JsObjectPattern(IReadOnlyList<JsObjectPatternProp> Properties, string? RestName) : JsPattern;

internal sealed record JsParam(JsPattern Pattern, JsExpr? DefaultValue, bool IsRest);

// ---------- Statements ----------

internal abstract record JsStmt;
internal sealed record JsEmptyStmt : JsStmt;
internal sealed record JsBlockStmt(IReadOnlyList<JsStmt> Statements) : JsStmt;
internal sealed record JsExprStmt(JsExpr Expression) : JsStmt;
internal sealed record JsVarDeclarator(JsPattern Pattern, JsExpr? Init);
internal sealed record JsVarDeclStmt(JsVarKind Kind, IReadOnlyList<JsVarDeclarator> Declarators) : JsStmt;
internal sealed record JsFunctionDeclStmt(string Name, IReadOnlyList<JsParam> Params, IReadOnlyList<JsStmt> Body, bool IsAsync, bool IsGenerator = false, JsSourceSlice? SourceSlice = null) : JsStmt;
internal sealed record JsClassMember(string Key, JsExpr? ComputedKey, JsPropKind Kind, bool IsStatic, JsFunctionExpr? Method, JsExpr? FieldInit, bool IsStaticBlock = false, IReadOnlyList<JsStmt>? StaticBlockBody = null);
internal sealed record JsClassDeclStmt(string Name, JsExpr? SuperClass, IReadOnlyList<JsClassMember> Members) : JsStmt;
internal sealed record JsIfStmt(JsExpr Test, JsStmt Consequent, JsStmt? Alternate) : JsStmt;
internal sealed record JsWhileStmt(JsExpr Test, JsStmt Body) : JsStmt;
internal sealed record JsDoWhileStmt(JsStmt Body, JsExpr Test) : JsStmt;
internal sealed record JsForStmt(JsStmt? Init, JsExpr? Test, JsExpr? Update, JsStmt Body) : JsStmt;
internal sealed record JsForInStmt(JsVarKind? VarKind, JsPattern Left, JsExpr? LeftExpr, JsExpr Right, JsStmt Body) : JsStmt;
internal sealed record JsForOfStmt(JsVarKind? VarKind, JsPattern Left, JsExpr? LeftExpr, JsExpr Right, JsStmt Body, bool IsAwait = false) : JsStmt;
internal sealed record JsSwitchCase(JsExpr? Test, IReadOnlyList<JsStmt> Consequent);
internal sealed record JsSwitchStmt(JsExpr Discriminant, IReadOnlyList<JsSwitchCase> Cases) : JsStmt;
internal sealed record JsBreakStmt(string? Label) : JsStmt;
internal sealed record JsContinueStmt(string? Label) : JsStmt;
internal sealed record JsLabeledStmt(string Label, JsStmt Body) : JsStmt;
internal sealed record JsReturnStmt(JsExpr? Argument) : JsStmt;
internal sealed record JsThrowStmt(JsExpr Argument) : JsStmt;
internal sealed record JsTryStmt(IReadOnlyList<JsStmt> Block, JsPattern? CatchParam, IReadOnlyList<JsStmt>? CatchBlock, IReadOnlyList<JsStmt>? FinallyBlock) : JsStmt;

// ---------- Expressions ----------

internal abstract record JsExpr;
internal sealed record JsLiteralExpr(JsValue Value) : JsExpr;
internal sealed record JsJsonLiteralExpr(string RawJson) : JsExpr;
internal sealed record JsRegexExpr(string Pattern, string Flags) : JsExpr;
internal sealed record JsIdentExpr(string Name) : JsExpr;
internal sealed record JsThisExpr : JsExpr;
internal sealed record JsSuperExpr : JsExpr;
internal sealed record JsTemplateExpr(IReadOnlyList<string> Quasis, IReadOnlyList<JsExpr> Expressions) : JsExpr;
internal sealed record JsSpreadExpr(JsExpr Argument) : JsExpr;
internal sealed record JsArrayExpr(IReadOnlyList<JsExpr?> Elements) : JsExpr;
internal sealed record JsObjectProp(string? Key, JsExpr? ComputedKey, JsExpr Value, JsPropKind Kind, bool IsSpread);
internal sealed record JsObjectExpr(IReadOnlyList<JsObjectProp> Properties) : JsExpr;
internal sealed record JsFunctionExpr(string? Name, IReadOnlyList<JsParam> Params, IReadOnlyList<JsStmt> Body, bool IsArrow, bool IsAsync, JsExpr? ExpressionBody = null, bool IsGenerator = false, JsSourceSlice? SourceSlice = null) : JsExpr;
internal sealed record JsClassExpr(string? Name, JsExpr? SuperClass, IReadOnlyList<JsClassMember> Members) : JsExpr;
internal sealed record JsUnaryExpr(string Op, JsExpr Argument, bool Prefix) : JsExpr;
internal sealed record JsBinaryExpr(string Op, JsExpr Left, JsExpr Right) : JsExpr;
internal sealed record JsLogicalExpr(string Op, JsExpr Left, JsExpr Right) : JsExpr;
internal sealed record JsConditionalExpr(JsExpr Test, JsExpr Consequent, JsExpr Alternate) : JsExpr;
internal sealed record JsAssignExpr(string Op, JsExpr Left, JsExpr Right) : JsExpr;
internal sealed record JsSequenceExpr(IReadOnlyList<JsExpr> Expressions) : JsExpr;
internal sealed record JsMemberExpr(JsExpr Object, JsExpr Property, bool Computed, bool Optional) : JsExpr;
internal sealed record JsCallExpr(JsExpr Callee, IReadOnlyList<JsExpr> Arguments, bool Optional) : JsExpr;
internal sealed record JsNewExpr(JsExpr Callee, IReadOnlyList<JsExpr> Arguments) : JsExpr;
internal sealed record JsAwaitExpr(JsExpr Argument) : JsExpr;
internal sealed record JsYieldExpr(JsExpr? Argument, bool Delegate = false) : JsExpr;
internal sealed record JsDynamicImportExpr(JsExpr Specifier) : JsExpr;
internal sealed record JsImportMetaExpr : JsExpr;

internal sealed class JsParser
{
    private readonly string _source;
    private readonly List<JsToken> _tokens;
    private readonly List<JsStmt>? _fastProgram;
    private int _pos;
    private int _generatorDepth;

    public JsParser(string source)
    {
        _source = source ?? string.Empty;
        if (_source.Length >= 4096 && TryParseJsonScriptFastPath(_source, out var fastProgram))
        {
            _fastProgram = fastProgram;
            _tokens = [];
            return;
        }

        var lexer = new JsLexer(_source);
        _tokens = lexer.Tokenize();
    }

    private JsParser(string source, int startPos, int endPos)
    {
        _source = source;
        var lexer = new JsLexer(source, startPos, endPos);
        _tokens = lexer.Tokenize();
    }

    internal static (IReadOnlyList<JsParam> Params, IReadOnlyList<JsStmt> Body, JsExpr? ExpressionBody) ParseLazyFunction(
        JsSourceSlice slice,
        bool isArrow,
        bool isAsync,
        bool isGenerator)
    {
        var parser = new JsParser(slice.Source, slice.StartPos, slice.EndPos);
        if (slice.IsMethod)
        {
            var parameters = parser.ParseParameterList();
            if (isGenerator) parser._generatorDepth++;
            var body = parser.ParseBlock();
            return (parameters, body, null);
        }

        if (isArrow)
        {
            var expr = parser.ParseAssignmentExpr();
            if (expr is JsFunctionExpr arrow)
            {
                return (arrow.Params, arrow.Body, arrow.ExpressionBody);
            }
        }

        if (parser.Check(JsTokenKind.Async))
        {
            parser.Advance();
        }

        var fnExpr = parser.ParseFunctionExpr(isAsync);
        return (fnExpr.Params, fnExpr.Body, fnExpr.ExpressionBody);
    }

    private static bool TryParseJsonScriptFastPath(string source, out List<JsStmt>? program)
    {
        program = null;
        var span = source.AsSpan();
        var len = span.Length;
        var i = 0;

        // Skip leading whitespace and BOM
        while (i < len && (span[i] == ' ' || span[i] == '\t' || span[i] == '\r' || span[i] == '\n' || span[i] == '\uFEFF'))
        {
            i++;
        }

        if (i >= len)
        {
            return false;
        }

        // Optional var / let / const keyword
        JsVarKind? varKind = null;
        if (len - i > 4 && span.Slice(i, 3).SequenceEqual("var") && char.IsWhiteSpace(span[i + 3]))
        {
            varKind = JsVarKind.Var;
            i += 4;
        }
        else if (len - i > 4 && span.Slice(i, 3).SequenceEqual("let") && char.IsWhiteSpace(span[i + 3]))
        {
            varKind = JsVarKind.Let;
            i += 4;
        }
        else if (len - i > 6 && span.Slice(i, 5).SequenceEqual("const") && char.IsWhiteSpace(span[i + 5]))
        {
            varKind = JsVarKind.Const;
            i += 6;
        }

        while (i < len && char.IsWhiteSpace(span[i]))
        {
            i++;
        }

        // Parse simple identifier or member chain: ident(.prop)*
        if (i >= len || !IsFastIdentStart(span[i]))
        {
            return false;
        }

        var identStart = i;
        i++;
        while (i < len && IsFastIdentPart(span[i]))
        {
            i++;
        }

        var rootName = source.Substring(identStart, i - identStart);
        JsExpr lhs = new JsIdentExpr(rootName);

        if (!varKind.HasValue)
        {
            while (true)
            {
                while (i < len && (span[i] == ' ' || span[i] == '\t')) i++;
                if (i < len && span[i] == '.')
                {
                    i++;
                    while (i < len && (span[i] == ' ' || span[i] == '\t')) i++;
                    if (i >= len || !IsFastIdentStart(span[i]))
                    {
                        return false;
                    }

                    var pStart = i;
                    i++;
                    while (i < len && IsFastIdentPart(span[i])) i++;
                    var propName = source.Substring(pStart, i - pStart);
                    lhs = new JsMemberExpr(lhs, new JsLiteralExpr(JsValue.FromString(propName)), Computed: false, Optional: false);
                }
                else
                {
                    break;
                }
            }
        }

        while (i < len && char.IsWhiteSpace(span[i])) i++;
        if (i >= len || span[i] != '=')
        {
            return false;
        }

        i++; // consume '='
        while (i < len && char.IsWhiteSpace(span[i])) i++;
        if (i >= len || (span[i] != '{' && span[i] != '['))
        {
            return false;
        }

        var jsonStart = i;

        // Trim trailing whitespace and optional single semicolon
        var end = len;
        while (end > jsonStart && char.IsWhiteSpace(span[end - 1])) end--;
        if (end > jsonStart && span[end - 1] == ';')
        {
            end--;
            while (end > jsonStart && char.IsWhiteSpace(span[end - 1])) end--;
        }

        if (end <= jsonStart || (span[end - 1] != '}' && span[end - 1] != ']'))
        {
            return false;
        }

        var jsonSpan = span.Slice(jsonStart, end - jsonStart);
        var maxBytes = Encoding.UTF8.GetMaxByteCount(jsonSpan.Length);
        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var utf8Len = Encoding.UTF8.GetBytes(jsonSpan, rented);
            var reader = new Utf8JsonReader(
                rented.AsSpan(0, utf8Len),
                isFinalBlock: true,
                state: new JsonReaderState(new JsonReaderOptions
                {
                    CommentHandling = JsonCommentHandling.Disallow,
                    AllowTrailingCommas = false,
                    MaxDepth = 256,
                }));

            try
            {
                if (!reader.Read() || (reader.TokenType != JsonTokenType.StartObject && reader.TokenType != JsonTokenType.StartArray))
                {
                    return false;
                }

                if (!reader.TrySkip())
                {
                    return false;
                }

                if (reader.BytesConsumed != utf8Len)
                {
                    return false;
                }
            }
            catch (JsonException)
            {
                return false;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        var rawJson = source.Substring(jsonStart, end - jsonStart);
        var jsonExpr = new JsJsonLiteralExpr(rawJson);
        JsStmt stmt = varKind.HasValue
            ? new JsVarDeclStmt(varKind.Value, [new JsVarDeclarator(new JsIdentPattern(rootName), jsonExpr)])
            : new JsExprStmt(new JsAssignExpr("=", lhs, jsonExpr));
        program = [stmt];
        return true;
    }

    private static bool IsFastIdentStart(char ch) =>
        (uint)(ch - 'a') <= 25u || (uint)(ch - 'A') <= 25u || ch == '_' || ch == '$';

    private static bool IsFastIdentPart(char ch) =>
        (uint)(ch - 'a') <= 25u || (uint)(ch - 'A') <= 25u || (uint)(ch - '0') <= 9u || ch == '_' || ch == '$';

    private string FormatPos(int offset)
    {
        var line = 1;
        var col = 1;
        var limit = Math.Min(offset, _source.Length);
        for (var i = 0; i < limit; i++)
        {
            if (_source[i] == '\n')
            {
                line++;
                col = 1;
            }
            else
            {
                col++;
            }
        }

        return $"{line}:{col}";
    }

    private JsToken Current => _pos < _tokens.Count ? _tokens[_pos] : _tokens[^1];
    private JsToken Peek(int offset = 1) => (_pos + offset) < _tokens.Count ? _tokens[_pos + offset] : _tokens[^1];

    private JsToken Advance()
    {
        var tok = Current;
        if (_pos < _tokens.Count - 1)
        {
            _pos++;
        }

        return tok;
    }

    private bool Check(JsTokenKind kind) => Current.Kind == kind;

    private bool Match(JsTokenKind kind)
    {
        if (Current.Kind == kind)
        {
            Advance();
            return true;
        }

        return false;
    }

    private JsToken Expect(JsTokenKind kind, string? message = null)
    {
        if (Current.Kind == kind)
        {
            return Advance();
        }

        throw SyntaxError(message ?? $"Expected {kind}, got '{Current.Text}' ({Current.Kind}) at {FormatPos(Current.StartPos)}");
    }

    private void ConsumeSemicolon()
    {
        if (Match(JsTokenKind.Semicolon))
        {
            return;
        }

        if (Current.Kind == JsTokenKind.Eof || Current.Kind == JsTokenKind.RBrace || Current.PrecededByNewline)
        {
            return;
        }
    }

    private static JsException SyntaxError(string message)
    {
        var err = new JsObject { ClassName = "SyntaxError" };
        err.DefineValue("name", JsValue.FromString("SyntaxError"));
        err.DefineValue("message", JsValue.FromString(message));
        err.DefineValue("stack", JsValue.FromString($"SyntaxError: {message}\n    at <anonymous> (<script>:0:0)"), writable: true, enumerable: false, configurable: true);
        return new JsException(message, JsValue.FromObject(err));
    }

    public List<JsStmt> ParseProgram()
    {
        if (_fastProgram is not null)
        {
            return _fastProgram;
        }

        var statements = new List<JsStmt>();
        while (!Check(JsTokenKind.Eof))
        {
            statements.Add(ParseStatement());
        }

        return statements;
    }

    private JsStmt ParseStatement()
    {
        switch (Current.Kind)
        {
            case JsTokenKind.Semicolon:
                Advance();
                return new JsEmptyStmt();
            case JsTokenKind.LBrace:
                return new JsBlockStmt(ParseBlock());
            case JsTokenKind.Var:
                return ParseVarDecl(JsVarKind.Var, consumeSemi: true);
            case JsTokenKind.Let:
                return ParseVarDecl(JsVarKind.Let, consumeSemi: true);
            case JsTokenKind.Const:
                return ParseVarDecl(JsVarKind.Const, consumeSemi: true);
            case JsTokenKind.Function:
                return ParseFunctionDecl(isAsync: false);
            case JsTokenKind.Async when Peek().Kind == JsTokenKind.Function && !Peek().PrecededByNewline:
                Advance();
                return ParseFunctionDecl(isAsync: true);
            case JsTokenKind.Class:
                return ParseClassDecl();
            case JsTokenKind.If:
                return ParseIfStmt();
            case JsTokenKind.While:
                return ParseWhileStmt();
            case JsTokenKind.Do:
                return ParseDoWhileStmt();
            case JsTokenKind.For:
                return ParseForStmt();
            case JsTokenKind.Switch:
                return ParseSwitchStmt();
            case JsTokenKind.Break:
                return ParseBreakStmt();
            case JsTokenKind.Continue:
                return ParseContinueStmt();
            case JsTokenKind.Return:
                return ParseReturnStmt();
            case JsTokenKind.Throw:
                return ParseThrowStmt();
            case JsTokenKind.Try:
                return ParseTryStmt();
            default:
                // Check for labeled statement: identifier ':' stmt
                if (IsIdentifierLike(Current.Kind) && Peek().Kind == JsTokenKind.Colon)
                {
                    var label = Advance().Text;
                    Advance(); // ':'
                    return new JsLabeledStmt(label, ParseStatement());
                }

                var expr = ParseExpression();
                ConsumeSemicolon();
                return new JsExprStmt(expr);
        }
    }

    private List<JsStmt> ParseBlock()
    {
        Expect(JsTokenKind.LBrace);
        var list = new List<JsStmt>();
        while (!Check(JsTokenKind.RBrace) && !Check(JsTokenKind.Eof))
        {
            list.Add(ParseStatement());
        }

        Expect(JsTokenKind.RBrace);
        return list;
    }

    private JsVarDeclStmt ParseVarDecl(JsVarKind kind, bool consumeSemi)
    {
        Advance(); // var/let/const
        var declarators = new List<JsVarDeclarator>();
        do
        {
            var pattern = ParseBindingPattern();
            JsExpr? init = null;
            if (Match(JsTokenKind.Assign))
            {
                init = ParseAssignmentExpr();
            }

            declarators.Add(new JsVarDeclarator(pattern, init));
        }
        while (Match(JsTokenKind.Comma));

        if (consumeSemi)
        {
            ConsumeSemicolon();
        }

        return new JsVarDeclStmt(kind, declarators);
    }

    private JsPattern ParseBindingPattern()
    {
        if (Check(JsTokenKind.LBracket))
        {
            Advance();
            var elements = new List<JsPattern?>();
            JsPattern? rest = null;
            while (!Check(JsTokenKind.RBracket) && !Check(JsTokenKind.Eof))
            {
                if (Match(JsTokenKind.Comma))
                {
                    elements.Add(null);
                    continue;
                }

                if (Match(JsTokenKind.Spread))
                {
                    rest = ParseBindingPattern();
                    Match(JsTokenKind.Comma);
                    break;
                }

                var pat = ParseBindingPattern();
                if (Match(JsTokenKind.Assign))
                {
                    pat = new JsDefaultPattern(pat, ParseAssignmentExpr());
                }

                elements.Add(pat);
                if (!Match(JsTokenKind.Comma))
                {
                    break;
                }
            }

            Expect(JsTokenKind.RBracket);
            return new JsArrayPattern(elements, rest);
        }

        if (Check(JsTokenKind.LBrace))
        {
            Advance();
            var props = new List<JsObjectPatternProp>();
            string? restName = null;
            while (!Check(JsTokenKind.RBrace) && !Check(JsTokenKind.Eof))
            {
                if (Match(JsTokenKind.Spread))
                {
                    restName = ExpectIdentifierName();
                    Match(JsTokenKind.Comma);
                    break;
                }

                string keyName;
                JsExpr? computedKey = null;
                var isValidShorthand = true;
                if (Match(JsTokenKind.LBracket))
                {
                    computedKey = ParseAssignmentExpr();
                    Expect(JsTokenKind.RBracket);
                    keyName = string.Empty;
                    isValidShorthand = false;
                }
                else if (Check(JsTokenKind.String))
                {
                    keyName = Advance().Text;
                    isValidShorthand = false;
                }
                else if (Check(JsTokenKind.Number))
                {
                    keyName = JsValue.FormatNumber(Advance().NumberValue);
                    isValidShorthand = false;
                }
                else
                {
                    isValidShorthand = IsIdentifierLike(Current.Kind);
                    keyName = ExpectPropertyName();
                }

                JsPattern target;
                if (Match(JsTokenKind.Colon))
                {
                    target = ParseBindingPattern();
                    if (Match(JsTokenKind.Assign))
                    {
                        target = new JsDefaultPattern(target, ParseAssignmentExpr());
                    }
                }
                else
                {
                    if (!isValidShorthand)
                    {
                        throw SyntaxError($"Expected ':' after property name '{keyName}' at {FormatPos(Current.StartPos)}");
                    }

                    target = new JsIdentPattern(keyName);
                    if (Match(JsTokenKind.Assign))
                    {
                        target = new JsDefaultPattern(target, ParseAssignmentExpr());
                    }
                }

                props.Add(new JsObjectPatternProp(keyName, computedKey, target));
                if (!Match(JsTokenKind.Comma))
                {
                    break;
                }
            }

            Expect(JsTokenKind.RBrace);
            return new JsObjectPattern(props, restName);
        }

        return new JsIdentPattern(ExpectIdentifierName());
    }

    private JsFunctionDeclStmt ParseFunctionDecl(bool isAsync)
    {
        var startOffset = Current.StartPos;
        Expect(JsTokenKind.Function);
        var isGenerator = Match(JsTokenKind.Star);
        var name = ExpectIdentifierName();
        var parameters = ParseParameterList();
        if (isGenerator) _generatorDepth++;
        List<JsStmt> body;
        try
        {
            body = ParseBlock();
        }
        finally
        {
            if (isGenerator) _generatorDepth--;
        }

        var endOffset = _pos > 0 ? _tokens[_pos - 1].EndPos : startOffset;
        return new JsFunctionDeclStmt(name, parameters, body, isAsync, isGenerator, new JsSourceSlice(_source, startOffset, endOffset));
    }

    private List<JsParam> ParseParameterList()
    {
        Expect(JsTokenKind.LParen);
        var parameters = new List<JsParam>();
        while (!Check(JsTokenKind.RParen) && !Check(JsTokenKind.Eof))
        {
            if (Match(JsTokenKind.Spread))
            {
                var restPat = ParseBindingPattern();
                parameters.Add(new JsParam(restPat, null, IsRest: true));
                Match(JsTokenKind.Comma);
                break;
            }

            var pat = ParseBindingPattern();
            JsExpr? defVal = null;
            if (Match(JsTokenKind.Assign))
            {
                defVal = ParseAssignmentExpr();
            }

            parameters.Add(new JsParam(pat, defVal, IsRest: false));
            if (!Match(JsTokenKind.Comma))
            {
                break;
            }
        }

        Expect(JsTokenKind.RParen);
        return parameters;
    }

    private JsClassDeclStmt ParseClassDecl()
    {
        Expect(JsTokenKind.Class);
        var name = ExpectIdentifierName();
        JsExpr? superClass = null;
        if (Match(JsTokenKind.Extends))
        {
            superClass = ParseLeftHandSideExpr();
        }

        var members = ParseClassBody();
        return new JsClassDeclStmt(name, superClass, members);
    }

    private JsClassExpr ParseClassExpr()
    {
        Expect(JsTokenKind.Class);
        string? name = null;
        if (IsIdentifierLike(Current.Kind) && Current.Kind != JsTokenKind.Extends)
        {
            name = Advance().Text;
        }

        JsExpr? superClass = null;
        if (Match(JsTokenKind.Extends))
        {
            superClass = ParseLeftHandSideExpr();
        }

        var members = ParseClassBody();
        return new JsClassExpr(name, superClass, members);
    }

    private List<JsClassMember> ParseClassBody()
    {
        Expect(JsTokenKind.LBrace);
        var members = new List<JsClassMember>();
        while (!Check(JsTokenKind.RBrace) && !Check(JsTokenKind.Eof))
        {
            if (Match(JsTokenKind.Semicolon))
            {
                continue;
            }

            var isStatic = false;
            if (Current.Kind == JsTokenKind.Static && Peek().Kind != JsTokenKind.LParen && Peek().Kind != JsTokenKind.Assign && Peek().Kind != JsTokenKind.Semicolon)
            {
                Advance();
                isStatic = true;
                if (Check(JsTokenKind.LBrace))
                {
                    var staticBody = ParseBlock();
                    members.Add(new JsClassMember(string.Empty, null, JsPropKind.Method, IsStatic: true, null, null, IsStaticBlock: true, StaticBlockBody: staticBody));
                    continue;
                }
            }

            var isAsync = false;
            if (Current.Kind == JsTokenKind.Async && Peek().Kind != JsTokenKind.LParen && Peek().Kind != JsTokenKind.Assign && Peek().Kind != JsTokenKind.Semicolon)
            {
                Advance();
                isAsync = true;
            }

            var kind = JsPropKind.Method;
            if (Current.Kind == JsTokenKind.Identifier && (Current.Text == "get" || Current.Text == "set") &&
                Peek().Kind != JsTokenKind.LParen && Peek().Kind != JsTokenKind.Assign && Peek().Kind != JsTokenKind.Semicolon)
            {
                kind = Advance().Text == "get" ? JsPropKind.Get : JsPropKind.Set;
            }

            var isGenerator = Match(JsTokenKind.Star);

            string keyName;
            JsExpr? computedKey = null;
            if (Match(JsTokenKind.LBracket))
            {
                computedKey = ParseAssignmentExpr();
                Expect(JsTokenKind.RBracket);
                keyName = string.Empty;
            }
            else if (Check(JsTokenKind.String))
            {
                keyName = Advance().Text;
            }
            else if (Check(JsTokenKind.Number))
            {
                keyName = JsValue.FormatNumber(Advance().NumberValue);
            }
            else
            {
                keyName = ExpectPropertyName();
            }

            if (Check(JsTokenKind.LParen))
            {
                var methodStart = Current.StartPos;
                var parameters = ParseParameterList();
                if (isGenerator) _generatorDepth++;
                List<JsStmt> body;
                try
                {
                    body = ParseBlock();
                }
                finally
                {
                    if (isGenerator) _generatorDepth--;
                }
                var methodEnd = _pos > 0 ? _tokens[_pos - 1].EndPos : methodStart;
                var fn = new JsFunctionExpr(keyName, parameters, body, IsArrow: false, IsAsync: isAsync, IsGenerator: isGenerator, SourceSlice: new JsSourceSlice(_source, methodStart, methodEnd, IsMethod: true));
                members.Add(new JsClassMember(keyName, computedKey, kind, isStatic, fn, null));
            }
            else
            {
                JsExpr? init = null;
                if (Match(JsTokenKind.Assign))
                {
                    init = ParseAssignmentExpr();
                }

                ConsumeSemicolon();
                members.Add(new JsClassMember(keyName, computedKey, JsPropKind.Init, isStatic, null, init));
            }
        }

        Expect(JsTokenKind.RBrace);
        return members;
    }

    private JsIfStmt ParseIfStmt()
    {
        Expect(JsTokenKind.If);
        Expect(JsTokenKind.LParen);
        var test = ParseExpression();
        Expect(JsTokenKind.RParen);
        var consequent = ParseStatement();
        JsStmt? alternate = null;
        if (Match(JsTokenKind.Else))
        {
            alternate = ParseStatement();
        }

        return new JsIfStmt(test, consequent, alternate);
    }

    private JsWhileStmt ParseWhileStmt()
    {
        Expect(JsTokenKind.While);
        Expect(JsTokenKind.LParen);
        var test = ParseExpression();
        Expect(JsTokenKind.RParen);
        var body = ParseStatement();
        return new JsWhileStmt(test, body);
    }

    private JsDoWhileStmt ParseDoWhileStmt()
    {
        Expect(JsTokenKind.Do);
        var body = ParseStatement();
        Expect(JsTokenKind.While);
        Expect(JsTokenKind.LParen);
        var test = ParseExpression();
        Expect(JsTokenKind.RParen);
        ConsumeSemicolon();
        return new JsDoWhileStmt(body, test);
    }

    private JsStmt ParseForStmt()
    {
        Expect(JsTokenKind.For);
        var isForAwait = false;
        if (Current.Kind == JsTokenKind.Await)
        {
            Advance();
            isForAwait = true;
        }

        Expect(JsTokenKind.LParen);

        JsStmt? init = null;
        if (!Check(JsTokenKind.Semicolon))
        {
            if (Check(JsTokenKind.Var) || Check(JsTokenKind.Let) || Check(JsTokenKind.Const))
            {
                var varKind = Current.Kind switch
                {
                    JsTokenKind.Var => JsVarKind.Var,
                    JsTokenKind.Let => JsVarKind.Let,
                    _ => JsVarKind.Const,
                };

                Advance();
                var firstPat = ParseBindingPattern();

                if (Match(JsTokenKind.In))
                {
                    var right = ParseExpression();
                    Expect(JsTokenKind.RParen);
                    var body = ParseStatement();
                    return new JsForInStmt(varKind, firstPat, null, right, body);
                }

                if (Match(JsTokenKind.Of))
                {
                    var right = ParseAssignmentExpr();
                    Expect(JsTokenKind.RParen);
                    var body = ParseStatement();
                    return new JsForOfStmt(varKind, firstPat, null, right, body, isForAwait);
                }

                var decls = new List<JsVarDeclarator>();
                JsExpr? firstInit = null;
                if (Match(JsTokenKind.Assign))
                {
                    firstInit = ParseAssignmentExpr(allowIn: false);
                }

                decls.Add(new JsVarDeclarator(firstPat, firstInit));
                while (Match(JsTokenKind.Comma))
                {
                    var pat = ParseBindingPattern();
                    JsExpr? vInit = null;
                    if (Match(JsTokenKind.Assign))
                    {
                        vInit = ParseAssignmentExpr(allowIn: false);
                    }

                    decls.Add(new JsVarDeclarator(pat, vInit));
                }

                init = new JsVarDeclStmt(varKind, decls);
            }
            else
            {
                var expr = ParseExpression(allowIn: false);
                if (Match(JsTokenKind.In))
                {
                    var right = ParseExpression();
                    Expect(JsTokenKind.RParen);
                    var body = ParseStatement();
                    return new JsForInStmt(null, ExprToPattern(expr), expr, right, body);
                }

                if (Match(JsTokenKind.Of))
                {
                    var right = ParseAssignmentExpr();
                    Expect(JsTokenKind.RParen);
                    var body = ParseStatement();
                    return new JsForOfStmt(null, ExprToPattern(expr), expr, right, body, isForAwait);
                }

                init = new JsExprStmt(expr);
            }
        }

        Expect(JsTokenKind.Semicolon);
        JsExpr? test = null;
        if (!Check(JsTokenKind.Semicolon))
        {
            test = ParseExpression();
        }

        Expect(JsTokenKind.Semicolon);
        JsExpr? update = null;
        if (!Check(JsTokenKind.RParen))
        {
            update = ParseExpression();
        }

        Expect(JsTokenKind.RParen);
        var loopBody = ParseStatement();
        return new JsForStmt(init, test, update, loopBody);
    }

    private JsSwitchStmt ParseSwitchStmt()
    {
        Expect(JsTokenKind.Switch);
        Expect(JsTokenKind.LParen);
        var discriminant = ParseExpression();
        Expect(JsTokenKind.RParen);
        Expect(JsTokenKind.LBrace);

        var cases = new List<JsSwitchCase>();
        while (!Check(JsTokenKind.RBrace) && !Check(JsTokenKind.Eof))
        {
            JsExpr? test = null;
            if (Match(JsTokenKind.Case))
            {
                test = ParseExpression();
                Expect(JsTokenKind.Colon);
            }
            else if (Match(JsTokenKind.Default))
            {
                Expect(JsTokenKind.Colon);
            }
            else
            {
                throw SyntaxError($"Expected 'case' or 'default' in switch statement at {FormatPos(Current.StartPos)}");
            }

            var stmts = new List<JsStmt>();
            while (!Check(JsTokenKind.Case) && !Check(JsTokenKind.Default) && !Check(JsTokenKind.RBrace) && !Check(JsTokenKind.Eof))
            {
                stmts.Add(ParseStatement());
            }

            cases.Add(new JsSwitchCase(test, stmts));
        }

        Expect(JsTokenKind.RBrace);
        return new JsSwitchStmt(discriminant, cases);
    }

    private JsBreakStmt ParseBreakStmt()
    {
        Expect(JsTokenKind.Break);
        string? label = null;
        if (!Current.PrecededByNewline && IsIdentifierLike(Current.Kind))
        {
            label = Advance().Text;
        }

        ConsumeSemicolon();
        return new JsBreakStmt(label);
    }

    private JsContinueStmt ParseContinueStmt()
    {
        Expect(JsTokenKind.Continue);
        string? label = null;
        if (!Current.PrecededByNewline && IsIdentifierLike(Current.Kind))
        {
            label = Advance().Text;
        }

        ConsumeSemicolon();
        return new JsContinueStmt(label);
    }

    private JsReturnStmt ParseReturnStmt()
    {
        Expect(JsTokenKind.Return);
        JsExpr? arg = null;
        if (!Current.PrecededByNewline && !Check(JsTokenKind.Semicolon) && !Check(JsTokenKind.RBrace) && !Check(JsTokenKind.Eof))
        {
            arg = ParseExpression();
        }

        ConsumeSemicolon();
        return new JsReturnStmt(arg);
    }

    private JsThrowStmt ParseThrowStmt()
    {
        Expect(JsTokenKind.Throw);
        var arg = ParseExpression();
        ConsumeSemicolon();
        return new JsThrowStmt(arg);
    }

    private JsTryStmt ParseTryStmt()
    {
        Expect(JsTokenKind.Try);
        var tryBlock = ParseBlock();
        JsPattern? catchParam = null;
        List<JsStmt>? catchBlock = null;
        List<JsStmt>? finallyBlock = null;

        if (Match(JsTokenKind.Catch))
        {
            if (Match(JsTokenKind.LParen))
            {
                catchParam = ParseBindingPattern();
                Expect(JsTokenKind.RParen);
            }

            catchBlock = ParseBlock();
        }

        if (Match(JsTokenKind.Finally))
        {
            finallyBlock = ParseBlock();
        }

        return new JsTryStmt(tryBlock, catchParam, catchBlock, finallyBlock);
    }

    // ---------- Expressions ----------

    private JsExpr ParseExpression(bool allowIn = true)
    {
        var first = ParseAssignmentExpr(allowIn);
        if (!Check(JsTokenKind.Comma))
        {
            return first;
        }

        var list = new List<JsExpr> { first };
        while (Match(JsTokenKind.Comma))
        {
            list.Add(ParseAssignmentExpr(allowIn));
        }

        return new JsSequenceExpr(list);
    }

    private JsExpr ParseAssignmentExpr(bool allowIn = true)
    {
        if (_generatorDepth > 0 && Check(JsTokenKind.Yield))
        {
            Advance();
            var isDelegate = !Current.PrecededByNewline && Match(JsTokenKind.Star);
            JsExpr? arg = null;
            if (isDelegate ||
                (!Current.PrecededByNewline &&
                 Current.Kind is not (JsTokenKind.Semicolon or JsTokenKind.RParen or JsTokenKind.RBrace or JsTokenKind.RBracket or JsTokenKind.Comma or JsTokenKind.Colon or JsTokenKind.Eof)))
            {
                arg = ParseAssignmentExpr(allowIn);
            }
            return new JsYieldExpr(arg, isDelegate);
        }

        // Check for arrow function
        if (TryParseArrowFunction(out var arrow))
        {
            return arrow!;
        }

        var left = ParseConditionalExpr(allowIn);
        var op = Current.Kind switch
        {
            JsTokenKind.Assign => "=",
            JsTokenKind.PlusAssign => "+=",
            JsTokenKind.MinusAssign => "-=",
            JsTokenKind.StarAssign => "*=",
            JsTokenKind.SlashAssign => "/=",
            JsTokenKind.PercentAssign => "%=",
            JsTokenKind.StarStarAssign => "**=",
            JsTokenKind.NullishAssign => "??=",
            JsTokenKind.OrAssign => "||=",
            JsTokenKind.AndAssign => "&&=",
            JsTokenKind.BitAndAssign => "&=",
            JsTokenKind.BitOrAssign => "|=",
            JsTokenKind.BitXorAssign => "^=",
            JsTokenKind.ShlAssign => "<<=",
            JsTokenKind.ShrAssign => ">>=",
            JsTokenKind.UShrAssign => ">>>=",
            _ => null,
        };

        if (op is not null)
        {
            Advance();
            var right = ParseAssignmentExpr(allowIn);
            return new JsAssignExpr(op, left, right);
        }

        return left;
    }

    private bool TryParseArrowFunction(out JsFunctionExpr? arrow)
    {
        arrow = null;
        var savedPos = _pos;
        var startOffset = Current.StartPos;
        var isAsync = false;

        if (Current.Kind == JsTokenKind.Async && !Peek().PrecededByNewline)
        {
            if (Peek().Kind == JsTokenKind.LParen || IsIdentifierLike(Peek().Kind))
            {
                isAsync = true;
                Advance();
            }
        }

        // Single identifier: x => ...
        if (IsIdentifierLike(Current.Kind) && Peek().Kind == JsTokenKind.Arrow && !Peek().PrecededByNewline)
        {
            var name = Advance().Text;
            Advance(); // '=>'
            var paramList = new List<JsParam> { new(new JsIdentPattern(name), null, false) };
            arrow = ParseArrowBody(paramList, isAsync, startOffset);
            return true;
        }

        // Parenthesized parameter list: (...) => ... (O(1) via lexer FollowedByArrow flag!)
        if (Current.Kind == JsTokenKind.LParen)
        {
            if (!Current.FollowedByArrow)
            {
                _pos = savedPos;
                return false;
            }

            try
            {
                var parameters = ParseParameterList();
                Expect(JsTokenKind.Arrow);
                arrow = ParseArrowBody(parameters, isAsync, startOffset);
                return true;
            }
            catch (JsException)
            {
                _pos = savedPos;
                return false;
            }
        }

        _pos = savedPos;
        return false;
    }

    private JsFunctionExpr ParseArrowBody(IReadOnlyList<JsParam> parameters, bool isAsync, int startOffset)
    {
        if (Check(JsTokenKind.LBrace))
        {
            var body = ParseBlock();
            var endOffset = _pos > 0 ? _tokens[_pos - 1].EndPos : startOffset;
            return new JsFunctionExpr(null, parameters, body, IsArrow: true, IsAsync: isAsync, SourceSlice: new JsSourceSlice(_source, startOffset, endOffset));
        }

        var expr = ParseAssignmentExpr();
        var endOffset2 = _pos > 0 ? _tokens[_pos - 1].EndPos : startOffset;
        return new JsFunctionExpr(null, parameters, [], IsArrow: true, IsAsync: isAsync, ExpressionBody: expr, SourceSlice: new JsSourceSlice(_source, startOffset, endOffset2));
    }

    private JsExpr ParseConditionalExpr(bool allowIn)
    {
        var expr = ParseNullishOrLogicalExpr(allowIn);
        if (Match(JsTokenKind.Question))
        {
            var consequent = ParseAssignmentExpr(allowIn: true);
            Expect(JsTokenKind.Colon);
            var alternate = ParseAssignmentExpr(allowIn);
            return new JsConditionalExpr(expr, consequent, alternate);
        }

        return expr;
    }

    private JsExpr ParseNullishOrLogicalExpr(bool allowIn)
    {
        var left = ParseLogicalOrExpr(allowIn);
        while (Match(JsTokenKind.Nullish))
        {
            var right = ParseLogicalOrExpr(allowIn);
            left = new JsLogicalExpr("??", left, right);
        }

        return left;
    }

    private JsExpr ParseLogicalOrExpr(bool allowIn)
    {
        var left = ParseLogicalAndExpr(allowIn);
        while (Match(JsTokenKind.Or))
        {
            var right = ParseLogicalAndExpr(allowIn);
            left = new JsLogicalExpr("||", left, right);
        }

        return left;
    }

    private JsExpr ParseLogicalAndExpr(bool allowIn)
    {
        var left = ParseBitwiseOrExpr(allowIn);
        while (Match(JsTokenKind.And))
        {
            var right = ParseBitwiseOrExpr(allowIn);
            left = new JsLogicalExpr("&&", left, right);
        }

        return left;
    }

    private JsExpr ParseBitwiseOrExpr(bool allowIn)
    {
        var left = ParseBitwiseXorExpr(allowIn);
        while (Match(JsTokenKind.BitOr))
        {
            left = new JsBinaryExpr("|", left, ParseBitwiseXorExpr(allowIn));
        }

        return left;
    }

    private JsExpr ParseBitwiseXorExpr(bool allowIn)
    {
        var left = ParseBitwiseAndExpr(allowIn);
        while (Match(JsTokenKind.BitXor))
        {
            left = new JsBinaryExpr("^", left, ParseBitwiseAndExpr(allowIn));
        }

        return left;
    }

    private JsExpr ParseBitwiseAndExpr(bool allowIn)
    {
        var left = ParseEqualityExpr(allowIn);
        while (Match(JsTokenKind.BitAnd))
        {
            left = new JsBinaryExpr("&", left, ParseEqualityExpr(allowIn));
        }

        return left;
    }

    private JsExpr ParseEqualityExpr(bool allowIn)
    {
        var left = ParseRelationalExpr(allowIn);
        while (Current.Kind is JsTokenKind.Eq or JsTokenKind.Neq or JsTokenKind.StrictEq or JsTokenKind.StrictNeq)
        {
            var op = Advance().Text;
            left = new JsBinaryExpr(op, left, ParseRelationalExpr(allowIn));
        }

        return left;
    }

    private JsExpr ParseRelationalExpr(bool allowIn)
    {
        var left = ParseShiftExpr();
        while (true)
        {
            if (Current.Kind is JsTokenKind.Lt or JsTokenKind.Lte or JsTokenKind.Gt or JsTokenKind.Gte or JsTokenKind.Instanceof)
            {
                var op = Advance().Text;
                left = new JsBinaryExpr(op, left, ParseShiftExpr());
            }
            else if (allowIn && Current.Kind == JsTokenKind.In)
            {
                Advance();
                left = new JsBinaryExpr("in", left, ParseShiftExpr());
            }
            else
            {
                break;
            }
        }

        return left;
    }

    private JsExpr ParseShiftExpr()
    {
        var left = ParseAdditiveExpr();
        while (Current.Kind is JsTokenKind.Shl or JsTokenKind.Shr or JsTokenKind.UShr)
        {
            var op = Advance().Text;
            left = new JsBinaryExpr(op, left, ParseAdditiveExpr());
        }

        return left;
    }

    private JsExpr ParseAdditiveExpr()
    {
        var left = ParseMultiplicativeExpr();
        while (Current.Kind is JsTokenKind.Plus or JsTokenKind.Minus)
        {
            var op = Advance().Text;
            left = new JsBinaryExpr(op, left, ParseMultiplicativeExpr());
        }

        return left;
    }

    private JsExpr ParseMultiplicativeExpr()
    {
        var left = ParseExponentiationExpr();
        while (Current.Kind is JsTokenKind.Star or JsTokenKind.Slash or JsTokenKind.Percent)
        {
            var op = Advance().Text;
            left = new JsBinaryExpr(op, left, ParseExponentiationExpr());
        }

        return left;
    }

    private JsExpr ParseExponentiationExpr()
    {
        var left = ParseUnaryExpr();
        if (Match(JsTokenKind.StarStar))
        {
            var right = ParseExponentiationExpr();
            return new JsBinaryExpr("**", left, right);
        }

        return left;
    }

    private JsExpr ParseUnaryExpr()
    {
        switch (Current.Kind)
        {
            case JsTokenKind.Plus:
            case JsTokenKind.Minus:
            case JsTokenKind.Bang:
            case JsTokenKind.BitNot:
            case JsTokenKind.Typeof:
            case JsTokenKind.Void:
            case JsTokenKind.Delete:
            case JsTokenKind.PlusPlus:
            case JsTokenKind.MinusMinus:
            {
                var op = Advance().Text;
                return new JsUnaryExpr(op, ParseUnaryExpr(), Prefix: true);
            }
            case JsTokenKind.Await:
                Advance();
                return new JsAwaitExpr(ParseUnaryExpr());
            default:
                return ParsePostfixExpr();
        }
    }

    private JsExpr ParsePostfixExpr()
    {
        var expr = ParseLeftHandSideExpr();
        if (!Current.PrecededByNewline && (Current.Kind is JsTokenKind.PlusPlus or JsTokenKind.MinusMinus))
        {
            var op = Advance().Text;
            return new JsUnaryExpr(op, expr, Prefix: false);
        }

        return expr;
    }

    private JsExpr ParseLeftHandSideExpr()
    {
        JsExpr expr;
        if (Match(JsTokenKind.New))
        {
            expr = ParseNewExpr();
        }
        else
        {
            expr = ParsePrimaryExpr();
        }

        return ParseMemberAndCallChain(expr, allowCall: true);
    }

    private JsExpr ParseNewExpr()
    {
        JsExpr callee;
        if (Match(JsTokenKind.New))
        {
            callee = ParseNewExpr();
        }
        else
        {
            callee = ParsePrimaryExpr();
            callee = ParseMemberAndCallChain(callee, allowCall: false);
        }

        IReadOnlyList<JsExpr> args = Check(JsTokenKind.LParen) ? ParseArgumentList() : [];
        return new JsNewExpr(callee, args);
    }

    private JsExpr ParseMemberAndCallChain(JsExpr expr, bool allowCall)
    {
        var inOptionalChain = false;
        while (true)
        {
            if (Match(JsTokenKind.Dot))
            {
                var propName = ExpectPropertyName();
                expr = new JsMemberExpr(expr, new JsLiteralExpr(JsValue.FromString(propName)), Computed: false, Optional: inOptionalChain);
            }
            else if (Match(JsTokenKind.OptionalChain))
            {
                inOptionalChain = true;
                if (Check(JsTokenKind.LBracket))
                {
                    Advance();
                    var prop = ParseExpression();
                    Expect(JsTokenKind.RBracket);
                    expr = new JsMemberExpr(expr, prop, Computed: true, Optional: true);
                }
                else if (allowCall && Check(JsTokenKind.LParen))
                {
                    var args = ParseArgumentList();
                    expr = new JsCallExpr(expr, args, Optional: true);
                }
                else
                {
                    var propName = ExpectPropertyName();
                    expr = new JsMemberExpr(expr, new JsLiteralExpr(JsValue.FromString(propName)), Computed: false, Optional: true);
                }
            }
            else if (Match(JsTokenKind.LBracket))
            {
                var prop = ParseExpression();
                Expect(JsTokenKind.RBracket);
                expr = new JsMemberExpr(expr, prop, Computed: true, Optional: inOptionalChain);
            }
            else if (allowCall && Check(JsTokenKind.LParen))
            {
                var args = ParseArgumentList();
                // For obj?.a.b(), mem.Optional already short-circuits when obj is nullish while
                // preserving TypeError if obj.a exists but .b is not callable. For non-member
                // callees like fn?.()(), propagate optionality so nullish short-circuits the call.
                expr = new JsCallExpr(expr, args, Optional: inOptionalChain && expr is not JsMemberExpr);
            }
            else if (Check(JsTokenKind.TemplateNoSub) || Check(JsTokenKind.TemplateHead))
            {
                expr = ParseTaggedTemplate(expr);
            }
            else
            {
                break;
            }
        }

        return expr;
    }

    private JsCallExpr ParseTaggedTemplate(JsExpr tag)
    {
        List<string> cooked;
        List<string> raw;
        List<JsExpr> exprs;
        if (Check(JsTokenKind.TemplateNoSub))
        {
            var tok = Advance();
            cooked = [tok.Text];
            raw = [tok.RawText ?? tok.Text];
            exprs = [];
        }
        else
        {
            ParseTemplateParts(out cooked, out raw, out exprs);
        }

        var cookedItems = new List<JsExpr?>(cooked.Count);
        var rawItems = new List<JsExpr?>(raw.Count);
        for (var i = 0; i < cooked.Count; i++)
        {
            cookedItems.Add(new JsLiteralExpr(JsValue.FromString(cooked[i])));
            rawItems.Add(new JsLiteralExpr(JsValue.FromString(raw[i])));
        }

        var cookedArr = new JsArrayExpr(cookedItems);
        var rawObj = new JsObjectExpr([
            new JsObjectProp("raw", null, new JsArrayExpr(rawItems), JsPropKind.Init, IsSpread: false),
        ]);
        var stringsArg = new JsCallExpr(
            new JsMemberExpr(new JsIdentExpr("Object"), new JsLiteralExpr(JsValue.FromString("assign")), Computed: false, Optional: false),
            [cookedArr, rawObj],
            Optional: false);

        var callArgs = new List<JsExpr>(1 + exprs.Count) { stringsArg };
        for (var i = 0; i < exprs.Count; i++)
        {
            callArgs.Add(exprs[i]);
        }

        return new JsCallExpr(tag, callArgs, Optional: false);
    }

    private List<JsExpr> ParseArgumentList()
    {
        Expect(JsTokenKind.LParen);
        var args = new List<JsExpr>();
        while (!Check(JsTokenKind.RParen) && !Check(JsTokenKind.Eof))
        {
            if (Match(JsTokenKind.Spread))
            {
                args.Add(new JsSpreadExpr(ParseAssignmentExpr()));
            }
            else
            {
                args.Add(ParseAssignmentExpr());
            }

            if (!Match(JsTokenKind.Comma))
            {
                break;
            }
        }

        Expect(JsTokenKind.RParen);
        return args;
    }

    private JsExpr ParsePrimaryExpr()
    {
        switch (Current.Kind)
        {
            case JsTokenKind.Number:
                return new JsLiteralExpr(JsValue.FromNumber(Advance().NumberValue));
            case JsTokenKind.String:
                return new JsLiteralExpr(JsValue.FromString(Advance().Text));
            case JsTokenKind.True:
                Advance();
                return new JsLiteralExpr(JsValue.True);
            case JsTokenKind.False:
                Advance();
                return new JsLiteralExpr(JsValue.False);
            case JsTokenKind.Null:
                Advance();
                return new JsLiteralExpr(JsValue.Null);
            case JsTokenKind.This:
                Advance();
                return new JsThisExpr();
            case JsTokenKind.Super:
                Advance();
                return new JsSuperExpr();
            case JsTokenKind.Regex:
            {
                var tok = Advance();
                return new JsRegexExpr(tok.Text, tok.RegexFlags ?? string.Empty);
            }
            case JsTokenKind.TemplateNoSub:
                return new JsLiteralExpr(JsValue.FromString(Advance().Text));
            case JsTokenKind.TemplateHead:
                return ParseTemplateLiteral();
            case JsTokenKind.LParen:
                Advance();
                var inner = ParseExpression();
                Expect(JsTokenKind.RParen);
                return inner;
            case JsTokenKind.LBracket:
                return ParseArrayLiteral();
            case JsTokenKind.LBrace:
                return ParseObjectLiteral();
            case JsTokenKind.Function:
                return ParseFunctionExpr(isAsync: false);
            case JsTokenKind.Async when Peek().Kind == JsTokenKind.Function && !Peek().PrecededByNewline:
                Advance();
                return ParseFunctionExpr(isAsync: true);
            case JsTokenKind.Import when Peek().Kind == JsTokenKind.Dot && Peek(1).Kind == JsTokenKind.Identifier && Peek(1).Text == "meta":
                Advance(); Advance(); Advance();
                return new JsImportMetaExpr();
            case JsTokenKind.Import when Peek().Kind == JsTokenKind.LParen:
            {
                Advance();
                Advance();
                var spec = ParseAssignmentExpr();
                Expect(JsTokenKind.RParen);
                return new JsDynamicImportExpr(spec);
            }
            case JsTokenKind.Class:
                return ParseClassExpr();
            default:
                if (IsIdentifierLike(Current.Kind))
                {
                    return new JsIdentExpr(Advance().Text);
                }

                throw SyntaxError($"Unexpected token '{Current.Text}' ({Current.Kind}) at {FormatPos(Current.StartPos)}");
        }
    }

    private JsTemplateExpr ParseTemplateLiteral()
    {
        ParseTemplateParts(out var quasis, out _, out var exprs);
        return new JsTemplateExpr(quasis, exprs);
    }

    private void ParseTemplateParts(out List<string> cooked, out List<string> raw, out List<JsExpr> exprs)
    {
        cooked = [];
        raw = [];
        exprs = [];

        var head = Advance(); // TemplateHead
        cooked.Add(head.Text);
        raw.Add(head.RawText ?? head.Text);
        while (true)
        {
            exprs.Add(ParseExpression());
            if (Check(JsTokenKind.TemplateMiddle))
            {
                var mid = Advance();
                cooked.Add(mid.Text);
                raw.Add(mid.RawText ?? mid.Text);
            }
            else if (Check(JsTokenKind.TemplateTail))
            {
                var tail = Advance();
                cooked.Add(tail.Text);
                raw.Add(tail.RawText ?? tail.Text);
                break;
            }
            else
            {
                throw SyntaxError($"Unterminated template literal at {FormatPos(Current.StartPos)}");
            }
        }
    }

    private JsArrayExpr ParseArrayLiteral()
    {
        Expect(JsTokenKind.LBracket);
        var items = new List<JsExpr?>();
        while (!Check(JsTokenKind.RBracket) && !Check(JsTokenKind.Eof))
        {
            if (Match(JsTokenKind.Comma))
            {
                items.Add(null);
                continue;
            }

            if (Match(JsTokenKind.Spread))
            {
                items.Add(new JsSpreadExpr(ParseAssignmentExpr()));
            }
            else
            {
                items.Add(ParseAssignmentExpr());
            }

            if (!Match(JsTokenKind.Comma))
            {
                break;
            }
        }

        Expect(JsTokenKind.RBracket);
        return new JsArrayExpr(items);
    }

    private JsObjectExpr ParseObjectLiteral()
    {
        Expect(JsTokenKind.LBrace);
        var props = new List<JsObjectProp>();
        while (!Check(JsTokenKind.RBrace) && !Check(JsTokenKind.Eof))
        {
            if (Match(JsTokenKind.Spread))
            {
                props.Add(new JsObjectProp(null, null, ParseAssignmentExpr(), JsPropKind.Init, IsSpread: true));
                if (!Match(JsTokenKind.Comma))
                {
                    break;
                }

                continue;
            }

            var isAsync = false;
            var propKind = JsPropKind.Init;

            if (Current.Kind == JsTokenKind.Async && Peek().Kind != JsTokenKind.Colon && Peek().Kind != JsTokenKind.Comma && Peek().Kind != JsTokenKind.RBrace && Peek().Kind != JsTokenKind.LParen)
            {
                Advance();
                isAsync = true;
            }

            if (!isAsync && Current.Kind == JsTokenKind.Identifier && (Current.Text == "get" || Current.Text == "set") &&
                Peek().Kind != JsTokenKind.Colon && Peek().Kind != JsTokenKind.Comma && Peek().Kind != JsTokenKind.RBrace && Peek().Kind != JsTokenKind.LParen)
            {
                propKind = Advance().Text == "get" ? JsPropKind.Get : JsPropKind.Set;
            }

            var isGenerator = Match(JsTokenKind.Star);

            string? keyName = null;
            JsExpr? computedKey = null;
            var wasIdent = false;

            if (Match(JsTokenKind.LBracket))
            {
                computedKey = ParseAssignmentExpr();
                Expect(JsTokenKind.RBracket);
            }
            else if (Check(JsTokenKind.String))
            {
                keyName = Advance().Text;
            }
            else if (Check(JsTokenKind.Number))
            {
                keyName = JsValue.FormatNumber(Advance().NumberValue);
            }
            else
            {
                wasIdent = true;
                keyName = ExpectPropertyName();
            }

            if (Check(JsTokenKind.LParen))
            {
                var methodStart = Current.StartPos;
                var parameters = ParseParameterList();
                if (isGenerator) _generatorDepth++;
                List<JsStmt> body;
                try
                {
                    body = ParseBlock();
                }
                finally
                {
                    if (isGenerator) _generatorDepth--;
                }
                var methodEnd = _pos > 0 ? _tokens[_pos - 1].EndPos : methodStart;
                var methodKind = propKind == JsPropKind.Init ? JsPropKind.Method : propKind;
                var fn = new JsFunctionExpr(keyName, parameters, body, IsArrow: false, IsAsync: isAsync, IsGenerator: isGenerator, SourceSlice: new JsSourceSlice(_source, methodStart, methodEnd, IsMethod: true));
                props.Add(new JsObjectProp(keyName, computedKey, fn, methodKind, IsSpread: false));
            }
            else if (Match(JsTokenKind.Colon))
            {
                var val = ParseAssignmentExpr();
                props.Add(new JsObjectProp(keyName, computedKey, val, JsPropKind.Init, IsSpread: false));
            }
            else if (wasIdent && keyName is not null)
            {
                // Shorthand property { a } or default in destructuring { a = 1 }
                JsExpr val = new JsIdentExpr(keyName);
                if (Match(JsTokenKind.Assign))
                {
                    val = new JsAssignExpr("=", val, ParseAssignmentExpr());
                }

                props.Add(new JsObjectProp(keyName, null, val, JsPropKind.Init, IsSpread: false));
            }
            else
            {
                throw SyntaxError($"Expected ':' or '(' in object literal at {FormatPos(Current.StartPos)}");
            }

            if (!Match(JsTokenKind.Comma))
            {
                break;
            }
        }

        Expect(JsTokenKind.RBrace);
        return new JsObjectExpr(props);
    }

    private JsFunctionExpr ParseFunctionExpr(bool isAsync)
    {
        var startOffset = Current.StartPos;
        Expect(JsTokenKind.Function);
        var isGenerator = Match(JsTokenKind.Star);
        string? name = null;
        if (IsIdentifierLike(Current.Kind))
        {
            name = Advance().Text;
        }

        var parameters = ParseParameterList();
        if (isGenerator) _generatorDepth++;
        List<JsStmt> body;
        try
        {
            body = ParseBlock();
        }
        finally
        {
            if (isGenerator) _generatorDepth--;
        }

        var endOffset = _pos > 0 ? _tokens[_pos - 1].EndPos : startOffset;
        return new JsFunctionExpr(name, parameters, body, IsArrow: false, IsAsync: isAsync, IsGenerator: isGenerator, SourceSlice: new JsSourceSlice(_source, startOffset, endOffset));
    }

    private static JsPattern ExprToPattern(JsExpr expr) => expr switch
    {
        JsIdentExpr id => new JsIdentPattern(id.Name),
        JsAssignExpr { Op: "=", Left: var l, Right: var r } => new JsDefaultPattern(ExprToPattern(l), r),
        JsArrayExpr arr => ConvertArrayExprToPattern(arr),
        JsObjectExpr obj => ConvertObjectExprToPattern(obj),
        _ => new JsIdentPattern("_"),
    };

    private static JsArrayPattern ConvertArrayExprToPattern(JsArrayExpr arr)
    {
        var items = new List<JsPattern?>();
        JsPattern? rest = null;
        foreach (var el in arr.Elements)
        {
            if (el is JsSpreadExpr sp)
            {
                rest = ExprToPattern(sp.Argument);
                break;
            }

            items.Add(el is null ? null : ExprToPattern(el));
        }

        return new JsArrayPattern(items, rest);
    }

    private static JsObjectPattern ConvertObjectExprToPattern(JsObjectExpr obj)
    {
        var props = new List<JsObjectPatternProp>();
        string? rest = null;
        foreach (var p in obj.Properties)
        {
            if (p.IsSpread && p.Value is JsIdentExpr id)
            {
                rest = id.Name;
                break;
            }

            props.Add(new JsObjectPatternProp(p.Key ?? string.Empty, p.ComputedKey, ExprToPattern(p.Value)));
        }

        return new JsObjectPattern(props, rest);
    }

    private static bool IsIdentifierLike(JsTokenKind kind) =>
        kind is JsTokenKind.Identifier or JsTokenKind.Of or JsTokenKind.Async or JsTokenKind.Get or JsTokenKind.Set or JsTokenKind.Static or JsTokenKind.Yield;

    private string ExpectIdentifierName()
    {
        if (IsIdentifierLike(Current.Kind))
        {
            return Advance().Text;
        }

        throw SyntaxError($"Expected identifier, got '{Current.Text}' at {FormatPos(Current.StartPos)}");
    }

    private string ExpectPropertyName()
    {
        var tok = Current;
        if (tok.Kind == JsTokenKind.Number)
        {
            Advance();
            return JsValue.FormatNumber(tok.NumberValue);
        }

        if (tok.Kind is JsTokenKind.Identifier or JsTokenKind.String ||
            (tok.Kind >= JsTokenKind.Var && tok.Kind <= JsTokenKind.Import))
        {
            return Advance().Text;
        }

        throw SyntaxError($"Expected property name, got '{tok.Text}' at {FormatPos(tok.StartPos)}");
    }
}
