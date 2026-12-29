using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Mediux.Selection;

/// <summary>
/// Matches Jellyfin collection names to MediUX collection titles.
/// </summary>
public static partial class CollectionMatcher
{
    /// <summary>
    /// Finds the titles for a collection name. A title with the same name wins; otherwise every part of the
    /// franchise matches, so "Star Trek" finds "Star Trek: The Original Series Collection".
    /// </summary>
    public static IReadOnlyList<T> Match<T>(string? name, IEnumerable<T> candidates, Func<T, string?> getTitle)
    {
        var wanted = Normalize(name);
        if (wanted.Length == 0)
        {
            return [];
        }

        var all = candidates.ToList();
        var exact = all.Where(c => Normalize(getTitle(c)) == wanted).ToList();
        return exact.Count > 0
            ? exact
            : all.Where(c => Normalize(FranchisePart(getTitle(c))) == wanted).ToList();
    }

    /// <summary>
    /// Reduces a collection name to comparable words, without a leading "The" or a trailing "Collection".
    /// </summary>
    public static string Normalize(string? name)
    {
        var words = NonWordRegex().Replace(name ?? string.Empty, " ").Trim().ToLowerInvariant();
        return AffixRegex().Replace(words, string.Empty);
    }

    private static string? FranchisePart(string? title)
        => title is null ? null : SubtitleRegex().Split(title, 2)[0];

    [GeneratedRegex(@"[^\p{L}\p{M}\p{N}]+")]
    private static partial Regex NonWordRegex();

    [GeneratedRegex(@"^the (?=.)| (collection|saga|trilogy|series|franchise)$")]
    private static partial Regex AffixRegex();

    [GeneratedRegex(@"\s*[:(]|\s+[-–—]\s+")]
    private static partial Regex SubtitleRegex();
}
