using System.Text.RegularExpressions;
using Maiordomus.Application.Common.Security;

namespace Maiordomus.Application.Features.Memory;

/// <summary>Text rules every memory write and read shares.</summary>
public static partial class MemoryText
{
    public const string Redacted = "[REDACTED]";
    public const int MaxContentLength = 50_000;
    public const int PreviewLength = 300;

    /// <summary>
    /// Replaces every <c>&lt;private&gt;…&lt;/private&gt;</c> block (any case, across lines) with
    /// <see cref="Redacted"/>. Runs before anything else so a secret never reaches a hash, a version
    /// snapshot or the search index.
    /// </summary>
    public static string StripPrivate(string text) => PrivateBlock().Replace(text, Redacted);

    /// <summary>
    /// SHA-256 of the lowercased content with whitespace runs collapsed to one space, so re-saving the
    /// same memory with different spacing or casing still counts as a duplicate.
    /// </summary>
    public static string NormalizedHash(string content) =>
        TokenHash.Sha256(Whitespace().Replace(content.Trim().ToLowerInvariant(), " "));

    /// <summary>At most <see cref="PreviewLength"/> characters, ellipsis included, so search stays cheap to read.</summary>
    public static string Preview(string content) =>
        content.Length <= PreviewLength ? content : string.Concat(content.AsSpan(0, PreviewLength - 1), "…");

    [GeneratedRegex("<private>.*?</private>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex PrivateBlock();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
