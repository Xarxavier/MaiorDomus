using System.Globalization;
using System.Text;

namespace Maiordomus.Agent.Infrastructure.Mail;

/// <summary>One CSS declaration, property and value lower-cased, <c>!important</c> split off.</summary>
internal readonly record struct CssDeclaration(string Property, string Value, bool Important);

/// <summary>A style rule: its declarations (only the ones that can hide or recolor text) and where it sits.</summary>
/// <param name="Conditional">Inside an at-rule (<c>@media</c>, <c>@supports</c>...): it may or may not apply.</param>
internal sealed record CssRule(IReadOnlyList<CssDeclaration> Declarations, bool Conditional, int Order);

/// <summary>One compound selector: optional element name, id and classes (<c>td#a.b.c</c>). Names are lower-cased.</summary>
internal sealed record CssCompound(string? Tag, string? Id, string[] Classes);

/// <summary>A selector of compounds joined by descendant or child combinators, rightmost last.</summary>
/// <param name="ChildOf"><c>ChildOf[i]</c>: part <c>i</c> is joined to part <c>i - 1</c> with <c>&gt;</c>.</param>
internal sealed record CssSelector(CssCompound[] Parts, bool[] ChildOf, int Specificity, CssRule Rule);

/// <summary>What a selector is matched against: an element's name, id and classes (all lower-cased).</summary>
internal interface IStyledElement
{
    string Name { get; }

    string? Id { get; }

    string[] Classes { get; }
}

/// <summary>Thrown when matching style rules would exceed the work budget of one document.</summary>
internal sealed class StyleBudgetExceededException : Exception;

/// <summary>
/// The <c>&lt;style&gt;</c> rules of one email, best effort and bounded: element, <c>.class</c>, <c>#id</c> and <c>*</c>
/// compounds joined by descendant or child combinators. Rules anywhere in the document apply to every element. Only
/// properties that can hide or recolor text are kept. Selectors it cannot evaluate (attributes, structural pseudo-classes,
/// sibling combinators) are skipped, but when such a rule would hide text <see cref="Unchecked"/> is set, so the mail is
/// flagged instead of trusted. Linear in the stylesheet; every limit below is a cap on work for a hostile body.
/// </summary>
internal sealed class StyleSheet
{
    public const int MaxRules = 2000;
    public const int MaxSelectors = 5000;
    public const int MaxSelectorsPerRule = 128;
    public const int MaxDeclarationsPerBlock = 64;
    public const int MaxPartsPerSelector = 8;
    public const int MaxClassesPerCompound = 8;
    public const int MaxCss = 400_000;
    private const int MaxAtRuleDepth = 4;

    private static readonly HashSet<string> GroupingAtRules = new(StringComparer.Ordinal)
    {
        "media", "supports", "document", "-moz-document", "container", "layer", "scope",
    };

    /// <summary>Pseudo-classes and pseudo-elements that never match or never hide text in a mail being read.</summary>
    private static readonly string[] InertPseudo =
    [
        ":hover", ":active", ":focus", ":focus-within", ":focus-visible", ":visited",
        "::before", "::after", ":before", ":after", "::selection", "::placeholder", "::marker", "::-webkit-", "::-moz-", ":-ms-",
    ];

    private readonly Dictionary<string, List<CssSelector>> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<CssSelector>> _byClass = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<CssSelector>> _byTag = new(StringComparer.Ordinal);
    private readonly List<CssSelector> _universal = [];
    private int _rules;
    private int _selectors;
    private int _cssChars;

    /// <summary>A rule that would hide or recolor text could not be applied (unsupported selector or a cap reached).</summary>
    public bool Unchecked { get; private set; }

    public bool IsEmpty => _selectors == 0;

    public void Add(string css, CancellationToken ct)
    {
        if (_cssChars + css.Length > MaxCss)
        {
            Unchecked = true;
            css = css[..Math.Max(0, MaxCss - _cssChars)];
        }

        _cssChars += css.Length;
        var text = CssText.StripComments(css);
        var position = 0;
        ParseRules(text, ref position, conditional: false, depth: 0, ct);
    }

    /// <summary>The selectors whose rightmost compound matches <paramref name="element"/> and whose ancestors match <paramref name="ancestors"/>.</summary>
    /// <param name="ancestors">Open elements, outermost first; index 0 is the document root and never matches.</param>
    /// <param name="budget">Compound checks left for the whole document; throws when it runs out.</param>
    public List<CssSelector> Match(IStyledElement element, IReadOnlyList<IStyledElement> ancestors, ref long budget, CancellationToken ct)
    {
        var matched = new List<CssSelector>();
        if (IsEmpty)
        {
            return matched;
        }

        ct.ThrowIfCancellationRequested();
        if (element.Id is { } id && _byId.TryGetValue(id, out var byId))
        {
            Collect(byId, element, ancestors, matched, ref budget);
        }

        foreach (var cls in element.Classes)
        {
            if (_byClass.TryGetValue(cls, out var byClass))
            {
                Collect(byClass, element, ancestors, matched, ref budget);
            }
        }

        if (_byTag.TryGetValue(element.Name, out var byTag))
        {
            Collect(byTag, element, ancestors, matched, ref budget);
        }

        Collect(_universal, element, ancestors, matched, ref budget);
        return matched;
    }

    private static void Collect(List<CssSelector> candidates, IStyledElement element, IReadOnlyList<IStyledElement> ancestors, List<CssSelector> matched, ref long budget)
    {
        foreach (var selector in candidates)
        {
            if (Matches(selector, element, ancestors, ref budget))
            {
                matched.Add(selector);
            }
        }
    }

    /// <summary>Right to left, greedy for descendant combinators (no backtracking: bounded work, best effort).</summary>
    private static bool Matches(CssSelector selector, IStyledElement element, IReadOnlyList<IStyledElement> ancestors, ref long budget)
    {
        if (--budget < 0)
        {
            throw new StyleBudgetExceededException();
        }

        var parts = selector.Parts;
        if (!Matches(parts[^1], element))
        {
            return false;
        }

        var a = ancestors.Count - 1;
        for (var p = parts.Length - 2; p >= 0; p--)
        {
            if (selector.ChildOf[p + 1])
            {
                if (a < 1 || !Matches(parts[p], ancestors[a]))
                {
                    return false;
                }

                a--;
                continue;
            }

            while (a >= 1 && !Matches(parts[p], ancestors[a]))
            {
                if (--budget < 0)
                {
                    throw new StyleBudgetExceededException();
                }

                a--;
            }

            if (a < 1)
            {
                return false;
            }

            a--;
        }

        return true;
    }

    private static bool Matches(CssCompound compound, IStyledElement element)
    {
        if (compound.Tag is { } tag && tag != element.Name)
        {
            return false;
        }

        if (compound.Id is { } id && id != element.Id)
        {
            return false;
        }

        foreach (var cls in compound.Classes)
        {
            if (Array.IndexOf(element.Classes, cls) < 0)
            {
                return false;
            }
        }

        return true;
    }

    private void ParseRules(string text, ref int i, bool conditional, int depth, CancellationToken ct)
    {
        while (i < text.Length)
        {
            ct.ThrowIfCancellationRequested();
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i >= text.Length)
            {
                return;
            }

            if (text[i] == '}')
            {
                i++;
                if (depth > 0)
                {
                    return;
                }

                continue;
            }

            if (text[i] == '@')
            {
                var end = text.IndexOfAny(['{', ';'], i);
                if (end < 0)
                {
                    i = text.Length;
                    return;
                }

                var name = AtRuleName(text, i + 1, end);
                i = end + 1;
                if (text[end] == ';')
                {
                    continue;
                }

                if (GroupingAtRules.Contains(name) && depth < MaxAtRuleDepth)
                {
                    ParseRules(text, ref i, conditional: true, depth + 1, ct);
                }
                else
                {
                    SkipBlock(text, ref i);
                }

                continue;
            }

            var open = text.IndexOf('{', i);
            if (open < 0)
            {
                i = text.Length;
                return;
            }

            var strayClose = text.IndexOf('}', i, open - i);
            if (strayClose >= 0)
            {
                // The block this level was in closes before the next rule: handled at the top of the loop.
                i = strayClose;
                continue;
            }

            var close = text.IndexOf('}', open + 1);
            if (close < 0)
            {
                close = text.Length;
            }

            var prelude = text[i..open];
            var body = text[(open + 1)..close];
            i = Math.Min(close + 1, text.Length);
            AddRule(prelude, body, conditional);
        }
    }

    private static string AtRuleName(string text, int start, int end)
    {
        var stop = start;
        while (stop < end && (char.IsLetterOrDigit(text[stop]) || text[stop] == '-'))
        {
            stop++;
        }

        return text[start..stop].ToLowerInvariant();
    }

    /// <summary>Past the block that starts at <paramref name="i"/> (just after its <c>{</c>), nested blocks included.</summary>
    private static void SkipBlock(string text, ref int i)
    {
        var depth = 1;
        while (i < text.Length && depth > 0)
        {
            depth += text[i] switch
            {
                '{' => 1,
                '}' => -1,
                _ => 0,
            };
            i++;
        }
    }

    private void AddRule(string prelude, string body, bool conditional)
    {
        var declarations = CssText.ParseDeclarations(body, StyleHiding.IsRelevant);
        if (declarations.Count == 0)
        {
            return;
        }

        var hides = StyleHiding.MayHide(declarations);
        if (_rules >= MaxRules)
        {
            Unchecked |= hides;
            return;
        }

        var rule = new CssRule(declarations, conditional, _rules++);
        var count = 0;
        foreach (var raw in prelude.Split(','))
        {
            if (++count > MaxSelectorsPerRule || _selectors >= MaxSelectors)
            {
                Unchecked |= hides;
                return;
            }

            switch (ParseSelector(raw, rule))
            {
                case { } selector:
                    Index(selector);
                    _selectors++;
                    break;
                case null when !IsInert(raw):
                    Unchecked |= hides;
                    break;
            }
        }
    }

    /// <summary>Only matches on interaction (or styles generated content): never hides text being read. Functional forms are not inert.</summary>
    private static bool IsInert(string selector)
    {
        if (selector.IndexOfAny(['(', '[']) >= 0)
        {
            return false;
        }

        foreach (var pseudo in InertPseudo)
        {
            if (selector.Contains(pseudo, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void Index(CssSelector selector)
    {
        var last = selector.Parts[^1];
        if (last.Id is { } id)
        {
            Add(_byId, id, selector);
        }
        else if (last.Classes.Length > 0)
        {
            Add(_byClass, last.Classes[0], selector);
        }
        else if (last.Tag is { } tag)
        {
            Add(_byTag, tag, selector);
        }
        else
        {
            _universal.Add(selector);
        }

        static void Add(Dictionary<string, List<CssSelector>> index, string key, CssSelector selector)
        {
            if (!index.TryGetValue(key, out var list))
            {
                index[key] = list = [];
            }

            list.Add(selector);
        }
    }

    /// <summary>The selector, or null when it uses anything outside the supported subset.</summary>
    internal static CssSelector? ParseSelector(string raw, CssRule rule)
    {
        // :link and :any-link match every link: dropped, the selector then matches the element as if unvisited.
        var text = CssText.Unescape(raw).Replace(":any-link", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(":link", string.Empty, StringComparison.OrdinalIgnoreCase).Replace(">", " > ", StringComparison.Ordinal).Trim();
        if (text.Length == 0 || text.IndexOfAny([':', '[', ']', '(', ')', '+', '~', '|', '\\', '"', '\'']) >= 0)
        {
            return null;
        }

        var tokens = text.Split([' ', '\t', '\n', '\r', '\f'], StringSplitOptions.RemoveEmptyEntries);
        var parts = new List<CssCompound>();
        var childOf = new List<bool>();
        var nextIsChild = false;
        int ids = 0, classes = 0, tags = 0;
        foreach (var token in tokens)
        {
            if (token == ">")
            {
                if (parts.Count == 0 || nextIsChild)
                {
                    return null;
                }

                nextIsChild = true;
                continue;
            }

            if (parts.Count >= MaxPartsPerSelector || ParseCompound(token) is not { } compound)
            {
                return null;
            }

            parts.Add(compound);
            childOf.Add(nextIsChild);
            nextIsChild = false;
            ids += compound.Id is null ? 0 : 1;
            classes += compound.Classes.Length;
            tags += compound.Tag is null ? 0 : 1;
        }

        return parts.Count == 0 || nextIsChild
            ? null
            : new CssSelector([.. parts], [.. childOf], (ids * 1_000_000) + (classes * 1000) + tags, rule);
    }

    private static CssCompound? ParseCompound(string token)
    {
        var i = 0;
        string? tag = null;
        if (token[0] == '*')
        {
            i = 1;
        }
        else
        {
            while (i < token.Length && token[i] is not ('.' or '#'))
            {
                i++;
            }

            tag = i > 0 ? token[..i].ToLowerInvariant() : null;
        }

        string? id = null;
        var classList = new List<string>();
        while (i < token.Length)
        {
            var kind = token[i++];
            var start = i;
            while (i < token.Length && token[i] is not ('.' or '#' or '*'))
            {
                i++;
            }

            if (i == start || (kind != '.' && kind != '#'))
            {
                return null;
            }

            // Quirks-mode documents (most email) match classes and ids without case: compare lower-cased.
            var name = token[start..i].ToLowerInvariant();
            if (kind == '#')
            {
                if (id is not null && id != name)
                {
                    return null;
                }

                id = name;
            }
            else if (!classList.Contains(name))
            {
                if (classList.Count >= MaxClassesPerCompound)
                {
                    return null;
                }

                classList.Add(name);
            }
        }

        return new CssCompound(tag, id, [.. classList]);
    }
}

/// <summary>Linear helpers for CSS text: comments, escapes and declaration blocks.</summary>
internal static class CssText
{
    /// <summary>Removes <c>/* ... */</c> comments (an unterminated one runs to the end, as in CSS).</summary>
    public static string StripComments(string css)
    {
        if (!css.Contains("/*", StringComparison.Ordinal))
        {
            return css;
        }

        var result = new StringBuilder(css.Length);
        for (var i = 0; i < css.Length; i++)
        {
            if (css[i] == '/' && i + 1 < css.Length && css[i + 1] == '*')
            {
                var end = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    break;
                }

                i = end + 1;
                continue;
            }

            result.Append(css[i]);
        }

        return result.ToString();
    }

    /// <summary>Resolves CSS escapes: <c>\64</c> (hex, one optional trailing space) and <c>\x</c> (the character itself).</summary>
    public static string Unescape(string text)
    {
        if (!text.Contains('\\'))
        {
            return text;
        }

        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c != '\\')
            {
                result.Append(c);
                continue;
            }

            if (i + 1 >= text.Length)
            {
                break;
            }

            var start = i + 1;
            var end = start;
            while (end < text.Length && end - start < 6 && char.IsAsciiHexDigit(text[end]))
            {
                end++;
            }

            if (end == start)
            {
                // "\x": the character itself; an escaped newline is removed.
                if (text[start] is not ('\n' or '\r' or '\f'))
                {
                    result.Append(text[start]);
                }

                i = start;
                continue;
            }

            var code = int.Parse(text.AsSpan(start, end - start), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            result.Append(code is 0 or > 0x10FFFF or (>= 0xD800 and <= 0xDFFF) ? "�" : char.ConvertFromUtf32(code));
            i = end - 1;
            if (end < text.Length && text[end] is ' ' or '\t' or '\n' or '\r' or '\f')
            {
                i = end;
            }
        }

        return result.ToString();
    }

    /// <summary>
    /// <c>a: b; c: d !important</c> into declarations, comments and escapes resolved, keys and values lower-cased, in source
    /// order, at most <see cref="StyleSheet.MaxDeclarationsPerBlock"/>. Shorthands are expanded where they set what matters:
    /// <c>background</c> also sets <c>background-color</c>, <c>font</c> also sets <c>font-size</c>.
    /// </summary>
    public static List<CssDeclaration> ParseDeclarations(string block, Func<string, bool> keep)
    {
        var result = new List<CssDeclaration>();
        var text = StripComments(block);
        var count = 0;
        foreach (var declaration in text.Split(';'))
        {
            if (++count > StyleSheet.MaxDeclarationsPerBlock * 4 || result.Count >= StyleSheet.MaxDeclarationsPerBlock)
            {
                break;
            }

            var colon = declaration.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var key = Unescape(declaration[..colon]).Trim().ToLowerInvariant();
            if (key.Length is 0 or > 40 || !keep(key))
            {
                continue;
            }

            var value = Unescape(declaration[(colon + 1)..]).Trim().ToLowerInvariant();
            var important = false;
            var bang = value.LastIndexOf('!');
            if (bang >= 0 && value[(bang + 1)..].Trim() == "important")
            {
                important = true;
                value = value[..bang].Trim();
            }

            if (value.Length > 500)
            {
                value = value[..500];
            }

            result.Add(new CssDeclaration(key, value, important));
            switch (key)
            {
                case "background":
                    result.Add(new CssDeclaration("background-color", StyleColor.FromBackground(value) ?? "transparent", important));
                    break;
                case "font" when StyleHiding.FontSizeOf(value) is { } size:
                    result.Add(new CssDeclaration("font-size", size, important));
                    break;
            }
        }

        return result;
    }

    /// <summary>Splits on whitespace and commas outside parentheses: <c>rgb(0, 0, 0) url(a b)</c> is two tokens.</summary>
    public static List<string> Tokens(string value, bool splitOnComma = false)
    {
        var tokens = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i <= value.Length; i++)
        {
            var c = i < value.Length ? value[i] : ' ';
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (depth == 0 && (char.IsWhiteSpace(c) || (splitOnComma && c == ',') || i == value.Length))
            {
                if (i > start)
                {
                    tokens.Add(value[start..i]);
                }

                start = i + 1;
            }

            if (tokens.Count > 64)
            {
                break;
            }
        }

        return tokens;
    }
}

/// <summary>Which computed styles hide text from a reader. When a value is unclear, it counts as hiding.</summary>
internal static class StyleHiding
{
    private static readonly HashSet<string> Relevant = new(StringComparer.Ordinal)
    {
        "display", "visibility", "content-visibility", "opacity", "filter", "font-size", "font", "height", "max-height", "width",
        "max-width", "line-height", "overflow", "overflow-x", "overflow-y", "position", "left", "top", "right", "bottom",
        "text-indent", "margin-left", "margin-top", "letter-spacing", "mso-hide", "color", "-webkit-text-fill-color",
        "background", "background-color", "clip", "clip-path", "transform", "scale", "zoom",
    };

    /// <summary>Only these properties are kept from style rules and attributes.</summary>
    public static bool IsRelevant(string property) => Relevant.Contains(property);

    /// <summary>Whether a rule could hide text on its own: by a hiding property, or by a transparent or white text color.</summary>
    public static bool MayHide(IReadOnlyList<CssDeclaration> declarations)
    {
        var style = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var declaration in declarations)
        {
            style[declaration.Property] = declaration.Value;
        }

        if (Hides(style))
        {
            return true;
        }

        foreach (var key in (string[])["color", "-webkit-text-fill-color"])
        {
            if (style.TryGetValue(key, out var value) && StyleColor.Parse(value) is { } color
                && (color.IsTransparent || color.Raw is not null || color.Near(StyleColor.White)))
            {
                return true;
            }
        }

        return style.TryGetValue("color", out var text) && style.TryGetValue("background-color", out var background)
            && StyleColor.Parse(text) is { } foreground && StyleColor.Parse(background) is { } back && foreground.Near(back);
    }

    /// <summary>Whether a computed style (property to value) hides the element's text, colors aside.</summary>
    public static bool Hides(IReadOnlyDictionary<string, string> style)
    {
        string? Get(string key) => style.TryGetValue(key, out var value) ? value : null;
        var overflowHidden = Clips(Get("overflow")) || Clips(Get("overflow-x")) || Clips(Get("overflow-y"));
        // Relative and sticky offsets move the text too: far enough, it is off-screen just the same.
        var positioned = Get("position") is { } position && position is not ("static" or "initial" or "unset" or "inherit");
        return Get("display") is { } display && display.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("none")
            || Get("visibility") is "hidden" or "collapse"
            || Get("content-visibility") == "hidden"
            || Get("mso-hide") == "all"
            || (Fraction(Get("opacity")) is { } opacity && opacity <= MaxHiddenOpacity)
            || FilterHides(Get("filter"))
            || Tiny(Get("font-size"))
            || Scaled(Get("zoom"))
            || ScaleHides(Get("scale"))
            || TransformHides(Get("transform"))
            || (Get("clip") is { } clip && clip.StartsWith("rect(", StringComparison.Ordinal))
            || (Get("clip-path") is { Length: > 0 } clipPath && clipPath is not ("none" or "initial" or "unset" or "inherit"))
            || (overflowHidden && (Small(Get("height")) || Small(Get("max-height")) || Small(Get("width")) || Small(Get("max-width")) || SmallLineHeight(Get("line-height"))))
            || (positioned && (OffScreen(Get("left")) || OffScreen(Get("top")) || OffScreen(Get("right")) || OffScreen(Get("bottom"))))
            || OffScreen(Get("text-indent"))
            || FarNegative(Get("margin-left"))
            || FarNegative(Get("margin-top"))
            || FarNegative(Get("letter-spacing"));
    }

    /// <summary>The font size of a <c>font</c> shorthand (<c>bold 0/0 a</c> gives <c>0</c>), or null.</summary>
    public static string? FontSizeOf(string shorthand)
    {
        foreach (var token in CssText.Tokens(shorthand))
        {
            var size = token.Split('/')[0];
            if (size.Length == 0)
            {
                continue;
            }

            if (size.Contains('(') || (Length(size) is { } length && (length.Unit.Length > 0 || length.Value == 0)))
            {
                return size;
            }

            if (size is "xx-small" or "x-small" or "small" or "medium" or "large" or "x-large" or "xx-large" or "smaller" or "larger")
            {
                return size;
            }
        }

        return null;
    }

    /// <summary>Largest font size (CSS px) that counts as unreadable on purpose.</summary>
    public const double MaxHiddenFontPixels = 4;

    /// <summary>Highest opacity that counts as faded out of view (multiplied down through ancestors).</summary>
    public const double MaxHiddenOpacity = 0.3;

    /// <summary>A font size nobody can read: at most about 4px in any unit, 25% or less, or a computed value with such a length.</summary>
    public static bool Tiny(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (value.Contains('('))
        {
            // calc(), clamp(), min(), max(), var(): unsure, so any tiny length inside counts.
            foreach (var token in CssText.Tokens(value.Replace('(', ' ').Replace(')', ' '), splitOnComma: true))
            {
                if (Tiny(token))
                {
                    return true;
                }
            }

            return value.Contains("var(", StringComparison.Ordinal);
        }

        return Length(value) is { } size && (size.Unit == "%" ? size.Value <= 25 : Pixels(size) is { } px && px <= MaxHiddenFontPixels);
    }

    private static bool Clips(string? overflow) =>
        overflow is not null && (overflow.Contains("hidden", StringComparison.Ordinal) || overflow.Contains("clip", StringComparison.Ordinal));

    /// <summary>At most 1px (or 0%): the 1px "visually hidden" box and zero-size boxes.</summary>
    private static bool Small(string? value) => Length(value) is { } length
        && (length.Unit == "%" ? length.Value <= 0 : Pixels(length) is { } px && px <= 1);

    /// <summary>A unitless line height is a multiple of the font size: only 0 is small then.</summary>
    private static bool SmallLineHeight(string? value) => Length(value) is { } length
        && (length.Unit == "" ? length.Value <= 0 : length.Unit == "%" ? length.Value <= 0 : Pixels(length) is { } px && px <= 1);

    private static bool OffScreen(string? value) => Length(value) is { } length && Pixels(length) is { } px && (px <= -500 || px >= 5000);

    private static bool FarNegative(string? value) => Length(value) is { } length && Pixels(length) is { } px && px <= -500;

    private static bool Scaled(string? value) => Fraction(value) is { } factor && Math.Abs(factor) <= 0.1;

    private static bool ScaleHides(string? value) =>
        value is not null && CssText.Tokens(value).Any(token => Fraction(token) is { } factor && Math.Abs(factor) <= 0.1);

    private static bool FilterHides(string? value)
    {
        var start = value?.IndexOf("opacity(", StringComparison.Ordinal) ?? -1;
        if (start < 0)
        {
            return false;
        }

        var end = value!.IndexOf(')', start);
        return end > start && Fraction(value[(start + 8)..end]) is { } opacity && opacity <= MaxHiddenOpacity;
    }

    /// <summary><c>scale(0)</c> and friends, a flattening <c>matrix()</c>, or a translation far off-screen.</summary>
    private static bool TransformHides(string? value)
    {
        if (string.IsNullOrEmpty(value) || value == "none")
        {
            return false;
        }

        foreach (var function in CssText.Tokens(value))
        {
            var open = function.IndexOf('(');
            if (open <= 0 || !function.EndsWith(')'))
            {
                continue;
            }

            var name = function[..open];
            var args = CssText.Tokens(function[(open + 1)..^1], splitOnComma: true);
            switch (name)
            {
                case "scale" or "scalex" or "scaley" or "scale3d":
                    if (args.Any(a => Fraction(a) is { } factor && Math.Abs(factor) <= 0.1))
                    {
                        return true;
                    }

                    break;
                case "matrix" or "matrix3d" when args.Count >= 4:
                    var numbers = args.Select(a => Number(a) ?? 1).ToList();
                    if ((Math.Abs(numbers[0]) <= 0.1 && Math.Abs(numbers[1]) <= 0.1) || (Math.Abs(numbers[2]) <= 0.1 && Math.Abs(numbers[3]) <= 0.1)
                        || (name == "matrix" && numbers.Count >= 6 && numbers.Skip(4).Any(n => n <= -500 || n >= 5000)))
                    {
                        return true;
                    }

                    break;
                case "translate" or "translatex" or "translatey" or "translate3d":
                    if (args.Any(OffScreen))
                    {
                        return true;
                    }

                    break;
            }
        }

        return false;
    }

    /// <summary>A number or a percentage as a fraction (<c>0.5</c>, <c>50%</c>).</summary>
    private static double? Fraction(string? value) => Length(value) switch
    {
        { Unit: "%" } percent => percent.Value / 100,
        { Unit: "" } number => number.Value,
        _ => null,
    };

    private static double? Number(string? value) => Length(value) is { Unit: "" } number ? number.Value : null;

    /// <summary>An absolute length in CSS pixels, assuming a 16px font and a 1000px viewport for relative units.</summary>
    private static double? Pixels((double Value, string Unit) length) => length.Unit switch
    {
        "" or "px" => length.Value,
        "pt" => length.Value * 4 / 3,
        "pc" => length.Value * 16,
        "in" => length.Value * 96,
        "cm" => length.Value * 96 / 2.54,
        "mm" => length.Value * 96 / 25.4,
        "q" => length.Value * 96 / 101.6,
        "em" or "rem" or "lh" or "rlh" => length.Value * 16,
        "ex" or "ch" or "cap" or "ic" => length.Value * 8,
        "vw" or "vh" or "vmin" or "vmax" or "svw" or "svh" or "lvw" or "lvh" or "dvw" or "dvh" => length.Value * 10,
        _ => length.Value <= 0 ? length.Value : null,
    };

    internal static (double Value, string Unit)? Length(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        var end = 0;
        while (end < text.Length && (char.IsAsciiDigit(text[end]) || text[end] is '.' or '-' or '+'))
        {
            end++;
        }

        if (end == 0 || !double.TryParse(text[..end], NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            return null;
        }

        var unit = text[end..].Trim();
        return unit.Length > 0 && !unit.All(c => char.IsAsciiLetter(c) || c == '%') ? null : (number, unit);
    }
}

/// <summary>
/// A CSS color, enough to tell "same as the background" apart from readable text. Anything it cannot parse keeps its raw
/// text, so two identical unparsed values still count as the same color.
/// </summary>
internal readonly record struct StyleColor(int R, int G, int B, double Alpha = 1, string? Raw = null)
{
    public static readonly StyleColor White = new(255, 255, 255);
    public static readonly StyleColor Black = new(0, 0, 0);

    /// <summary>The user agent's link color, for <c>&lt;a href&gt;</c> without its own color.</summary>
    public static readonly StyleColor Link = new(0, 0, 238);

    private static readonly Dictionary<string, int> Named = BuildNamed();

    public bool IsTransparent => Raw is null && Alpha <= 0.1;

    /// <summary>WCAG contrast ratio below which text counts as unreadable on purpose (#eee on white is about 1.16).</summary>
    public const double MinContrast = 1.5;

    /// <summary>
    /// This (text) color over <paramref name="background"/> has a WCAG contrast ratio under <see cref="MinContrast"/>, a
    /// semi-transparent text color blended over the background first; or both are the same unparsed text.
    /// </summary>
    public bool Near(StyleColor background)
    {
        if (Raw is not null || background.Raw is not null)
        {
            return Raw is not null && Raw == background.Raw;
        }

        var alpha = Math.Clamp(Alpha, 0, 1);
        double Blend(int fg, int bg) => (alpha * fg) + ((1 - alpha) * bg);
        var text = Luminance(Blend(R, background.R), Blend(G, background.G), Blend(B, background.B));
        var back = Luminance(background.R, background.G, background.B);
        return (Math.Max(text, back) + 0.05) / (Math.Min(text, back) + 0.05) < MinContrast;
    }

    /// <summary>WCAG relative luminance of an sRGB color (channels 0..255).</summary>
    private static double Luminance(double r, double g, double b)
    {
        static double Linear(double channel)
        {
            var c = Math.Clamp(channel, 0, 255) / 255;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Linear(r)) + (0.7152 * Linear(g)) + (0.0722 * Linear(b));
    }

    /// <summary>The color in a <c>background</c> shorthand (or the first stop of a gradient), as text, or null.</summary>
    public static string? FromBackground(string shorthand)
    {
        foreach (var token in CssText.Tokens(shorthand))
        {
            if (token.StartsWith("url(", StringComparison.Ordinal))
            {
                continue;
            }

            var open = token.IndexOf('(');
            if (open > 0 && token[..open].EndsWith("gradient", StringComparison.Ordinal) && token.EndsWith(')'))
            {
                foreach (var stop in CssText.Tokens(token[(open + 1)..^1], splitOnComma: true))
                {
                    if (Parse(stop) is { Raw: null })
                    {
                        return stop;
                    }
                }

                continue;
            }

            if (token is "currentcolor" || Parse(token) is { Raw: null })
            {
                return token;
            }
        }

        return null;
    }

    /// <summary>
    /// A parsed color; null for no value or a keyword that defers to something else (<c>inherit</c>, <c>currentcolor</c>...).
    /// Unknown text gives a color with <see cref="Raw"/> set.
    /// </summary>
    public static StyleColor? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim().ToLowerInvariant();
        switch (text)
        {
            case "inherit" or "initial" or "unset" or "revert" or "revert-layer" or "currentcolor" or "auto" or "none":
                return null;
            case "transparent":
                return new StyleColor(0, 0, 0, 0);
        }

        if (Named.TryGetValue(text, out var rgb))
        {
            return new StyleColor((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
        }

        if (text.StartsWith('#'))
        {
            return Hex(text[1..]) ?? Unparsed(text);
        }

        var open = text.IndexOf('(');
        if (open > 0 && text.EndsWith(')'))
        {
            var name = text[..open].Trim();
            var args = text[(open + 1)..^1].Split([',', ' ', '/', '\t'], StringSplitOptions.RemoveEmptyEntries);
            var parsed = name switch
            {
                "rgb" or "rgba" => Rgb(args),
                "hsl" or "hsla" => Hsl(args),
                _ => null,
            };
            return parsed ?? Unparsed(text);
        }

        return Unparsed(text);
    }

    /// <summary>A legacy HTML attribute color (<c>bgcolor="ffffff"</c> works without the <c>#</c>).</summary>
    public static StyleColor? ParseAttribute(string? value)
    {
        var text = value?.Trim();
        return text is { Length: 3 or 6 } && text.All(char.IsAsciiHexDigit) ? Hex(text) : Parse(text);
    }

    private static StyleColor? Unparsed(string text) => text.Length is > 0 and <= 100 ? new StyleColor(0, 0, 0, 1, text) : null;

    private static StyleColor? Hex(string hex)
    {
        if (hex.Length is not (3 or 4 or 6 or 8) || !hex.All(char.IsAsciiHexDigit))
        {
            return null;
        }

        if (hex.Length <= 4)
        {
            hex = string.Concat(hex.Select(c => $"{c}{c}"));
        }

        var value = Convert.ToUInt32(hex, 16);
        return hex.Length == 8
            ? new StyleColor((int)(value >> 24), (int)((value >> 16) & 0xFF), (int)((value >> 8) & 0xFF), (value & 0xFF) / 255.0)
            : new StyleColor((int)(value >> 16), (int)((value >> 8) & 0xFF), (int)(value & 0xFF));
    }

    private static StyleColor? Rgb(string[] args)
    {
        if (args.Length < 3 || Channel(args[0], 255) is not { } r || Channel(args[1], 255) is not { } g || Channel(args[2], 255) is not { } b)
        {
            return null;
        }

        return new StyleColor((int)Math.Round(r), (int)Math.Round(g), (int)Math.Round(b), args.Length >= 4 ? Channel(args[3], 1) ?? 1 : 1);
    }

    private static StyleColor? Hsl(string[] args)
    {
        if (args.Length < 3 || Hue(args[0]) is not { } h || Channel(args[1], 100) is not { } s || Channel(args[2], 100) is not { } l)
        {
            return null;
        }

        s /= 100;
        l /= 100;
        double F(double n)
        {
            var k = (n + (h / 30)) % 12;
            var a = s * Math.Min(l, 1 - l);
            return l - (a * Math.Max(-1, Math.Min(Math.Min(k - 3, 9 - k), 1)));
        }

        return new StyleColor(
            (int)Math.Round(F(0) * 255), (int)Math.Round(F(8) * 255), (int)Math.Round(F(4) * 255),
            args.Length >= 4 ? Channel(args[3], 1) ?? 1 : 1);
    }

    /// <summary>A number (in 0..<paramref name="max"/>) or a percentage of <paramref name="max"/>, clamped; <c>none</c> is 0.</summary>
    private static double? Channel(string text, double max)
    {
        if (text == "none")
        {
            return 0;
        }

        var percent = text.EndsWith('%');
        var number = percent ? text[..^1] : text;
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || double.IsNaN(value))
        {
            return null;
        }

        return Math.Clamp(percent ? value * max / 100 : value, 0, max);
    }

    private static double? Hue(string text)
    {
        var (number, factor) = text switch
        {
            _ when text.EndsWith("deg", StringComparison.Ordinal) => (text[..^3], 1.0),
            _ when text.EndsWith("grad", StringComparison.Ordinal) => (text[..^4], 0.9),
            _ when text.EndsWith("rad", StringComparison.Ordinal) => (text[..^3], 180 / Math.PI),
            _ when text.EndsWith("turn", StringComparison.Ordinal) => (text[..^4], 360.0),
            _ => (text, 1.0),
        };
        if (text == "none")
        {
            return 0;
        }

        return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? (((value * factor) % 360) + 360) % 360
            : null;
    }

    private static Dictionary<string, int> BuildNamed()
    {
        const string table =
            "aliceblue f0f8ff antiquewhite faebd7 aqua 00ffff aquamarine 7fffd4 azure f0ffff beige f5f5dc bisque ffe4c4 black 000000 "
            + "blanchedalmond ffebcd blue 0000ff blueviolet 8a2be2 brown a52a2a burlywood deb887 cadetblue 5f9ea0 chartreuse 7fff00 "
            + "chocolate d2691e coral ff7f50 cornflowerblue 6495ed cornsilk fff8dc crimson dc143c cyan 00ffff darkblue 00008b "
            + "darkcyan 008b8b darkgoldenrod b8860b darkgray a9a9a9 darkgreen 006400 darkgrey a9a9a9 darkkhaki bdb76b "
            + "darkmagenta 8b008b darkolivegreen 556b2f darkorange ff8c00 darkorchid 9932cc darkred 8b0000 darksalmon e9967a "
            + "darkseagreen 8fbc8f darkslateblue 483d8b darkslategray 2f4f4f darkslategrey 2f4f4f darkturquoise 00ced1 "
            + "darkviolet 9400d3 deeppink ff1493 deepskyblue 00bfff dimgray 696969 dimgrey 696969 dodgerblue 1e90ff "
            + "firebrick b22222 floralwhite fffaf0 forestgreen 228b22 fuchsia ff00ff gainsboro dcdcdc ghostwhite f8f8ff gold ffd700 "
            + "goldenrod daa520 gray 808080 green 008000 greenyellow adff2f grey 808080 honeydew f0fff0 hotpink ff69b4 "
            + "indianred cd5c5c indigo 4b0082 ivory fffff0 khaki f0e68c lavender e6e6fa lavenderblush fff0f5 lawngreen 7cfc00 "
            + "lemonchiffon fffacd lightblue add8e6 lightcoral f08080 lightcyan e0ffff lightgoldenrodyellow fafad2 lightgray d3d3d3 "
            + "lightgreen 90ee90 lightgrey d3d3d3 lightpink ffb6c1 lightsalmon ffa07a lightseagreen 20b2aa lightskyblue 87cefa "
            + "lightslategray 778899 lightslategrey 778899 lightsteelblue b0c4de lightyellow ffffe0 lime 00ff00 limegreen 32cd32 "
            + "linen faf0e6 magenta ff00ff maroon 800000 mediumaquamarine 66cdaa mediumblue 0000cd mediumorchid ba55d3 "
            + "mediumpurple 9370db mediumseagreen 3cb371 mediumslateblue 7b68ee mediumspringgreen 00fa9a mediumturquoise 48d1cc "
            + "mediumvioletred c71585 midnightblue 191970 mintcream f5fffa mistyrose ffe4e1 moccasin ffe4b5 navajowhite ffdead "
            + "navy 000080 oldlace fdf5e6 olive 808000 olivedrab 6b8e23 orange ffa500 orangered ff4500 orchid da70d6 "
            + "palegoldenrod eee8aa palegreen 98fb98 paleturquoise afeeee palevioletred db7093 papayawhip ffefd5 peachpuff ffdab9 "
            + "peru cd853f pink ffc0cb plum dda0dd powderblue b0e0e6 purple 800080 rebeccapurple 663399 red ff0000 "
            + "rosybrown bc8f8f royalblue 4169e1 saddlebrown 8b4513 salmon fa8072 sandybrown f4a460 seagreen 2e8b57 "
            + "seashell fff5ee sienna a0522d silver c0c0c0 skyblue 87ceeb slateblue 6a5acd slategray 708090 slategrey 708090 "
            + "snow fffafa springgreen 00ff7f steelblue 4682b4 tan d2b48c teal 008080 thistle d8bfd8 tomato ff6347 "
            + "turquoise 40e0d0 violet ee82ee wheat f5deb3 white ffffff whitesmoke f5f5f5 yellow ffff00 yellowgreen 9acd32";
        var parts = table.Split(' ');
        var named = new Dictionary<string, int>(parts.Length / 2, StringComparer.Ordinal);
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            named[parts[i]] = Convert.ToInt32(parts[i + 1], 16);
        }

        return named;
    }
}
