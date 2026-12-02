using System.Globalization;
using System.Text;
using Maiordomus.Shared;

namespace Maiordomus.Agent.Infrastructure.Mail;

/// <summary>
/// What an email hides or disguises, by kind, with short previews of the hidden text. Kinds are fixed, lower-case names
/// (safe to show as flags); previews are mail-derived and are only ever shown sanitized and defanged.
/// </summary>
internal sealed class HiddenContentReport
{
    public const string UnicodeTags = "hidden-unicode-tags";
    public const string ZeroWidth = "zero-width";
    public const string Bidi = "bidi";
    public const string InvisibleControl = "invisible-control";
    public const string VariationSelectors = "variation-selectors";
    public const string BlankLookalike = "blank-lookalike";
    public const string HiddenHtml = "hidden-text";
    public const string HtmlComment = "html-comment";
    public const string UnparsedHtml = "unparsed-html";
    public const string UncheckedCss = "unchecked-css";
    public const string LinksTruncated = "links-truncated";
    public const string AlternativeMismatch = "alternative-mismatch";
    public const string ManyAttachments = "many-attachments";
    public const string LookalikeWord = "lookalike-word";
    public const string LookalikeDomain = "lookalike-domain";
    public const string DisplayNameSpoof = "display-name-spoof";
    public const string ReplyToMismatch = "reply-to-mismatch";
    public const string LinkMismatch = "link-mismatch";
    public const string RiskyAttachment = "risky-attachment";
    public const string AttachmentBidi = "attachment-bidi";
    public const string DoubleExtension = "double-extension";

    /// <summary>Total characters of preview kept; the report is a warning, not a second copy of the mail.</summary>
    public const int MaxPreviewChars = 300;

    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];
    private readonly List<string> _previews = [];
    private int _previewChars;

    public bool Any => _order.Count > 0;

    public IReadOnlyList<string> Flags => _order;

    public int Count(string kind) => _counts.GetValueOrDefault(kind);

    public IReadOnlyList<string> Previews => _previews;

    public void Add(string kind, int count = 1, string? preview = null)
    {
        if (count <= 0)
        {
            return;
        }

        if (!_counts.ContainsKey(kind))
        {
            _order.Add(kind);
        }

        _counts[kind] = _counts.GetValueOrDefault(kind) + count;
        if (preview is not null)
        {
            AddPreview(kind, preview);
        }
    }

    private void AddPreview(string kind, string raw)
    {
        var room = MaxPreviewChars - _previewChars;
        if (room <= 20)
        {
            return;
        }

        // Sanitized (no invisible characters, one line) and defanged (no clickable link) before anyone sees it.
        var text = LinkDefanger.Defang(MailText.Snippet(InvisibleText.Strip(raw), Math.Min(room, 160)));
        if (text.Length == 0)
        {
            return;
        }

        _previews.Add($"{kind}: {text}");
        _previewChars += text.Length;
    }
}

/// <summary>Finds invisible and look-alike characters in plain text. Linear, no regex.</summary>
internal static class UnicodeInspection
{
    /// <summary>Consecutive variation selectors carrying data rather than styling one emoji.</summary>
    private const int VariationRun = 4;

    /// <summary>Consecutive no-break spaces that pad text out of view (preheader tricks) rather than join two words.</summary>
    private const int NbspRun = 6;

    public static void Scan(string text, HiddenContentReport report)
    {
        int zeroWidth = 0, bidi = 0, control = 0, blanks = 0, variation = 0;
        var variationRun = 0;
        var nbspRun = 0;
        var tags = new StringBuilder();
        var tagChars = 0;

        foreach (var rune in text.EnumerateRunes())
        {
            var v = rune.Value;
            variationRun = IsVariationSelector(v) ? variationRun + 1 : 0;
            if (variationRun == VariationRun)
            {
                variation += VariationRun;
            }
            else if (variationRun > VariationRun)
            {
                variation++;
            }

            nbspRun = v == 0x00A0 ? nbspRun + 1 : 0;
            if (nbspRun == NbspRun)
            {
                blanks++;
            }

            if (v is >= 0xE0000 and <= 0xE007F)
            {
                tagChars++;
                // The tag block mirrors ASCII (U+E0020..U+E007E): decode it, it is the hidden message.
                if (v is >= 0xE0020 and <= 0xE007E && tags.Length < 400)
                {
                    tags.Append((char)(v - 0xE0000));
                }

                continue;
            }

            // One space marks a gap between runs of tag characters; ordinary text in between is not copied.
            if (tags.Length is > 0 and < 400 && tags[^1] != ' ')
            {
                tags.Append(' ');
            }

            switch (v)
            {
                case 0x200B or 0x200C or 0x200D or 0x2060 or 0xFEFF:
                    zeroWidth++;
                    continue;
                case 0x202A or 0x202B or 0x202C or 0x202D or 0x202E or 0x2066 or 0x2067 or 0x2068 or 0x2069 or 0x200E or 0x200F or 0x061C:
                    bidi++;
                    continue;
                case 0x2800 or 0x3164 or 0x115F or 0x1160 or 0xFFA0:
                    blanks++;
                    continue;
            }

            if (IsVariationSelector(v) || v is '\n' or '\r' or '\t')
            {
                continue;
            }

            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Format or UnicodeCategory.Control or UnicodeCategory.Surrogate)
            {
                control++;
            }
        }

        report.Add(HiddenContentReport.UnicodeTags, tagChars, tags.Length > 0 ? "decoded: " + tags.ToString().Trim() : null);
        report.Add(HiddenContentReport.ZeroWidth, zeroWidth);
        report.Add(HiddenContentReport.Bidi, bidi);
        report.Add(HiddenContentReport.InvisibleControl, control);
        report.Add(HiddenContentReport.VariationSelectors, variation);
        report.Add(HiddenContentReport.BlankLookalike, blanks);
        ScanWords(text, report);
    }

    /// <summary>Words mixing Latin with Cyrillic or Greek letters ("pаypal" with a Cyrillic а): classic look-alikes.</summary>
    public static void ScanWords(string text, HiddenContentReport report)
    {
        var word = new StringBuilder();
        Script scripts = Script.None;
        var found = 0;

        void End()
        {
            if (scripts.HasFlag(Script.Latin) && (scripts.HasFlag(Script.Cyrillic) || scripts.HasFlag(Script.Greek)))
            {
                found++;
                report.Add(HiddenContentReport.LookalikeWord, 1, found <= 3 ? word.ToString() : null);
            }

            word.Clear();
            scripts = Script.None;
        }

        foreach (var rune in text.EnumerateRunes())
        {
            // Zero-width and format characters inside a word do not split it: "pa\u200Bssword" is one word.
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
            {
                continue;
            }

            if (Rune.IsLetterOrDigit(rune) || rune.Value is '.' or '-')
            {
                scripts |= ScriptOf(rune.Value);
                if (word.Length < 80)
                {
                    word.Append(rune.ToString());
                }
            }
            else
            {
                End();
            }
        }

        End();
    }

    /// <summary>A host name that is punycode, non-ASCII or mixes scripts: it may imitate another one.</summary>
    public static bool IsLookalikeDomain(string host)
    {
        if (host.Split('.').Any(label => label.StartsWith("xn--", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Any non-ASCII host imitates something in practice (IDN in a phishing link); mixed scripts always do.
        foreach (var rune in host.EnumerateRunes())
        {
            if (rune.Value > 0x7F)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsVariationSelector(int v) => v is >= 0xFE00 and <= 0xFE0F or >= 0xE0100 and <= 0xE01EF;

    private static Script ScriptOf(int v) => v switch
    {
        >= 'A' and <= 'Z' or >= 'a' and <= 'z' => Script.Latin,
        >= 0x00C0 and <= 0x024F => Script.Latin,
        >= 0x0400 and <= 0x052F => Script.Cyrillic,
        >= 0x0370 and <= 0x03FF or >= 0x1F00 and <= 0x1FFF => Script.Greek,
        _ => Script.None,
    };

    [Flags]
    private enum Script
    {
        None = 0,
        Latin = 1,
        Cyrillic = 2,
        Greek = 4,
    }
}

/// <summary>Who sent a message, as the envelope says.</summary>
internal sealed record MailSender(string Name, string Address);

/// <summary>A link as written in the HTML: where it goes and what it shows.</summary>
internal sealed record MailLink(string Href, string Text);

/// <summary>Checks on headers, links and attachment names that reveal a disguised sender or payload.</summary>
internal static class DeceptionInspection
{
    private static readonly HashSet<string> RiskyExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "exe", "scr", "com", "pif", "bat", "cmd", "ps1", "vbs", "vbe", "js", "jse", "wsf", "hta", "lnk", "iso", "img", "vhd",
        "vhdx", "msi", "jar", "html", "htm", "svg", "docm", "xlsm", "pptm", "xlam", "one", "reg", "cpl", "chm",
    };

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "jpg", "jpeg", "png", "gif", "csv", "rtf", "odt", "zip",
    };

    public static void Headers(MailSender? from, IReadOnlyList<string>? replyTo, HiddenContentReport report)
    {
        if (from is null)
        {
            return;
        }

        var fromDomain = DomainOf(from.Address);
        if (fromDomain is not null && UnicodeInspection.IsLookalikeDomain(fromDomain))
        {
            report.Add(HiddenContentReport.LookalikeDomain, 1, "sender domain " + fromDomain);
        }

        UnicodeInspection.ScanWords(from.Name, report);

        // A display name such as "support@example.com" sent from another address: the name impersonates a sender.
        foreach (var token in from.Name.Split([' ', '<', '>', '(', ')', '"', '\'', ',', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Contains('@') && DomainOf(token) is not null && !token.Equals(from.Address, StringComparison.OrdinalIgnoreCase))
            {
                report.Add(HiddenContentReport.DisplayNameSpoof, 1, $"name shows {token}, sent from {from.Address}");
                break;
            }
        }

        foreach (var address in replyTo ?? [])
        {
            var domain = DomainOf(address);
            if (domain is null)
            {
                continue;
            }

            if (fromDomain is not null && !SameSite(domain, fromDomain))
            {
                report.Add(HiddenContentReport.ReplyToMismatch, 1, $"replies go to {domain}, sender is {fromDomain}");
            }

            if (UnicodeInspection.IsLookalikeDomain(domain))
            {
                report.Add(HiddenContentReport.LookalikeDomain, 1, "reply-to domain " + domain);
            }
        }
    }

    public static void Links(IEnumerable<MailLink> links, HiddenContentReport report)
    {
        foreach (var link in links)
        {
            var target = HostOf(link.Href);
            if (target is null)
            {
                continue;
            }

            if (UnicodeInspection.IsLookalikeDomain(target))
            {
                report.Add(HiddenContentReport.LookalikeDomain, 1, "link to " + target);
            }

            if (ShownDomain(InvisibleText.Strip(link.Text)) is { } shown && !SameSite(target, shown))
            {
                report.Add(HiddenContentReport.LinkMismatch, 1, $"link shows {shown} but goes to {target}");
            }
        }
    }

    public static void Attachments(IEnumerable<string> names, HiddenContentReport report)
    {
        foreach (var name in names)
        {
            var bidi = name.Any(c => c is '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E' or '\u2066' or '\u2067' or '\u2068' or '\u2069' or '\u200E' or '\u200F');
            if (bidi)
            {
                report.Add(HiddenContentReport.AttachmentBidi, 1, "real name: " + name.Replace('\u202E', '|').Replace('\u202D', '|'));
            }

            var clean = InvisibleText.Strip(name).Trim().TrimEnd('.', ' ');
            var parts = clean.Split('.');
            if (parts.Length < 2)
            {
                continue;
            }

            var last = parts[^1];
            if (RiskyExtensions.Contains(last))
            {
                report.Add(HiddenContentReport.RiskyAttachment, 1, clean);
                if (parts.Length >= 3 && DocumentExtensions.Contains(parts[^2]))
                {
                    report.Add(HiddenContentReport.DoubleExtension, 1, clean);
                }
            }
        }
    }

    /// <summary>Domains found in plain text (no HTML links to compare): only the look-alike check applies.</summary>
    public static void TextDomains(string text, HiddenContentReport report)
    {
        foreach (var token in text.Split([' ', '\n', '\r', '\t', '<', '>', '(', ')', '"', '\'', ',', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var host = HostOf(token) ?? (LooksLikeDomain(token.TrimEnd('.', '/')) ? token.TrimEnd('.', '/') : null);
            if (host is not null && host.Contains('.') && UnicodeInspection.IsLookalikeDomain(host))
            {
                report.Add(HiddenContentReport.LookalikeDomain, 1, host);
            }
        }
    }

    public static string? DomainOf(string address)
    {
        var at = address.LastIndexOf('@');
        var domain = at >= 0 ? address[(at + 1)..].Trim().TrimEnd('>', '.').ToLowerInvariant() : null;
        return string.IsNullOrEmpty(domain) || !domain.Contains('.') ? null : domain;
    }

    /// <summary>The host of an absolute URL (any scheme with "//"), lower-cased, or null.</summary>
    public static string? HostOf(string url)
    {
        var start = url.IndexOf("://", StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        var rest = url[(start + 3)..];
        var end = rest.IndexOfAny(['/', '?', '#', ':', ' ']);
        var host = (end >= 0 ? rest[..end] : rest).ToLowerInvariant();
        var at = host.LastIndexOf('@');
        host = at >= 0 ? host[(at + 1)..] : host;
        return host.Length == 0 ? null : host;
    }

    /// <summary>The domain a link's text shows ("https://bank.example.com/login" or "www.bank.example.com"), or null.</summary>
    private static string? ShownDomain(string text)
    {
        var trimmed = text.Trim();
        if (HostOf(trimmed) is { } host)
        {
            return host;
        }

        var token = trimmed.Split([' ', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(LooksLikeDomain);
        return token?.Split('/')[0].TrimEnd('.').ToLowerInvariant();
    }

    private static bool LooksLikeDomain(string token)
    {
        var host = token.Split('/')[0].TrimEnd('.');
        var labels = host.Split('.');
        return labels.Length >= 2 && labels.All(l => l.Length > 0 && l.All(c => char.IsLetterOrDigit(c) || c == '-'))
            && labels[^1].Length >= 2 && labels[^1].All(char.IsLetter);
    }

    /// <summary>Same host, or one is a subdomain of the other ("www.bank.example" and "bank.example").</summary>
    private static bool SameSite(string a, string b)
    {
        a = a.StartsWith("www.", StringComparison.Ordinal) ? a[4..] : a;
        b = b.StartsWith("www.", StringComparison.Ordinal) ? b[4..] : b;
        return a == b || a.EndsWith("." + b, StringComparison.Ordinal) || b.EndsWith("." + a, StringComparison.Ordinal);
    }
}
