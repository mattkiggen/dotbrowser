using System.Buffers;
using System.Globalization;
using System.Text;

namespace DotBrowser.Core.Dom;

internal enum HtmlTokenKind
{
    Doctype,
    StartTag,
    EndTag,
    Comment,
    Text
}

internal readonly struct HtmlToken
{
    public HtmlTokenKind Kind { get; init; }
    public string Name { get; init; }
    public string Text { get; init; }
    public string PublicId { get; init; }
    public string SystemId { get; init; }
    public bool SelfClosing { get; init; }
    public List<KeyValuePair<string, string>>? Attributes { get; init; }
}

internal sealed class HtmlTokenizer
{
    private static readonly SearchValues<char> TextStopChars = SearchValues.Create("<&\r");
    private static readonly SearchValues<char> DoubleQuoteStopChars = SearchValues.Create("\"&\r");
    private static readonly SearchValues<char> SingleQuoteStopChars = SearchValues.Create("'&\r");
    private static readonly SearchValues<char> RawStopCr = SearchValues.Create("\r");
    private static readonly SearchValues<char> RawStopCrAmp = SearchValues.Create("&\r");

    private readonly string _input;
    private readonly int _length;
    private int _pos;

    public HtmlTokenizer(string input)
    {
        _input = input ?? string.Empty;
        _length = _input.Length;
    }

    public List<HtmlToken> Tokenize()
    {
        var tokens = new List<HtmlToken>();
        var textBuffer = new StringBuilder();

        void FlushText()
        {
            if (textBuffer.Length > 0)
            {
                tokens.Add(new HtmlToken
                {
                    Kind = HtmlTokenKind.Text,
                    Text = textBuffer.ToString()
                });
                textBuffer.Clear();
            }
        }

        while (_pos < _length)
        {
            var ch = _input[_pos];
            if (ch == '<')
            {
                if (_pos + 1 >= _length)
                {
                    textBuffer.Append('<');
                    _pos++;
                    continue;
                }

                var next = _input[_pos + 1];
                if (next == '!')
                {
                    if (StartsWith("<!--"))
                    {
                        FlushText();
                        tokens.Add(ReadComment());
                        continue;
                    }
                    if (StartsWithIgnoreCase("<!DOCTYPE"))
                    {
                        FlushText();
                        tokens.Add(ReadDoctype());
                        continue;
                    }
                    if (StartsWith("<![CDATA["))
                    {
                        var end = _input.IndexOf("]]>", _pos + 9, StringComparison.Ordinal);
                        if (end >= 0)
                        {
                            textBuffer.Append(_input, _pos + 9, end - (_pos + 9));
                            _pos = end + 3;
                        }
                        else
                        {
                            textBuffer.Append(_input, _pos + 9, _length - (_pos + 9));
                            _pos = _length;
                        }
                        continue;
                    }
                    // Bogus comment
                    FlushText();
                    tokens.Add(ReadBogusComment());
                    continue;
                }

                if (next == '?')
                {
                    FlushText();
                    tokens.Add(ReadBogusComment());
                    continue;
                }

                if (next == '/')
                {
                    if (_pos + 2 < _length && IsAsciiLetter(_input[_pos + 2]))
                    {
                        FlushText();
                        tokens.Add(ReadEndTag());
                        continue;
                    }
                    if (_pos + 2 < _length && _input[_pos + 2] == '>')
                    {
                        _pos += 3;
                        continue;
                    }
                    FlushText();
                    tokens.Add(ReadBogusComment());
                    continue;
                }

                if (IsAsciiLetter(next))
                {
                    FlushText();
                    var tag = ReadStartTag();
                    tokens.Add(tag);

                    if (!tag.SelfClosing && IsRawTextElement(tag.Name))
                    {
                        var decodeEntities = tag.Name is "textarea" or "title";
                        var raw = ReadRawText(tag.Name, decodeEntities);
                        if (raw.Length > 0)
                        {
                            tokens.Add(new HtmlToken
                            {
                                Kind = HtmlTokenKind.Text,
                                Text = raw
                            });
                        }
                    }
                    continue;
                }

                textBuffer.Append('<');
                _pos++;
            }
            else if (ch == '&')
            {
                textBuffer.Append(ReadEntity(inAttribute: false));
            }
            else if (ch == '\r')
            {
                textBuffer.Append('\n');
                _pos++;
                if (_pos < _length && _input[_pos] == '\n')
                {
                    _pos++;
                }
            }
            else
            {
                var nextStop = _input.AsSpan(_pos).IndexOfAny(TextStopChars);
                if (nextStop < 0)
                {
                    if (textBuffer.Length == 0)
                    {
                        tokens.Add(new HtmlToken
                        {
                            Kind = HtmlTokenKind.Text,
                            Text = _pos == 0 ? _input : _input[_pos..]
                        });
                    }
                    else
                    {
                        textBuffer.Append(_input, _pos, _length - _pos);
                    }
                    _pos = _length;
                }
                else
                {
                    textBuffer.Append(_input, _pos, nextStop);
                    _pos += nextStop;
                }
            }
        }

        FlushText();
        return tokens;
    }

    private HtmlToken ReadComment()
    {
        _pos += 4; // skip <!--
        if (_pos < _length && _input[_pos] == '>')
        {
            _pos++;
            return new HtmlToken { Kind = HtmlTokenKind.Comment, Text = string.Empty };
        }
        if (StartsWith("->"))
        {
            _pos += 2;
            return new HtmlToken { Kind = HtmlTokenKind.Comment, Text = string.Empty };
        }

        var end = _input.IndexOf("-->", _pos, StringComparison.Ordinal);
        string text;
        if (end >= 0)
        {
            text = _input[_pos..end];
            _pos = end + 3;
        }
        else
        {
            text = _input[_pos..];
            _pos = _length;
        }
        return new HtmlToken { Kind = HtmlTokenKind.Comment, Text = text };
    }

    private HtmlToken ReadBogusComment()
    {
        _pos += 2; // skip <! or <? or </
        var end = _input.IndexOf('>', _pos);
        string text;
        if (end >= 0)
        {
            text = _input[_pos..end];
            _pos = end + 1;
        }
        else
        {
            text = _input[_pos..];
            _pos = _length;
        }
        return new HtmlToken { Kind = HtmlTokenKind.Comment, Text = text };
    }

    private HtmlToken ReadDoctype()
    {
        _pos += 9; // skip <!DOCTYPE
        SkipWhitespace();

        var nameStart = _pos;
        while (_pos < _length && !IsHtmlWhitespace(_input[_pos]) && _input[_pos] != '>')
        {
            _pos++;
        }
        var name = _input[nameStart.._pos].ToLowerInvariant();
        if (string.IsNullOrEmpty(name))
        {
            name = "html";
        }

        var publicId = string.Empty;
        var systemId = string.Empty;
        SkipWhitespace();

        if (StartsWithIgnoreCase("PUBLIC"))
        {
            _pos += 6;
            SkipWhitespace();
            publicId = ReadQuotedStringOrWord();
            SkipWhitespace();
            if (_pos < _length && _input[_pos] is '"' or '\'')
            {
                systemId = ReadQuotedStringOrWord();
            }
        }
        else if (StartsWithIgnoreCase("SYSTEM"))
        {
            _pos += 6;
            SkipWhitespace();
            systemId = ReadQuotedStringOrWord();
        }

        while (_pos < _length && _input[_pos] != '>')
        {
            _pos++;
        }
        if (_pos < _length)
        {
            _pos++;
        }

        return new HtmlToken
        {
            Kind = HtmlTokenKind.Doctype,
            Name = name,
            PublicId = publicId,
            SystemId = systemId
        };
    }

    private string ReadQuotedStringOrWord()
    {
        if (_pos >= _length)
        {
            return string.Empty;
        }
        var quote = _input[_pos];
        if (quote is '"' or '\'')
        {
            _pos++;
            var start = _pos;
            while (_pos < _length && _input[_pos] != quote)
            {
                _pos++;
            }
            var value = _input[start.._pos];
            if (_pos < _length)
            {
                _pos++;
            }
            return value;
        }
        var wordStart = _pos;
        while (_pos < _length && !IsHtmlWhitespace(_input[_pos]) && _input[_pos] != '>')
        {
            _pos++;
        }
        return _input[wordStart.._pos];
    }

    private HtmlToken ReadStartTag()
    {
        _pos++; // skip <
        var nameStart = _pos;
        while (_pos < _length && !IsHtmlWhitespace(_input[_pos]) && _input[_pos] != '>' && _input[_pos] != '/')
        {
            _pos++;
        }
        var tagName = SliceLowerAscii(nameStart, _pos);
        List<KeyValuePair<string, string>>? attrs = null;
        var selfClosing = false;

        while (_pos < _length)
        {
            SkipWhitespace();
            if (_pos >= _length)
            {
                break;
            }
            var ch = _input[_pos];
            if (ch == '>')
            {
                _pos++;
                break;
            }
            if (ch == '/')
            {
                _pos++;
                SkipWhitespace();
                if (_pos < _length && _input[_pos] == '>')
                {
                    selfClosing = true;
                    _pos++;
                    break;
                }
                continue;
            }

            // Read attribute name
            var attrNameStart = _pos;
            while (_pos < _length && !IsHtmlWhitespace(_input[_pos]) && _input[_pos] != '=' && _input[_pos] != '>' && _input[_pos] != '/')
            {
                _pos++;
            }
            if (_pos == attrNameStart)
            {
                _pos++;
                continue;
            }
            var attrName = SliceLowerAscii(attrNameStart, _pos);
            SkipWhitespace();

            var attrValue = string.Empty;
            if (_pos < _length && _input[_pos] == '=')
            {
                _pos++;
                SkipWhitespace();
                attrValue = ReadAttributeValue();
            }

            attrs ??= [];
            // Keep first occurrence per HTML5 spec
            var exists = false;
            for (var i = 0; i < attrs.Count; i++)
            {
                if (attrs[i].Key == attrName)
                {
                    exists = true;
                    break;
                }
            }
            if (!exists)
            {
                attrs.Add(new KeyValuePair<string, string>(attrName, attrValue));
            }
        }

        return new HtmlToken
        {
            Kind = HtmlTokenKind.StartTag,
            Name = tagName,
            Attributes = attrs,
            SelfClosing = selfClosing
        };
    }

    private string ReadAttributeValue()
    {
        if (_pos >= _length)
        {
            return string.Empty;
        }
        var ch = _input[_pos];
        if (ch is '"' or '\'')
        {
            var quote = ch;
            _pos++;
            var start = _pos;
            var stopSet = quote == '"' ? DoubleQuoteStopChars : SingleQuoteStopChars;
            var span = _input.AsSpan(_pos);
            var idx = span.IndexOfAny(stopSet);
            if (idx >= 0 && span[idx] == quote)
            {
                var fast = _input.Substring(_pos, idx);
                _pos += idx + 1;
                return fast;
            }
            var sb = new StringBuilder();
            while (_pos < _length && _input[_pos] != quote)
            {
                if (_input[_pos] == '&')
                {
                    sb.Append(ReadEntity(inAttribute: true));
                }
                else if (_input[_pos] == '\r')
                {
                    sb.Append('\n');
                    _pos++;
                    if (_pos < _length && _input[_pos] == '\n')
                    {
                        _pos++;
                    }
                }
                else
                {
                    sb.Append(_input[_pos]);
                    _pos++;
                }
            }
            if (_pos < _length)
            {
                _pos++;
            }
            return sb.ToString();
        }

        // Unquoted attribute value
        var uStart = _pos;
        var hasEntity = false;
        while (_pos < _length && !IsHtmlWhitespace(_input[_pos]) && _input[_pos] != '>')
        {
            if (_input[_pos] == '&')
            {
                hasEntity = true;
                break;
            }
            _pos++;
        }
        if (!hasEntity)
        {
            return _pos == uStart ? string.Empty : _input[uStart.._pos];
        }
        var uSb = new StringBuilder();
        if (_pos > uStart)
        {
            uSb.Append(_input, uStart, _pos - uStart);
        }
        while (_pos < _length && !IsHtmlWhitespace(_input[_pos]) && _input[_pos] != '>')
        {
            if (_input[_pos] == '&')
            {
                uSb.Append(ReadEntity(inAttribute: true));
            }
            else
            {
                uSb.Append(_input[_pos]);
                _pos++;
            }
        }
        return uSb.ToString();
    }

    private HtmlToken ReadEndTag()
    {
        _pos += 2; // skip </
        var nameStart = _pos;
        while (_pos < _length && !IsHtmlWhitespace(_input[_pos]) && _input[_pos] != '>' && _input[_pos] != '/')
        {
            _pos++;
        }
        var tagName = SliceLowerAscii(nameStart, _pos);
        while (_pos < _length && _input[_pos] != '>')
        {
            _pos++;
        }
        if (_pos < _length)
        {
            _pos++;
        }
        return new HtmlToken
        {
            Kind = HtmlTokenKind.EndTag,
            Name = tagName
        };
    }

    private string ReadRawText(string tagName, bool decodeEntities)
    {
        var start = _pos;
        var closeToken = "</" + tagName;
        var end = _length;
        var searchPos = _pos;

        while (searchPos < _length)
        {
            var idx = _input.IndexOf(closeToken, searchPos, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                break;
            }
            var afterPos = idx + closeToken.Length;
            if (afterPos >= _length || IsHtmlWhitespace(_input[afterPos]) || _input[afterPos] == '>' || _input[afterPos] == '/')
            {
                end = idx;
                break;
            }
            searchPos = afterPos;
        }

        if (end == start)
        {
            return string.Empty;
        }

        var rawSpan = _input.AsSpan(start, end - start);
        var needsProcessing = rawSpan.IndexOfAny(decodeEntities ? RawStopCrAmp : RawStopCr) >= 0;
        if (!needsProcessing)
        {
            _pos = end;
            return _input.Substring(start, end - start);
        }

        var sb = new StringBuilder(end - start);
        _pos = start;
        while (_pos < end)
        {
            if (decodeEntities && _input[_pos] == '&')
            {
                sb.Append(ReadEntity(inAttribute: false));
            }
            else if (_input[_pos] == '\r')
            {
                sb.Append('\n');
                _pos++;
                if (_pos < end && _input[_pos] == '\n')
                {
                    _pos++;
                }
            }
            else
            {
                var stop = _input.AsSpan(_pos, end - _pos).IndexOfAny(decodeEntities ? RawStopCrAmp : RawStopCr);
                if (stop < 0)
                {
                    sb.Append(_input, _pos, end - _pos);
                    _pos = end;
                }
                else
                {
                    sb.Append(_input, _pos, stop);
                    _pos += stop;
                }
            }
        }
        return sb.ToString();
    }

    private string SliceLowerAscii(int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            var c = _input[i];
            if (c >= 'A' && c <= 'Z')
            {
                return _input[start..end].ToLowerInvariant();
            }
        }
        return _input[start..end];
    }

    private string ReadEntity(bool inAttribute)
    {
        var start = _pos;
        _pos++; // skip &
        if (_pos >= _length)
        {
            return "&";
        }

        if (_input[_pos] == '#')
        {
            _pos++;
            var isHex = false;
            if (_pos < _length && _input[_pos] is 'x' or 'X')
            {
                isHex = true;
                _pos++;
            }
            var numStart = _pos;
            while (_pos < _length && (isHex ? IsHexDigit(_input[_pos]) : char.IsAsciiDigit(_input[_pos])))
            {
                _pos++;
            }
            if (_pos > numStart)
            {
                var numSpan = _input.AsSpan(numStart, _pos - numStart);
                var hasSemicolon = _pos < _length && _input[_pos] == ';';
                if (hasSemicolon)
                {
                    _pos++;
                }
                if (int.TryParse(numSpan, isHex ? NumberStyles.HexNumber : NumberStyles.Integer, CultureInfo.InvariantCulture, out var codePoint))
                {
                    return DecodeCodePoint(codePoint);
                }
            }
            _pos = start + 1;
            return "&";
        }

        // Named entity
        var nameStart = _pos;
        var maxLen = Math.Min(_length - _pos, 32);
        while (_pos - nameStart < maxLen && char.IsAsciiLetterOrDigit(_input[_pos]))
        {
            _pos++;
        }
        var hasSemi = _pos < _length && _input[_pos] == ';';
        var rawName = _input[nameStart.._pos];

        if (rawName.Length > 0 && NamedEntities.TryGetValue(rawName, out var decoded))
        {
            if (hasSemi)
            {
                _pos++;
                return decoded;
            }
            // Legacy entities without semicolon (avoid matching inside attribute query params like ?a=1&copy=2)
            if (inAttribute && _pos < _length && (char.IsAsciiLetterOrDigit(_input[_pos]) || _input[_pos] == '='))
            {
                _pos = start + 1;
                return "&";
            }
            if (LegacyNoSemicolonEntities.Contains(rawName))
            {
                return decoded;
            }
        }

        // Check prefix match for legacy entities without semicolon
        if (!hasSemi && rawName.Length > 0)
        {
            for (var len = Math.Min(rawName.Length - 1, 6); len >= 2; len--)
            {
                var prefix = rawName[..len];
                if (LegacyNoSemicolonEntities.Contains(prefix) && NamedEntities.TryGetValue(prefix, out var prefixDecoded))
                {
                    var nextPos = nameStart + len;
                    if (inAttribute && nextPos < _length && (char.IsAsciiLetterOrDigit(_input[nextPos]) || _input[nextPos] == '='))
                    {
                        break;
                    }
                    _pos = nextPos;
                    return prefixDecoded;
                }
            }
        }

        _pos = start + 1;
        return "&";
    }

    internal static string DecodeEntities(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('&'))
        {
            return text;
        }
        var tokenizer = new HtmlTokenizer(text);
        var sb = new StringBuilder(text.Length);
        while (tokenizer._pos < tokenizer._length)
        {
            if (tokenizer._input[tokenizer._pos] == '&')
            {
                sb.Append(tokenizer.ReadEntity(inAttribute: false));
            }
            else
            {
                sb.Append(tokenizer._input[tokenizer._pos]);
                tokenizer._pos++;
            }
        }
        return sb.ToString();
    }

    private static string DecodeCodePoint(int codePoint)
    {
        // HTML5 Windows-1252 remapping for C1 controls 0x80..0x9F
        codePoint = codePoint switch
        {
            0x00 => 0xFFFD,
            0x80 => 0x20AC,
            0x82 => 0x201A,
            0x83 => 0x0192,
            0x84 => 0x201E,
            0x85 => 0x2026,
            0x86 => 0x2020,
            0x87 => 0x2021,
            0x88 => 0x02C6,
            0x89 => 0x2030,
            0x8A => 0x0160,
            0x8B => 0x2039,
            0x8C => 0x0152,
            0x8E => 0x017D,
            0x91 => 0x2018,
            0x92 => 0x2019,
            0x93 => 0x201C,
            0x94 => 0x201D,
            0x95 => 0x2022,
            0x96 => 0x2013,
            0x97 => 0x2014,
            0x98 => 0x02DC,
            0x99 => 0x2122,
            0x9A => 0x0161,
            0x9B => 0x203A,
            0x9C => 0x0153,
            0x9E => 0x017E,
            0x9F => 0x0178,
            _ => codePoint
        };
        if (codePoint is < 0 or > 0x10FFFF or (>= 0xD800 and <= 0xDFFF))
        {
            return "\uFFFD";
        }
        return char.ConvertFromUtf32(codePoint);
    }

    private void SkipWhitespace()
    {
        while (_pos < _length && IsHtmlWhitespace(_input[_pos]))
        {
            _pos++;
        }
    }

    private bool StartsWith(string value)
    {
        if (_pos + value.Length > _length)
        {
            return false;
        }
        return string.Compare(_input, _pos, value, 0, value.Length, StringComparison.Ordinal) == 0;
    }

    private bool StartsWithIgnoreCase(string value)
    {
        if (_pos + value.Length > _length)
        {
            return false;
        }
        return string.Compare(_input, _pos, value, 0, value.Length, StringComparison.OrdinalIgnoreCase) == 0;
    }

    private static bool IsRawTextElement(string tagName)
        => tagName is "script" or "style" or "textarea" or "title" or "xmp" or "iframe" or "noembed" or "noframes";

    private static bool IsHtmlWhitespace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f';

    private static bool IsAsciiLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

    private static bool IsHexDigit(char c) => char.IsAsciiDigit(c) || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    private static readonly HashSet<string> LegacyNoSemicolonEntities = new(StringComparer.Ordinal)
    {
        "amp", "lt", "gt", "quot", "apos", "nbsp", "copy", "reg", "trade", "deg", "plusmn", "times", "divide"
    };

    private static readonly Dictionary<string, string> NamedEntities = new(StringComparer.Ordinal)
    {
        ["amp"] = "&", ["AMP"] = "&",
        ["lt"] = "<", ["LT"] = "<",
        ["gt"] = ">", ["GT"] = ">",
        ["quot"] = "\"", ["QUOT"] = "\"",
        ["apos"] = "'",
        ["nbsp"] = "\u00A0",
        ["iexcl"] = "\u00A1", ["cent"] = "\u00A2", ["pound"] = "\u00A3", ["curren"] = "\u00A4",
        ["yen"] = "\u00A5", ["brvbar"] = "\u00A6", ["sect"] = "\u00A7", ["uml"] = "\u00A8",
        ["copy"] = "\u00A9", ["COPY"] = "\u00A9", ["ordf"] = "\u00AA", ["laquo"] = "\u00AB",
        ["not"] = "\u00AC", ["shy"] = "\u00AD", ["reg"] = "\u00AE", ["REG"] = "\u00AE",
        ["macr"] = "\u00AF", ["deg"] = "\u00B0", ["plusmn"] = "\u00B1", ["sup2"] = "\u00B2",
        ["sup3"] = "\u00B3", ["acute"] = "\u00B4", ["micro"] = "\u00B5", ["para"] = "\u00B6",
        ["middot"] = "\u00B7", ["cedil"] = "\u00B8", ["sup1"] = "\u00B9", ["ordm"] = "\u00BA",
        ["raquo"] = "\u00BB", ["frac14"] = "\u00BC", ["frac12"] = "\u00BD", ["frac34"] = "\u00BE",
        ["iquest"] = "\u00BF", ["times"] = "\u00D7", ["divide"] = "\u00F7",
        ["ndash"] = "\u2013", ["mdash"] = "\u2014",
        ["lsquo"] = "\u2018", ["rsquo"] = "\u2019", ["sbquo"] = "\u201A",
        ["ldquo"] = "\u201C", ["rdquo"] = "\u201D", ["bdquo"] = "\u201E",
        ["dagger"] = "\u2020", ["Dagger"] = "\u2021", ["bull"] = "\u2022", ["hellip"] = "\u2026",
        ["permil"] = "\u2030", ["prime"] = "\u2032", ["Prime"] = "\u2033",
        ["lsaquo"] = "\u2039", ["rsaquo"] = "\u203A", ["oline"] = "\u203E", ["frasl"] = "\u2044",
        ["euro"] = "\u20AC", ["trade"] = "\u2122", ["TRADE"] = "\u2122",
        ["larr"] = "\u2190", ["uarr"] = "\u2191", ["rarr"] = "\u2192", ["darr"] = "\u2193",
        ["harr"] = "\u2194", ["crarr"] = "\u21B5",
        ["lArr"] = "\u21D0", ["uArr"] = "\u21D1", ["rArr"] = "\u21D2", ["dArr"] = "\u21D3", ["hArr"] = "\u21D4",
        ["forall"] = "\u2200", ["part"] = "\u2202", ["exist"] = "\u2203", ["empty"] = "\u2205",
        ["nabla"] = "\u2207", ["isin"] = "\u2208", ["notin"] = "\u2209", ["prod"] = "\u220F",
        ["sum"] = "\u2211", ["minus"] = "\u2212", ["lowast"] = "\u2217", ["radic"] = "\u221A",
        ["prop"] = "\u221D", ["infin"] = "\u221E", ["ang"] = "\u2220", ["and"] = "\u2227",
        ["or"] = "\u2228", ["cap"] = "\u2229", ["cup"] = "\u222A", ["int"] = "\u222B",
        ["there4"] = "\u2234", ["sim"] = "\u223C", ["cong"] = "\u2245", ["asymp"] = "\u2248",
        ["ne"] = "\u2260", ["equiv"] = "\u2261", ["le"] = "\u2264", ["ge"] = "\u2265",
        ["sub"] = "\u2282", ["sup"] = "\u2283", ["sube"] = "\u2286", ["supe"] = "\u2287",
        ["oplus"] = "\u2295", ["otimes"] = "\u2297", ["perp"] = "\u22A5", ["sdot"] = "\u22C5",
        ["lceil"] = "\u2308", ["rceil"] = "\u2309", ["lfloor"] = "\u230A", ["rfloor"] = "\u230B",
        ["lang"] = "\u27E8", ["rang"] = "\u27E9",
        ["loz"] = "\u25CA", ["spades"] = "\u2660", ["clubs"] = "\u2663", ["hearts"] = "\u2665", ["diams"] = "\u2666",
        ["check"] = "\u2713", ["checkmark"] = "\u2713", ["cross"] = "\u2717",
        ["ensp"] = "\u2002", ["emsp"] = "\u2003", ["thinsp"] = "\u2009",
        ["zwnj"] = "\u200C", ["zwj"] = "\u200D", ["lrm"] = "\u200E", ["rlm"] = "\u200F",
        ["alpha"] = "\u03B1", ["beta"] = "\u03B2", ["gamma"] = "\u03B3", ["delta"] = "\u03B4",
        ["epsilon"] = "\u03B5", ["pi"] = "\u03C0", ["sigma"] = "\u03C3", ["omega"] = "\u03C9",
        ["Delta"] = "\u0394", ["Sigma"] = "\u03A3", ["Omega"] = "\u03A9",
        ["Agrave"] = "\u00C0", ["Aacute"] = "\u00C1", ["Acirc"] = "\u00C2", ["Atilde"] = "\u00C3",
        ["Auml"] = "\u00C4", ["Aring"] = "\u00C5", ["AElig"] = "\u00C6", ["Ccedil"] = "\u00C7",
        ["Egrave"] = "\u00C8", ["Eacute"] = "\u00C9", ["Ecirc"] = "\u00CA", ["Euml"] = "\u00CB",
        ["Igrave"] = "\u00CC", ["Iacute"] = "\u00CD", ["Icirc"] = "\u00CE", ["Iuml"] = "\u00CF",
        ["Ntilde"] = "\u00D1", ["Ograve"] = "\u00D2", ["Oacute"] = "\u00D3", ["Ocirc"] = "\u00D4",
        ["Otilde"] = "\u00D5", ["Ouml"] = "\u00D6", ["Oslash"] = "\u00D8",
        ["Ugrave"] = "\u00D9", ["Uacute"] = "\u00DA", ["Ucirc"] = "\u00DB", ["Uuml"] = "\u00DC",
        ["szlig"] = "\u00DF",
        ["agrave"] = "\u00E0", ["aacute"] = "\u00E1", ["acirc"] = "\u00E2", ["atilde"] = "\u00E3",
        ["auml"] = "\u00E4", ["aring"] = "\u00E5", ["aelig"] = "\u00E6", ["ccedil"] = "\u00E7",
        ["egrave"] = "\u00E8", ["eacute"] = "\u00E9", ["ecirc"] = "\u00EA", ["euml"] = "\u00EB",
        ["igrave"] = "\u00EC", ["iacute"] = "\u00ED", ["icirc"] = "\u00EE", ["iuml"] = "\u00EF",
        ["ntilde"] = "\u00F1", ["ograve"] = "\u00F2", ["oacute"] = "\u00F3", ["ocirc"] = "\u00F4",
        ["otilde"] = "\u00F5", ["ouml"] = "\u00F6", ["oslash"] = "\u00F8",
        ["ugrave"] = "\u00F9", ["uacute"] = "\u00FA", ["ucirc"] = "\u00FB", ["uuml"] = "\u00FC",
        ["yuml"] = "\u00FF"
    };
}
