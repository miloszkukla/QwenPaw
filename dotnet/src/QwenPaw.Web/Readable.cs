using System.Globalization;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace QwenPaw.Web;

internal sealed class Readable(Uri source, CancellationToken token)
{
    internal const int Limit = 24000;
    private readonly StringBuilder _output = new();
    private readonly List<int?> _lists = [];
    private int _lines;
    private int _quote;
    private int _cell;
    private int _pre;
    private bool _space;
    private bool _truncated;

    internal static async Task<string> MarkdownAsync(string html, Uri url, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var count = 0;
        var parser = new HtmlParser(new HtmlParserOptions
        {
            IsScripting = false,
            SkipComments = true,
            SkipScriptText = true,
            MaximumDepth = 128,
            OnCreated = (_, _) =>
            {
                token.ThrowIfCancellationRequested();
                if (++count > 60000)
                    throw new WebFailure("The page contains too many elements.");
            }
        });
        using var document = await parser.ParseDocumentAsync(html, token).ConfigureAwait(false);
        var page = new Readable(url, token);
        if (!string.IsNullOrWhiteSpace(document.Title))
        {
            page.Write("# " + Line(document.Title, 200));
            page.Break(2);
        }
        if (document.Body is { } body)
            page.Visit(body, 0);
        return Bound(page._output.ToString().Trim(), page._truncated);
    }

    internal static string Line(string input, int limit)
    {
        var result = new StringBuilder();
        bool space = false;
        foreach (var c in input)
        {
            if (result.Length >= limit)
                break;
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                space = result.Length > 0;
                continue;
            }
            if (space)
                result.Append(' ');
            result.Append(c);
            space = false;
        }
        return Clip(result.ToString(), limit);
    }

    private static string Clip(string text, int length)
    {
        var end = Math.Min(text.Length, length);
        if (end > 0 && char.IsHighSurrogate(text[end - 1]))
            --end;
        return text[..end];
    }

    internal static string Bound(string text, bool truncated = false)
    {
        const string marker = "\n\n[Content truncated]";
        return text.Length <= Limit && !truncated ? text : Clip(text, Limit - marker.Length) + marker;
    }

    private void Break(int lines)
    {
        if (_cell > 0)
            _space = true;
        else
            _lines = Math.Max(_lines, lines);
    }

    private void Write(string text)
    {
        if (text.Length == 0)
            return;
        if (_lines != 0 && _output.Length > 0)
        {
            _output.Append('\n', _lines);
            if (_quote > 0)
                _output.Append('>', _quote).Append(' ');
        }
        else if (_space && _output.Length > 0 && !char.IsWhiteSpace(_output[^1]))
            _output.Append(' ');
        _lines = 0;
        _space = false;
        _output.Append(text);
    }

    private void Visit(INode node, int depth)
    {
        token.ThrowIfCancellationRequested();
        if (depth > 128 || _output.Length >= Limit)
        {
            _truncated = true;
            return;
        }
        if (node is IText text)
        {
            var data = text.Data;
            if (_pre > 0)
            {
                Write(Clip(data, Limit + 1));
                return;
            }
            if (data.Length > 0)
            {
                _space |= char.IsWhiteSpace(data[0]);
                Write(Line(data, Limit + 1));
                _space |= char.IsWhiteSpace(data[^1]);
            }
            return;
        }
        if (node is not IElement element || element.HasAttribute("hidden") ||
            element.GetAttribute("aria-hidden")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true)
            return;
        var tag = element.LocalName;
        if (tag is "script" or "style" or "title" or "template" or "noscript" or "iframe" or "object" or
            "embed" or "canvas" or "svg" or "video" or "audio" or "input" or "select" or "textarea" or "img")
            return;

        var marker = tag switch
        {
            "strong" or "b" => "**",
            "em" or "i" => "*",
            "del" or "s" or "strike" => "~~",
            "code" when _pre == 0 => "`",
            _ => ""
        };
        bool heading = tag is "h1" or "h2" or "h3" or "h4" or "h5" or "h6";
        bool block = heading || tag is "p" or "div" or "section" or "article" or "main" or "header" or "footer"
            or "nav" or "aside" or "figure" or "details" or "summary" or "table" or "pre" or "blockquote";
        if (block)
            Break(tag == "p" && _lists.Count > 0 ? 1 : 2);
        if (heading)
            Write(new string('#', tag[1] - '0') + " ");

        string? link = null;
        switch (tag)
        {
            case "br": Break(Math.Min(2, _lines + 1)); return;
            case "hr": Break(2); Write("---"); Break(2); return;
            case "pre": Write("```\n"); _pre++; break;
            case "blockquote":
                if (_output.Length == 0)
                    Write("> ");
                _quote++;
                break;
            case "ul":
            case "ol":
                Break(_lists.Count == 0 ? 2 : 1);
                int start = int.TryParse(element.GetAttribute("start"), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var value) ? value : 1;
                _lists.Add(tag == "ol" ? start : null);
                break;
            case "li":
                Break(1);
                var prefix = new string(' ', Math.Max(0, _lists.Count - 1) * 2);
                if (_lists.Count > 0 && _lists[^1] is { } number)
                {
                    Write(prefix + number.ToString(CultureInfo.InvariantCulture) + ". ");
                    _lists[^1] = number + 1;
                }
                else
                    Write(prefix + "* ");
                break;
            case "tr": Break(1); Write("|"); break;
            case "th":
            case "td": _cell++; _space = true; break;
            case "a":
                if (element.GetAttribute("href") is { Length: > 0 and <= 4096 } href && !href.StartsWith('#') &&
                    Uri.TryCreate(source, href, out var target) && PublicNetwork.IsPublic(target))
                {
                    link = target.AbsoluteUri.Replace("(", "%28").Replace(")", "%29");
                    Write("[");
                }
                break;
        }
        Write(marker);
        foreach (var child in element.ChildNodes)
        {
            Visit(child, depth + 1);
            if (_truncated)
                return;
        }
        if (marker.Length > 0 || link != null)
        {
            var space = _space;
            _space = false;
            Write(link == null ? marker : "](" + link + ")");
            _space = space;
        }

        switch (tag)
        {
            case "pre":
                _pre--;
                Write(_output[^1] == '\n' ? "```" : "\n```");
                break;
            case "blockquote": _quote--; break;
            case "ul":
            case "ol":
                _lists.RemoveAt(_lists.Count - 1);
                Break(_lists.Count == 0 ? 2 : 1);
                break;
            case "th":
            case "td": _cell--; _space = false; Write(" |"); break;
        }
        if (block)
            Break(2);
    }
}
