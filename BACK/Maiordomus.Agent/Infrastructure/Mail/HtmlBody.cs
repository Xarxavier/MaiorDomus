using System.Text;
using MimeKit.Text;

namespace Maiordomus.Agent.Infrastructure.Mail;

/// <summary>The text a reader of an HTML email sees, what it hides from them, and its links.</summary>
/// <param name="Unparsed">Part of the document could not be checked; that part is in <see cref="Hidden"/> (or nowhere), never in <see cref="Visible"/>.</param>
/// <param name="LinksTruncated">More links than the cap: the ones past it were not checked.</param>
/// <param name="UncheckedCss">A style rule that could hide text could not be applied (unsupported selector, or a cap).</param>
internal sealed record HtmlBodyText(
    string Visible,
    string Hidden,
    int HiddenChunks,
    int Comments,
    IReadOnlyList<MailLink> Links,
    bool Unparsed,
    bool LinksTruncated = false,
    bool UncheckedCss = false);

/// <summary>
/// Splits an HTML body into what a mail client shows and what it hides, with MimeKit's tokenizer (linear, no regex).
/// Hidden means: inside an element hidden by its tag (<c>template</c>, <c>noscript</c>, <c>title</c>, media and
/// <c>object</c> fallback content, a closed <c>details</c> outside its summary), by an attribute (<c>hidden</c>,
/// <c>aria-hidden="true"</c>) or by its style (see <see cref="StyleHiding"/> and <see cref="StyleColor"/>), from the
/// inline <c>style</c> or from <c>&lt;style&gt;</c> rules anywhere in the document. The style is evaluated three ways, and
/// text hidden by any of them counts as hidden: inline only (clients that drop <c>&lt;style&gt;</c>), with the
/// unconditional rules, and with every rule (<c>@media</c> included). So a rule can never un-hide text another reading
/// hides. Comments with text count as hidden too. When something cannot be evaluated the text is treated as hidden or the
/// mail is flagged: hidden text is an injection channel, so better to flag than to miss.
/// </summary>
internal static class HtmlBody
{
    /// <summary>Open elements tracked. Text inside deeper elements cannot be checked: it counts as hidden (fail closed).</summary>
    public const int MaxDepth = 256;

    /// <summary>How far back an end tag looks for its start tag; unmatched end tags are ignored.</summary>
    private const int MaxPopSearch = 32;

    private const int MaxHiddenKept = 4000;
    public const int MaxLinks = 200;
    private const int MaxClassTokens = 32;
    private const int MaxPending = 32;
    private const int MaxStyleBlockChars = 200_000;

    /// <summary>Selector compound checks for a whole document; past it the rest of the document counts as hidden.</summary>
    public const long MaxMatchWork = 4_000_000;

    private static readonly HashSet<string> VoidElements = new(StringComparer.Ordinal)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
    };

    private static readonly HashSet<string> BreakElements = new(StringComparer.Ordinal)
    {
        "br", "p", "div", "li", "tr", "h1", "h2", "h3", "h4", "h5", "h6", "table", "ul", "ol", "blockquote", "hr", "section", "article",
    };

    /// <summary>Elements whose content a mail client does not render as text (fallback content included).</summary>
    private static readonly HashSet<string> HiddenElements = new(StringComparer.Ordinal)
    {
        "template", "noscript", "title", "canvas", "video", "audio", "object", "iframe", "select", "datalist", "desc", "metadata",
        "noframes", "noembed", "rp",
    };

    /// <summary>Start tags that close an open element (HTML's implied end tags), and the elements that stop the search.</summary>
    private static readonly Dictionary<string, (string[] Closes, string[] Boundaries)> ImpliedEnds = new(StringComparer.Ordinal)
    {
        ["li"] = (["li"], ["ul", "ol", "menu", "table"]),
        ["dt"] = (["dt", "dd"], ["dl", "table"]),
        ["dd"] = (["dt", "dd"], ["dl", "table"]),
        ["tr"] = (["tr"], ["table", "thead", "tbody", "tfoot"]),
        ["td"] = (["td", "th"], ["tr", "table"]),
        ["th"] = (["td", "th"], ["tr", "table"]),
        ["thead"] = (["thead", "tbody", "tfoot"], ["table"]),
        ["tbody"] = (["thead", "tbody", "tfoot"], ["table"]),
        ["tfoot"] = (["thead", "tbody", "tfoot"], ["table"]),
        ["option"] = (["option"], ["select", "datalist", "optgroup"]),
        ["optgroup"] = (["optgroup"], ["select"]),
    };

    /// <summary>Block starts that close an open <c>p</c>.</summary>
    private static readonly HashSet<string> ClosesParagraph = new(StringComparer.Ordinal)
    {
        "p", "div", "ul", "ol", "dl", "table", "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "section", "article", "pre",
        "form", "hr", "header", "footer", "nav", "aside", "main", "address", "fieldset", "figure", "details",
    };

    private static readonly string[] ParagraphBoundaries = ["table", "td", "th", "button", "template", "object", "li"];

    public static HtmlBodyText Extract(string html, CancellationToken ct = default)
    {
        var sheet = new StyleSheet();
        try
        {
            // Rules anywhere in the document apply to every element: collect them all first.
            if (html.Contains("<style", StringComparison.OrdinalIgnoreCase))
            {
                CollectStyles(html, sheet, ct);
            }

            return new Walker(sheet, ct).Run(html);
        }
        catch (FormatException)
        {
            return Unreadable(sheet);
        }
    }

    /// <summary>Past the tokenizer's limits: nothing could be checked, so no text is released, only the flag.</summary>
    internal static HtmlBodyText Unreadable(StyleSheet sheet) =>
        new(string.Empty, string.Empty, 0, 0, [], Unparsed: true, UncheckedCss: sheet.Unchecked);

    private static void CollectStyles(string html, StyleSheet sheet, CancellationToken ct)
    {
        var tokenizer = new HtmlTokenizer(new StringReader(html)) { DecodeCharacterReferences = false };
        var css = new StringBuilder();
        var inStyle = false;
        var tokens = 0;
        while (tokenizer.ReadNextToken(out var token))
        {
            if ((++tokens & 255) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            switch (token)
            {
                case HtmlTagToken tag when tag.Name.Equals("style", StringComparison.OrdinalIgnoreCase):
                    if (tag.IsEndTag && inStyle)
                    {
                        sheet.Add(css.ToString(), ct);
                        css.Clear();
                    }

                    inStyle = !tag.IsEndTag && !tag.IsEmptyElement;
                    break;
                case HtmlDataToken data when inStyle:
                    if (css.Length < MaxStyleBlockChars)
                    {
                        css.Append(data.Data);
                    }

                    break;
            }
        }

        if (inStyle)
        {
            sheet.Add(css.ToString(), ct);
        }
    }

    /// <summary>One pass over the tokens with the stack of open elements.</summary>
    private sealed class Walker(StyleSheet sheet, CancellationToken ct)
    {
        private readonly StringBuilder _visible = new();
        private readonly StringBuilder _hidden = new();
        private readonly List<MailLink> _links = [];
        private readonly List<Frame> _stack = [Frame.Root];
        private int _hiddenChunks;
        private int _comments;
        private int _overflow;

        /// <summary>Hidden elements popped by a misnested end tag, and the stack position they logically sit at.</summary>
        private readonly List<(string Name, int Depth)> _pending = [];
        private bool _failClosed;
        private bool _unparsed;
        private bool _linksTruncated;
        private long _budget = MaxMatchWork;
        private string? _rawTextElement;

        public HtmlBodyText Run(string html)
        {
            var tokenizer = new HtmlTokenizer(new StringReader(html)) { DecodeCharacterReferences = true };
            var tokens = 0;
            while (tokenizer.ReadNextToken(out var token))
            {
                if ((++tokens & 255) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                switch (token)
                {
                    case HtmlTagToken { IsEndTag: true } end:
                        EndTag(end.Name.ToLowerInvariant());
                        break;
                    case HtmlTagToken start:
                        StartTag(start.Name.ToLowerInvariant(), start);
                        break;
                    case HtmlDataToken when _rawTextElement is not null || token.Kind == HtmlTokenKind.ScriptData:
                        break;
                    case HtmlDataToken data:
                        Text(data.Data);
                        break;
                    case HtmlCommentToken comment when comment.Comment.Any(char.IsLetter):
                        _comments++;
                        Keep(comment.Comment);
                        break;
                }
            }

            while (_stack.Count > 1)
            {
                CloseAt(_stack.Count - 1);
            }

            return new HtmlBodyText(MailText.Normalize(_visible.ToString()), _hidden.ToString().Trim(), _hiddenChunks, _comments, _links,
                _unparsed, _linksTruncated, sheet.Unchecked);
        }

        private bool HiddenNow => _stack[^1].Hidden || _stack[^1].ColorHidden || _pending.Count > 0 || _overflow > 0 || _failClosed;

        private void StartTag(string name, HtmlTagToken tag)
        {
            var parent = _stack[^1];
            if (name is "style" or "script")
            {
                _rawTextElement = name;
            }

            if (BreakElements.Contains(name))
            {
                (HiddenNow ? _hidden : _visible).Append('\n');
            }

            // HTML ignores the self-closing flag on HTML elements (<div/> opens a div); only SVG and MathML honor it.
            var foreign = parent.Foreign || name is "svg" or "math";
            var empty = VoidElements.Contains(name) || (tag.IsEmptyElement && foreign);
            if (_overflow > 0)
            {
                _overflow += empty ? 0 : 1;
                return;
            }

            if (empty)
            {
                return;
            }

            ImplyEnd(name);
            if (_stack.Count > MaxDepth)
            {
                // Too deep to evaluate: the rest of the document counts as hidden (end tags past this point cannot be
                // matched reliably) and the mail is flagged.
                _overflow = 1;
                _failClosed = true;
                _unparsed = true;
                return;
            }

            _stack.Add(Open(name, tag, _stack[^1], foreign));
        }

        private void EndTag(string name)
        {
            if (_rawTextElement == name)
            {
                _rawTextElement = null;
            }

            var wasHidden = HiddenNow;
            if (_overflow > 0)
            {
                _overflow--;
                return;
            }

            var index = -1;
            for (var i = _stack.Count - 1; i >= 1 && i >= _stack.Count - MaxPopSearch; i--)
            {
                if (_stack[i].Name == name)
                {
                    index = i;
                    break;
                }
            }

            var pending = _pending.FindLastIndex(p => p.Name == name);
            if (pending >= 0 && (index < 0 || index < _pending[pending].Depth))
            {
                // The end tag of a hidden element cut loose by a misnested end tag: its hiddenness ends here.
                _pending.RemoveAt(pending);
            }
            else if (index >= 1)
            {
                // A browser keeps elements a misnested end tag would pop (the adoption agency algorithm moves block
                // elements out, formatting elements are reconstructed): a hidden one stays in force until its own end tag.
                for (var j = index + 1; j < _stack.Count; j++)
                {
                    if (_stack[j].Hidden || _stack[j].ColorHidden)
                    {
                        _pending.Add((_stack[j].Name, index));
                    }
                }

                CloseAt(index);
                if (_pending.Count > MaxPending)
                {
                    _failClosed = true;
                    _unparsed = true;
                }
            }

            if (BreakElements.Contains(name))
            {
                (wasHidden ? _hidden : _visible).Append('\n');
            }
        }

        private void Text(string text)
        {
            if (HiddenNow)
            {
                if (!string.IsNullOrWhiteSpace(text))
                {
                    _hiddenChunks++;
                    Keep(text);
                }
            }
            else
            {
                _visible.Append(text);
            }

            // Text of a link, for comparing what it shows with where it goes.
            for (var i = _stack.Count - 1; i >= 1 && i >= _stack.Count - MaxPopSearch; i--)
            {
                if (_stack[i].Href is not null)
                {
                    if (_stack[i].LinkText!.Length < 300)
                    {
                        _stack[i].LinkText!.Append(text);
                    }

                    break;
                }
            }
        }

        private void Keep(string text)
        {
            if (_hidden.Length < MaxHiddenKept)
            {
                _hidden.Append(text).Append(' ');
            }
        }

        private void ImplyEnd(string name)
        {
            if (!ImpliedEnds.TryGetValue(name, out var rule))
            {
                if (!ClosesParagraph.Contains(name))
                {
                    return;
                }

                rule = (["p"], ParagraphBoundaries);
            }

            var (closes, boundaries) = rule;

            for (var i = _stack.Count - 1; i >= 1 && i >= _stack.Count - 16; i--)
            {
                var open = _stack[i].Name;
                if (Array.IndexOf(boundaries, open) >= 0)
                {
                    return;
                }

                if (Array.IndexOf(closes, open) >= 0)
                {
                    CloseAt(i);
                    return;
                }
            }
        }

        /// <summary>Closes the element at <paramref name="index"/> and everything opened inside it, collecting their links.</summary>
        private void CloseAt(int index)
        {
            for (var j = _stack.Count - 1; j >= index; j--)
            {
                if (_stack[j].Href is not { } href)
                {
                    continue;
                }

                if (_links.Count >= MaxLinks)
                {
                    _linksTruncated = true;
                    continue;
                }

                _links.Add(new MailLink(href, _stack[j].LinkText!.ToString()));
            }

            _stack.RemoveRange(index, _stack.Count - index);

            // Cut-loose hidden elements that sat inside the closed one end with it.
            _pending.RemoveAll(p => p.Depth > index);
        }

        private Frame Open(string name, HtmlTagToken tag, Frame parent, bool foreign)
        {
            string? id = null, style = null, href = null;
            string? backgroundHint = null, colorHint = null;
            var classes = Array.Empty<string>();
            var hiddenAttribute = false;
            var open = false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var attribute in tag.Attributes)
            {
                var attributeName = attribute.Name.ToLowerInvariant();
                // Like a browser, the first of duplicate attributes wins (a second style="" is ignored).
                if (!seen.Add(attributeName))
                {
                    continue;
                }

                var value = attribute.Value ?? string.Empty;
                switch (attributeName)
                {
                    case "id":
                        id = value.Trim().ToLowerInvariant();
                        break;
                    case "class":
                        classes = value.ToLowerInvariant()
                            .Split([' ', '\t', '\n', '\r', '\f'], StringSplitOptions.RemoveEmptyEntries)
                            .Distinct(StringComparer.Ordinal).Take(MaxClassTokens).ToArray();
                        break;
                    case "style":
                        style = value;
                        break;
                    case "hidden":
                        hiddenAttribute = true;
                        break;
                    case "aria-hidden" when value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase):
                        hiddenAttribute = true;
                        break;
                    case "href" when name == "a":
                        href = value.Trim();
                        break;
                    case "bgcolor":
                        backgroundHint = value;
                        break;
                    case "color" when name == "font":
                        colorHint = value;
                        break;
                    case "text" when name == "body":
                        colorHint = value;
                        break;
                    case "open" when name is "details" or "dialog":
                        open = true;
                        break;
                }
            }

            var frame = new Frame(name, string.IsNullOrEmpty(id) ? null : id, classes, foreign, href, href is null ? null : new StringBuilder());
            var inline = style is null ? [] : CssText.ParseDeclarations(style, StyleHiding.IsRelevant);
            List<CssSelector> matched = [];
            if (!_failClosed)
            {
                try
                {
                    matched = sheet.Match(frame, _stack, ref _budget, ct);
                }
                catch (StyleBudgetExceededException)
                {
                    // Not evaluated: everything from here on counts as hidden, and the mail is flagged.
                    _failClosed = true;
                    _unparsed = true;
                }
            }

            var styleHidden = false;
            var colorHidden = false;
            var hintedColor = StyleColor.ParseAttribute(colorHint) ?? (href is not null ? StyleColor.Link : (StyleColor?)null);
            var hintedBackground = StyleColor.ParseAttribute(backgroundHint);
            for (var world = 0; world < Frame.Worlds; world++)
            {
                var computed = Cascade(inline, matched, world);
                styleHidden |= StyleHiding.Hides(computed);
                var state = Colors(computed, parent.World[world], hintedColor, hintedBackground);
                frame.World[world] = state;
                // World 0 ignores <style>, so its colors would be wrong for any designed mail: only hiding counts there.
                colorHidden |= world > 0 && state.Hides;
            }

            var baseHidden = parent.Hidden;
            if (parent.ClosedDetails)
            {
                if (name == "summary" && !parent.SummarySeen)
                {
                    parent.SummarySeen = true;
                    baseHidden = parent.SummaryHidden;
                }
                else
                {
                    baseHidden = true;
                }
            }

            // A dialog without "open" is display:none in every browser's user-agent stylesheet.
            var hidden = baseHidden || HiddenElements.Contains(name) || (name == "dialog" && !open) || hiddenAttribute || styleHidden;
            frame.ClosedDetails = name == "details" && !open;
            frame.SummaryHidden = hidden;
            frame.Hidden = hidden || frame.ClosedDetails;
            frame.ColorHidden = colorHidden;
            return frame;
        }

        /// <summary>
        /// The winning value per property: <c>!important</c> first, then inline over rules over presentational hints, then
        /// specificity, then source order. World 0 has no rules, world 1 only unconditional ones, world 2 all of them.
        /// </summary>
        private static Dictionary<string, string> Cascade(List<CssDeclaration> inline, List<CssSelector> matched, int world)
        {
            var winners = new Dictionary<string, (string Value, bool Important, int Origin, int Specificity, long Order)>(StringComparer.Ordinal);

            void Consider(CssDeclaration declaration, int origin, int specificity, long order)
            {
                if (!winners.TryGetValue(declaration.Property, out var current)
                    || (declaration.Important, origin, specificity, order).CompareTo((current.Important, current.Origin, current.Specificity, current.Order)) > 0)
                {
                    winners[declaration.Property] = (declaration.Value, declaration.Important, origin, specificity, order);
                }
            }

            if (world > 0)
            {
                foreach (var selector in matched)
                {
                    if (world == 1 && selector.Rule.Conditional)
                    {
                        continue;
                    }

                    var declarations = selector.Rule.Declarations;
                    for (var i = 0; i < declarations.Count; i++)
                    {
                        Consider(declarations[i], 1, selector.Specificity, ((long)selector.Rule.Order * 1024) + i);
                    }
                }
            }

            for (var i = 0; i < inline.Count; i++)
            {
                Consider(inline[i], 2, 0, i);
            }

            var computed = new Dictionary<string, string>(winners.Count, StringComparer.Ordinal);
            foreach (var (property, winner) in winners)
            {
                computed[property] = winner.Value;
            }

            return computed;
        }

        /// <summary>Text and background color and opacity, inherited from the parent where the element sets none.</summary>
        private static WorldState Colors(Dictionary<string, string> style, WorldState parent, StyleColor? colorHint, StyleColor? backgroundHint)
        {
            StyleColor? Value(string property, StyleColor current) =>
                style.TryGetValue(property, out var value) ? value is "currentcolor" or "inherit" ? current : StyleColor.Parse(value) : null;

            var color = Value("color", parent.Text) ?? colorHint ?? parent.Text;
            var text = Value("-webkit-text-fill-color", color) ?? color;
            var own = Value("background-color", color) ?? backgroundHint;
            var background = own is { IsTransparent: false } solid ? solid : parent.Background;
            var opacity = parent.Opacity * (style.TryGetValue("opacity", out var raw) && StyleHiding.Length(raw) is { } o
                ? Math.Clamp(o.Unit == "%" ? o.Value / 100 : o.Value, 0, 1)
                : 1);
            return new WorldState(text, background, opacity);
        }
    }

    /// <summary>Colors and opacity of an element in one way of reading its styles.</summary>
    private readonly record struct WorldState(StyleColor Text, StyleColor Background, double Opacity)
    {
        /// <summary>The document default: black text on the white background mail clients use.</summary>
        public static readonly WorldState Default = new(StyleColor.Black, StyleColor.White, 1);

        public bool Hides => Text.IsTransparent || Text.Near(Background) || Opacity <= StyleHiding.MaxHiddenOpacity;
    }

    private sealed class Frame(string name, string? id, string[] classes, bool foreign, string? href, StringBuilder? linkText) : IStyledElement
    {
        /// <summary>Inline only, unconditional rules, all rules.</summary>
        public const int Worlds = 3;

        /// <summary>The document: visible, black on white.</summary>
        public static Frame Root => new("#root", null, [], false, null, null)
        {
            World = [WorldState.Default, WorldState.Default, WorldState.Default],
        };

        public string Name { get; } = name;

        public string? Id { get; } = id;

        public string[] Classes { get; } = classes;

        public bool Foreign { get; } = foreign;

        public string? Href { get; } = href;

        public StringBuilder? LinkText { get; } = linkText;

        /// <summary>Hidden with everything inside it (tag, attribute, style, closed details).</summary>
        public bool Hidden { get; set; }

        /// <summary>
        /// Its own text is unreadable (colored like its background, transparent, faded out). Not inherited as such: children
        /// inherit the colors and may set readable ones; a faded-out opacity is inherited through the colors.
        /// </summary>
        public bool ColorHidden { get; set; }

        public WorldState[] World { get; init; } = new WorldState[Worlds];

        /// <summary>A <c>details</c> without <c>open</c>: only its first <c>summary</c> shows.</summary>
        public bool ClosedDetails { get; set; }

        public bool SummarySeen { get; set; }

        /// <summary>Whether the first summary of this (closed) details is hidden: as hidden as the details itself.</summary>
        public bool SummaryHidden { get; set; }
    }
}
