namespace QwenPaw.Desktop;

internal enum CodeToken { Keyword, Type, String, Number, Comment, Property, Added, Removed }

internal readonly record struct CodeSpan(int Start, int Length, CodeToken Kind);

/// <summary>Lexical hints for a fenced code block. Every position refers to the original UTF-16 text.</summary>
internal static class CodeSyntax
{
    private static readonly Dictionary<string, CodeToken> CSharp = Words(
        "abstract as async await base break case catch checked class const continue default delegate do else enum event " +
        "explicit extern false finally fixed for foreach get global goto if implicit in init interface internal is lock " +
        "namespace new not null operator out override params partial private protected public readonly record ref " +
        "required return sealed set static struct switch this throw true try typeof unchecked unsafe using var virtual " +
        "volatile when where while with yield",
        "bool byte char decimal double dynamic float int long nint nuint object sbyte short string uint ulong ushort void");
    private const string JsKeywords = "async await break case catch class const continue debugger default delete do else " +
        "export extends false finally for from function get if import in instanceof let new null of return set static " +
        "super switch this throw true try typeof undefined var void while with yield";
    private static readonly Dictionary<string, CodeToken> JavaScript = Words(JsKeywords);
    private static readonly Dictionary<string, CodeToken> TypeScript = Words(
        JsKeywords + " abstract as declare enum implements infer interface is keyof namespace private protected public " +
        "readonly satisfies type", "any bigint boolean never number object string symbol unknown");
    private static readonly Dictionary<string, CodeToken> Python = Words(
        "False None True and as assert async await break case class continue def del elif else except finally for from " +
        "global if import in is lambda match nonlocal not or pass raise return try while with yield",
        "bool bytes complex dict float int list object set str tuple");
    private static readonly Dictionary<string, CodeToken> Json = Words("true false null");
    private static readonly Dictionary<string, CodeToken> Sql = Words(
        "all alter and as asc begin between by case check column commit constraint create database default delete desc " +
        "distinct drop else end except exists false foreign from full group having in index inner insert into is join " +
        "key left like limit not null offset on or order outer over primary references right rollback select set table " +
        "then true union unique update values view when where with",
        "bigint blob boolean char date datetime decimal float int integer numeric real text time timestamp varchar", true);
    private static readonly Dictionary<string, CodeToken> Bash = Words(
        "break case continue declare do done echo elif else esac exit export fi for function if in local printf read " +
        "readonly return select set shift source then trap unset until while");

    private static Dictionary<string, CodeToken> Words(string keywords, string types = "", bool ignoreCase = false)
    {
        var words = new Dictionary<string, CodeToken>(ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var word in keywords.Split(' ')) words.Add(word, CodeToken.Keyword);
        foreach (var word in types.Split(' ', StringSplitOptions.RemoveEmptyEntries)) words.Add(word, CodeToken.Type);
        return words;
    }

    internal static IReadOnlyList<CodeSpan> Highlight(string language, string source)
    {
        if (source is not { Length: > 0 and <= 16_384 }) return [];
        var words = language switch
        {
            "csharp" => CSharp,
            "javascript" => JavaScript,
            "typescript" => TypeScript,
            "python" => Python,
            "json" => Json,
            "sql" => Sql,
            "bash" => Bash,
            _ => null
        };
        if (words == null && language is not ("html" or "xml" or "diff")) return [];

        var scanner = new Scanner(language, source, words);
        var spans = new List<CodeSpan>();
        while (scanner.Position < source.Length)
        {
            int start = scanner.Position;
            var kind = scanner.Next();
            if (kind == null) continue;
            if (spans.Count == 600) return [];
            spans.Add(new(start, scanner.Position - start, kind.Value));
        }
        return spans;
    }

    private sealed class Scanner(string language, string source, Dictionary<string, CodeToken>? words)
    {
        private int _i;
        private bool _inTag, _tagName, _value;
        private readonly bool _js = language is "javascript" or "typescript";
        internal int Position => _i;

        private char Peek(int offset = 0) => _i + offset < source.Length ? source[_i + offset] : '\0';
        private bool Starts(string value) => source.AsSpan(_i).StartsWith(value, StringComparison.Ordinal);

        internal CodeToken? Next()
        {
            if (language == "diff") return Diff();
            if (language is "xml" or "html") return Markup();

            int start = _i;
            char c = Peek();
            if (language == "python" && c == '#' || language == "sql" && Starts("--") ||
                language == "bash" && c == '#' && (_i == 0 || char.IsWhiteSpace(source[_i - 1]) ||
                    ";|&()".Contains(source[_i - 1])) || (_js || language == "csharp") && Starts("//"))
            {
                EndLine();
                return CodeToken.Comment;
            }
            if ((_js || language is "csharp" or "sql") && Starts("/*"))
                return Delimited(2, "*/", CodeToken.Comment);

            if (language == "csharp")
            {
                if (Starts("@$\"") || Starts("$@\"") || Starts("@\""))
                {
                    _i += Peek(1) == '"' ? 1 : 2;
                    return Quote('"', doubled: true, multiline: true);
                }
                if (c == '@')
                {
                    _i++;
                    SkipWord();
                    return null;
                }
                if (c == '$' && Peek(1) == '"') _i++;
            }
            if (language == "bash")
            {
                if (c == '\\')
                {
                    _i = Math.Min(source.Length, _i + 2);
                    return null;
                }
                if (c == '$')
                {
                    int prefix = Peek(1) == '{' ? 2 : 1;
                    if (IsWord(prefix))
                    {
                        _i += prefix;
                        SkipWord();
                        if (prefix == 2 && Peek() == '}') _i++;
                        return CodeToken.Property;
                    }
                }
            }

            c = Peek();
            if (c == '"' || c == '\'' && language != "json" || c == '`' && (_js || language is "bash" or "sql") ||
                c == '[' && language == "sql")
            {
                if (language == "sql")
                    return Quote(c == '[' ? ']' : c, doubled: true, multiline: true,
                        kind: c == '\'' ? CodeToken.String : CodeToken.Property);
                if ((language == "python" || language == "csharp" && c == '"') && Peek(1) == c && Peek(2) == c)
                    return Quote(c, triple: true, escapes: language == "python");
                return Quote(c, multiline: language == "bash" || c == '`', escapes: language != "bash" || c != '\'');
            }
            if (char.IsAsciiDigit(c) || c == '-' && language == "json" && char.IsAsciiDigit(Peek(1)) ||
                c == '.' && language is not ("json" or "bash") && char.IsAsciiDigit(Peek(1)))
                return Number();
            if (!IsWord())
            {
                _i++;
                return null;
            }
            SkipWord();
            var word = source.AsSpan(start, _i - start);
            if (language == "python" && Peek() is '\'' or '"' && word is "r" or "f" or "b" or "u" or "fr" or "rf" or "br" or "rb")
                return Quote(Peek(), escapes: true, triple: Peek(1) == Peek() && Peek(2) == Peek());
            if (language == "bash" && Peek() == '=') return CodeToken.Property;
            if (words!.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(word, out var token)) return token;
            if (_js && ColonFollows()) return CodeToken.Property;
            return (_js || language is "csharp" or "python") && char.IsUpper(source, start) ? CodeToken.Type : null;
        }

        private bool IsWord(int offset = 0)
        {
            char c = Peek(offset);
            if (char.IsAscii(c)) return char.IsAsciiLetterOrDigit(c) || c == '_' || _js && c == '$';
            return char.IsLetterOrDigit(source, _i + offset) || char.GetUnicodeCategory(source, _i + offset) is
                System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark;
        }

        private void SkipWord(bool markup = false)
        {
            while (IsWord() || markup && Peek() is '-' or '.' or ':')
                _i += char.IsSurrogatePair(source, _i) ? 2 : 1;
        }

        private bool ColonFollows()
        {
            int next = _i;
            while (next < source.Length && char.IsWhiteSpace(source[next])) next++;
            return next < source.Length && source[next] == ':';
        }

        private CodeToken Quote(char end, bool escapes = false, bool doubled = false, bool multiline = false,
            bool triple = false, CodeToken kind = CodeToken.String)
        {
            _i += triple ? 3 : 1;
            while (_i < source.Length)
            {
                char c = Peek();
                if (!multiline && !triple && c is '\r' or '\n') break;
                _i++;
                if (escapes && c == '\\' && _i < source.Length)
                    _i += Peek() == '\r' && Peek(1) == '\n' ? 2 : 1;
                else if (c == end)
                {
                    if (doubled && Peek() == end) _i++;
                    else
                    {
                        if (triple)
                        {
                            if (Peek() != end || Peek(1) != end) continue;
                            _i += 2;
                        }
                        return (language == "json" || _js) && ColonFollows() ? CodeToken.Property : kind;
                    }
                }
            }
            return kind;
        }

        private CodeToken Number()
        {
            if (Peek() == '-') _i++;
            char prefix = Peek(1);
            if (language != "json" && Peek() == '0' && RadixDigit(prefix, Peek(2)))
            {
                _i += 2;
                while (RadixDigit(prefix, Peek()) || Peek() == '_') _i++;
            }
            else
            {
                Digits();
                if (Peek() == '.' && char.IsAsciiDigit(Peek(1)))
                {
                    _i++;
                    Digits();
                }
                if (Peek() is 'e' or 'E')
                {
                    int offset = Peek(1) is '+' or '-' ? 2 : 1;
                    if (char.IsAsciiDigit(Peek(offset)))
                    {
                        _i += offset;
                        Digits();
                    }
                }
            }
            if (language == "csharp" && Peek() is 'u' or 'U' or 'l' or 'L')
            {
                bool unsigned = Peek() is 'u' or 'U';
                _i++;
                if (unsigned ? Peek() is 'l' or 'L' : Peek() is 'u' or 'U') _i++;
            }
            else if (language == "csharp" && Peek() is 'f' or 'F' or 'd' or 'D' or 'm' or 'M' ||
                language == "python" && Peek() is 'j' or 'J' || _js && Peek() == 'n') _i++;
            return CodeToken.Number;
        }

        private static bool RadixDigit(char prefix, char c) => prefix switch
        {
            'x' or 'X' => char.IsAsciiHexDigit(c),
            'o' or 'O' => c is >= '0' and <= '7',
            'b' or 'B' => c is '0' or '1',
            _ => false
        };

        private void Digits()
        {
            while (char.IsAsciiDigit(Peek()) || language != "json" && Peek() == '_') _i++;
        }

        private void EndLine()
        {
            while (_i < source.Length && Peek() is not ('\n' or '\r')) _i++;
        }

        private CodeToken? Diff()
        {
            char first = Peek();
            _i++;
            if (first is '\r' or '\n') return null;
            EndLine();
            return first switch
            {
                '+' => CodeToken.Added,
                '-' => CodeToken.Removed,
                '@' => CodeToken.Keyword,
                _ => null
            };
        }

        private CodeToken Delimited(int opening, string end, CodeToken kind)
        {
            _i += opening;
            int close = source.IndexOf(end, _i, StringComparison.Ordinal);
            _i = close < 0 ? source.Length : close + end.Length;
            return kind;
        }

        private CodeToken? Markup()
        {
            if (Starts("<!--")) return Delimited(4, "-->", CodeToken.Comment);
            if (Starts("<![CDATA[")) return Delimited(9, "]]>", CodeToken.String);
            if (Peek() == '<')
            {
                _i++;
                if (Peek() is '/' or '!' or '?') _i++;
                _value = false;
                _inTag = _tagName = IsWord();
                return null;
            }
            if (Peek() == '>') _inTag = _value = false;
            if (_inTag)
            {
                if (Peek() is '"' or '\'')
                {
                    _value = false;
                    return Quote(Peek(), multiline: true);
                }
                if (_value && !char.IsWhiteSpace(Peek()) && !Starts("/>"))
                {
                    _value = false;
                    while (_i < source.Length && !char.IsWhiteSpace(Peek()) && Peek() != '>' && !Starts("/>")) _i++;
                    return CodeToken.String;
                }
                if (IsWord())
                {
                    SkipWord(markup: true);
                    bool name = _tagName;
                    _tagName = false;
                    return name ? CodeToken.Type : CodeToken.Property;
                }
                if (Peek() == '=') _value = true;
            }
            _i++;
            return null;
        }
    }
}
