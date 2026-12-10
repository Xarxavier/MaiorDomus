// Shared source, compiled into the agent and the Telegram adapter (linked from their .csproj files): the agent masks a prompt
// before it leaves the machine and the server masks it again before posting it, and one copy keeps the two from drifting apart.
using System.Text.RegularExpressions;

namespace Maiordomus.Shared;

/// <summary>
/// Hides anything shaped like a secret in text about to be shown in a chat, replacing it with <see cref="Mask"/>. A best-effort
/// net, not a guarantee; it errs on the side of hiding too much. In order:
/// <list type="bullet">
/// <item>private key blocks (PEM), also when cut before their END line;</item>
/// <item>well-known token formats: OpenAI and Anthropic <c>sk-</c>, Stripe <c>sk_live_</c>/<c>sk_test_</c>/<c>rk_live_</c>/<c>rk_test_</c>,
/// GitHub <c>ghp_</c>/<c>gho_</c>/<c>ghs_</c>/<c>ghu_</c>/<c>ghr_</c>/<c>github_pat_</c>, GitLab <c>glpat-</c>, Slack <c>xox[abpr]-</c> and
/// <c>xapp-</c>, AWS <c>AKIA</c>/<c>ASIA</c> access key ids, Google <c>AIza</c> keys and <c>ya29.</c> tokens, Hugging Face <c>hf_</c>,
/// npm <c>npm_</c>, SendGrid <c>SG.x.y</c>, DigitalOcean <c>dop_v1_</c>, 52-character Azure DevOps personal access tokens, JWTs;</item>
/// <item>the password of a URL (<c>scheme://user:password@host</c>; user and host stay);</item>
/// <item>the credentials after <c>Bearer</c>, and after <c>Authorization: Basic|Digest|Token</c>;</item>
/// <item>in connection strings, the value of a secret key up to the next <c>;</c> or the end of the line (spaces included);</item>
/// <item>the value of <c>key=value</c> / <c>key: value</c> pairs (also JSON, with plain or escaped quotes) whose key contains a
/// password, passphrase, pwd, secret, private or access key, credentials, token, API key, client secret, auth or connection
/// string word; the key and the value's quotes stay;</item>
/// <item>with <c>truncated</c>, a token cut at the very end of the text after one of the known prefixes, however short.</item>
/// </list>
/// </summary>
/// <remarks>Every pattern runs with <see cref="RegexOptions.NonBacktracking"/>: linear in the input, so hostile text cannot stall it.</remarks>
internal static class SecretMasker
{
    public const string Mask = "•••";

    private const RegexOptions Options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;

    /// <summary>Words that make a key name a secret's, anywhere in the name (<c>DB_PASSWORD</c>, <c>aws_secret_access_key</c>).</summary>
    private const string SecretWords =
        @"(?:password|passphrase|pass|pwd|secret|private[_-]?key|access[_-]?key|credentials?|token|api[_-]?key|client[_-]?secret|auth|connection ?string)";

    /// <summary>A whole key name containing one of <see cref="SecretWords"/>.</summary>
    private const string SecretKey = @"[A-Za-z0-9_.-]*" + SecretWords + @"[A-Za-z0-9_.-]*";

    /// <summary>The prefixes of the token formats below, for a token cut at the end of a truncated text.</summary>
    private const string TokenPrefixes =
        @"(?:sk-ant-|sk-|sk_(?:live|test)_|rk_(?:live|test)_|gh[pousr]_|github_pat_|glpat-|xox[abpr]-|xapp-|AKIA|ASIA|AIza|ya29\.|hf_|npm_|SG\.|dop_v1_|eyJ)";

    /// <summary>A private key block, up to its END line or, when the text was cut, to the end of the text.</summary>
    private static readonly Regex PrivateKey = new(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----(?:[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----|[\s\S]*)",
        Options);

    private static readonly Regex Token = new(
        @"\b(?:sk-ant-[A-Za-z0-9_-]{16,}|sk-[A-Za-z0-9_-]{20,}|sk_(?:live|test)_[A-Za-z0-9]{16,}|rk_(?:live|test)_[A-Za-z0-9]{16,}" +
        @"|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_-]{20,}|xox[abpr]-[A-Za-z0-9-]{10,}|xapp-[A-Za-z0-9-]{10,}" +
        @"|(?:AKIA|ASIA)[A-Z0-9]{16}\b|AIza[0-9A-Za-z_-]{35}|ya29\.[A-Za-z0-9_-]{20,}|hf_[A-Za-z0-9]{30,}|npm_[A-Za-z0-9]{36}" +
        @"|SG\.[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,}|dop_v1_[a-f0-9]{64}" +
        @"|[a-z2-7]{52}\b|eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+)",
        Options);

    /// <summary>The password of a URL: everything kept but it.</summary>
    private static readonly Regex UrlPassword = new(@"\b([A-Za-z][A-Za-z0-9+.-]*://[^\s:/@]+:)([^\s@/]+)@", Options);

    private static readonly Regex Bearer = new(@"\b(Bearer\s+)[A-Za-z0-9._~+/-]+=*", Options | RegexOptions.IgnoreCase);

    private static readonly Regex AuthorizationScheme = new(
        @"(\bAuthorization\\?[""']?\s*[:=]\s*\\?[""']?\s*(?:Basic|Digest|Token)\s+)[A-Za-z0-9+/._~-]+=*",
        Options | RegexOptions.IgnoreCase);

    /// <summary>A secret key after a <c>;</c> of a connection string: its value runs to the next <c>;</c> or the end of the line.</summary>
    private static readonly Regex ConnectionPartAfter = new(@"(;\s*" + SecretKey + @"\s*=\s*)([^;\n""']+)", Options | RegexOptions.IgnoreCase);

    /// <summary>A secret key whose value ends at a <c>;</c> (the first part of a connection string): spaces included.</summary>
    private static readonly Regex ConnectionPartBefore = new(@"(\b" + SecretKey + @"\s*=\s*)([^;\n""']+);", Options | RegexOptions.IgnoreCase);

    /// <summary>
    /// The key (kept, with an optional closing quote, plain or escaped, and its separator) and its value: quoted with <c>\"</c>,
    /// <c>"</c> or <c>'</c> (to the closing quote or the end of the line), or up to whitespace, <c>,</c>, <c>;</c>, a quote or a bracket.
    /// </summary>
    private static readonly Regex KeyValue = new(
        @"(\b" + SecretKey + @"(?:\\?[""'])?\s*[:=]\s*)" +
        @"(\\""[^""\n]*?\\""|\\""[^""\n]*|""[^""\n]*""?|'[^'\n]*'?|[^\s,;""'}\]]+)",
        Options | RegexOptions.IgnoreCase);

    private static readonly Regex TrailingPartialToken = new(@"\b" + TokenPrefixes + @"[A-Za-z0-9_.+/=-]*\z", Options);

    /// <summary>The text with every secret-shaped part replaced by <see cref="Mask"/>, and whether anything was.</summary>
    /// <param name="truncated">The text was cut at its end: a token cut there is hidden too, whatever is left of it.</param>
    public static (string Text, bool Masked) MaskSecrets(string text, bool truncated = false)
    {
        var masked = false;
        string Hide(Match _)
        {
            masked = true;
            return Mask;
        }

        string KeepPrefix(Match m)
        {
            masked = true;
            return m.Groups[1].Value + Mask;
        }

        var result = PrivateKey.Replace(text, Hide);
        result = Token.Replace(result, Hide);
        if (truncated)
        {
            result = TrailingPartialToken.Replace(result, Hide);
        }

        result = UrlPassword.Replace(result, m => m.Groups[2].Value == Mask ? m.Value : KeepPrefix(m) + "@");
        result = Bearer.Replace(result, KeepPrefix);
        result = AuthorizationScheme.Replace(result, KeepPrefix);
        result = ConnectionPartAfter.Replace(result, m => IsHidden(m.Groups[2].Value) ? m.Value : KeepPrefix(m));
        result = ConnectionPartBefore.Replace(result, m => IsHidden(m.Groups[2].Value) ? m.Value : KeepPrefix(m) + ";");
        result = KeyValue.Replace(result, m =>
        {
            var key = m.Groups[1].Value;
            var value = m.Groups[2].Value;
            foreach (var quote in (string[])["\\\"", "\"", "'"])
            {
                if (!value.StartsWith(quote, StringComparison.Ordinal))
                {
                    continue;
                }

                var inner = value[quote.Length..];
                var closed = inner.EndsWith(quote, StringComparison.Ordinal);
                var content = closed ? inner[..^quote.Length] : inner;
                if (content.Length == 0 || IsHidden(content))
                {
                    return m.Value;
                }

                masked = true;
                return key + quote + Mask + (closed ? quote : string.Empty);
            }

            // An auth scheme name is not the secret: the credentials after it are handled above.
            if (IsHidden(value) || value.ToLowerInvariant() is "basic" or "bearer" or "digest" or "token")
            {
                return m.Value;
            }

            masked = true;
            return key + Mask;
        });
        return (result, masked);
    }

    /// <summary>Already masked: the mask alone, or an auth scheme followed by it (<c>Basic •••</c>, from the patterns above).</summary>
    private static bool IsHidden(string value)
    {
        var trimmed = value.Trim();
        if (trimmed == Mask)
        {
            return true;
        }

        var space = trimmed.IndexOf(' ', StringComparison.Ordinal);
        return space > 0 && trimmed[(space + 1)..].Trim() == Mask
            && trimmed[..space].ToLowerInvariant() is "basic" or "bearer" or "digest" or "token";
    }
}
