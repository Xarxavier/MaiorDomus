using System.Text;

namespace Maiordomus.Application.Features.Memory;

/// <summary>Turns a free-text query into the terms both search implementations match.</summary>
public static class SearchTerms
{
    /// <summary>Terms shorter than this use the trigram/contains fallback instead of the tsvector.</summary>
    public const int MinFullTextLength = 3;

    public const int MaxTerms = 10;

    /// <summary>
    /// Lowercased, distinct runs of letters and digits, in order. Keeping only letters and digits means
    /// a term can never carry tsquery or LIKE syntax, so the Postgres adapter can build its query from
    /// them without escaping.
    /// </summary>
    public static IReadOnlyList<string> Parse(string? query)
    {
        var terms = new List<string>();
        if (string.IsNullOrWhiteSpace(query))
        {
            return terms;
        }

        var current = new StringBuilder();
        foreach (var c in query.ToLowerInvariant().Append(' '))
        {
            if (char.IsLetterOrDigit(c))
            {
                current.Append(c);
                continue;
            }

            if (current.Length > 0)
            {
                var term = current.ToString();
                current.Clear();
                if (!terms.Contains(term))
                {
                    terms.Add(term);
                }
            }
        }

        return terms.Take(MaxTerms).ToList();
    }
}
