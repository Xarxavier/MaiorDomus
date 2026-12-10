using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Maiordomus.Agent.Infrastructure.Bridge;

/// <summary>
/// The texts the agent typed into each tab from chat (<c>send_text</c>, an <c>open_tab</c> prompt), so a finished turn the
/// terminal reports as typed there (<c>promptSource: "terminal"</c>) but that one of them started (a long paste can come back that
/// way, without its delivery id) is relabelled <c>bridge</c> and not shown back to the chat.
/// </summary>
/// <remarks>
/// <para>Lifetime: a text is kept for the turn it starts, however long: while its tab is busy (<c>working</c> or <c>waiting</c>,
/// <see cref="SetBusy"/>) nothing of that tab expires; once the tab is idle again (or a turn finishes there) the
/// <see cref="Window"/> starts over. A text that relabels a prompt is consumed (<see cref="TryConsume"/>), so the same text typed
/// later at the terminal is shown as typed there.</para>
/// <para>Memory: in memory only, hashes only (never the text): of the whole normalized text and, for a text longer than a
/// terminal reports, of the three cuts a terminal makes (the first 4 000 code points, or 3 999 plus <c>…</c>, or 3 997 plus
/// <c>...</c>). At most <see cref="MaxPerTab"/> texts per tab and <see cref="MaxTabs"/> tabs (the least recently used tab goes).</para>
/// </remarks>
internal sealed class RecentSends(TimeProvider time)
{
    public const int MaxPerTab = 10;
    public const int MaxTabs = BridgeRules.MaxTabs;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, TabSends> _byTab = new(StringComparer.Ordinal);

    public void Remember(string tabId, string text)
    {
        var normalized = Normalize(text);
        if (normalized.Length == 0)
        {
            return;
        }

        var sent = new Sent(Hash(normalized), CutHashes(text));
        lock (_gate)
        {
            var tab = Fresh(tabId, time.GetUtcNow(), create: true)!;
            tab.Sends.Add(sent);
            if (tab.Sends.Count > MaxPerTab)
            {
                tab.Sends.RemoveRange(0, tab.Sends.Count - MaxPerTab);
            }
        }
    }

    /// <summary>
    /// The tab's state as its terminal reports it: while busy nothing of it expires; becoming idle (or a finished turn there,
    /// <paramref name="busy"/> false) starts the <see cref="Window"/> over for what is still kept.
    /// </summary>
    public void SetBusy(string tabId, bool busy)
    {
        lock (_gate)
        {
            // A busy tab is tracked even before a text is sent to it: a text queued while it works stays for the turn it starts.
            if (Fresh(tabId, time.GetUtcNow(), create: busy) is not { } tab)
            {
                return;
            }

            if (tab.Busy && !busy)
            {
                tab.Since = time.GetUtcNow();
            }

            tab.Busy = busy;
        }
    }

    /// <summary>
    /// Whether a prompt reported for the tab is one of the texts typed there from chat: the same text once whitespace and line
    /// endings are normalized, or, when the terminal cut it (<paramref name="truncated"/>), one of that text's cuts. The match is
    /// removed, so it relabels one prompt only.
    /// </summary>
    public bool TryConsume(string tabId, string prompt, bool truncated)
    {
        var normalized = Normalize(prompt);
        if (normalized.Length == 0)
        {
            return false;
        }

        var hash = Hash(normalized);
        lock (_gate)
        {
            if (Fresh(tabId, time.GetUtcNow(), create: false) is not { } tab)
            {
                return false;
            }

            var index = tab.Sends.FindIndex(s => s.Hash == hash || (truncated && s.Cuts.Contains(hash)));
            if (index < 0)
            {
                return false;
            }

            tab.Sends.RemoveAt(index);
            return true;
        }
    }

    /// <summary>How many texts are kept for the tab now; for tests.</summary>
    public int Count(string tabId)
    {
        lock (_gate)
        {
            return Fresh(tabId, time.GetUtcNow(), create: false)?.Sends.Count ?? 0;
        }
    }

    /// <summary>The tab's entry with expired texts dropped (and empty idle tabs forgotten); the caller holds the lock.</summary>
    private TabSends? Fresh(string tabId, DateTimeOffset now, bool create)
    {
        foreach (var (id, entry) in _byTab.ToList())
        {
            if (!entry.Busy && now - entry.Since > Window)
            {
                entry.Sends.Clear();
            }

            if (entry.Sends.Count == 0 && !entry.Busy && id != tabId)
            {
                _byTab.Remove(id);
            }
        }

        if (_byTab.TryGetValue(tabId, out var tab))
        {
            if (create)
            {
                tab.Since = now;
            }

            return tab;
        }

        if (!create)
        {
            return null;
        }

        if (_byTab.Count >= MaxTabs)
        {
            _byTab.Remove(_byTab.MinBy(p => p.Value.Since).Key);
        }

        return _byTab[tabId] = new TabSends { Since = now };
    }

    /// <summary>The hashes of the cuts a terminal makes of a text over <see cref="BridgeRules.MaxPromptLength"/> code points; none for a shorter one.</summary>
    private static HashSet<UInt128> CutHashes(string text)
    {
        if (BridgeRules.CodePoints(text) <= BridgeRules.MaxPromptLength)
        {
            return [];
        }

        return
        [
            Hash(Normalize(FirstCodePoints(text, BridgeRules.MaxPromptLength))),
            Hash(Normalize(FirstCodePoints(text, BridgeRules.MaxPromptLength - 1) + "…")),
            Hash(Normalize(FirstCodePoints(text, BridgeRules.MaxPromptLength - 3) + "...")),
        ];
    }

    private static string FirstCodePoints(string text, int count)
    {
        var builder = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (count-- == 0)
            {
                break;
            }

            builder.Append(rune.ToString());
        }

        return builder.ToString();
    }

    /// <summary>
    /// Every run of whitespace (line endings included) as one space, trimmed; other control and format characters dropped, as
    /// <see cref="BridgeRules.CleanPrompt"/> drops them from a reported prompt.
    /// </summary>
    public static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in BridgeRules.WithoutFormatCharacters(text))
        {
            if (char.IsWhiteSpace(c))
            {
                space = builder.Length > 0;
                continue;
            }

            if (char.IsControl(c))
            {
                continue;
            }

            if (space)
            {
                builder.Append(' ');
                space = false;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    /// <summary>The first 128 bits of the SHA-256 of the text: plenty to tell ten texts apart.</summary>
    private static UInt128 Hash(string text) => BinaryPrimitives.ReadUInt128LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private sealed record Sent(UInt128 Hash, HashSet<UInt128> Cuts);

    private sealed class TabSends
    {
        public List<Sent> Sends { get; } = [];

        /// <summary>When the <see cref="Window"/> of this tab's texts started: the last text, or the tab turning idle.</summary>
        public DateTimeOffset Since { get; set; }

        public bool Busy { get; set; }
    }
}
