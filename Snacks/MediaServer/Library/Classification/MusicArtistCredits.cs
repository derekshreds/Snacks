using System.Text.RegularExpressions;

namespace Snacks.MediaServer.Library.Classification;

/// <summary>
/// Resolves identities separately from a track's printed credit. Names seen independently on the
/// release or its artist folder disambiguate punctuation that can also be part of a band's name.
/// </summary>
internal sealed partial class MusicArtistCredits
{
    [GeneratedRegex(@"(?<=\S)(?:\s*[(\[]\s*(?:feat(?:uring)?\.?|ft\.?|with|w/)\s+|\s+(?:feat(?:uring)?\.?|ft\.?|w/|vs\.?|x)\s+|\s*[|×]\s*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Feature();

    [GeneratedRegex(@"\s*(?:,|&|/)\s*|\s+(?:and|with|\+)\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Join();

    private readonly HashSet<string> _names = new(StringComparer.Ordinal);

    public MusicArtistCredits(IEnumerable<string> names)
    {
        // A record of duets may never list its lead alone. Two distinct partners also
        // corroborate a lead. Repeated tracks or multiple encodes of one duet do not.
        var partners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in names.Distinct(StringComparer.Ordinal).SelectMany(ExplicitNames))
        {
            _names.Add(TitleNormalizer.Normalize(part));
            var pair = Join().Split(part, 3);
            if (pair.Length != 2 || pair.Any(string.IsNullOrWhiteSpace)) continue;
            var lead = TitleNormalizer.Normalize(pair[0]);
            var guest = TitleNormalizer.Normalize(pair[1]);
            if (!partners.TryAdd(lead, guest) && partners[lead] != guest) _names.Add(lead);
        }
    }

    private static IEnumerable<string> ExplicitNames(string credit)
    {
        var parts = Feature().Split(credit);
        for (var i = 0; i < parts.Length; i++)
        {
            var name = parts[i].Trim();
            if (i > 0) name = name.TrimEnd(')', ']').TrimEnd();
            if (name.Length > 0) yield return name;
        }
    }

    // Prefer the longest independently named side. For "A & B feat. C" and "A & B / Guest",
    // an established "A & B" stays intact. Never assume a slash or a comma means two people.
    private IEnumerable<string> NamedParts(string credit)
    {
        Match? boundary = null;
        var longest = 0;
        foreach (Match separator in Join().Matches(credit))
        {
            var left = credit[..separator.Index];
            var right = credit[(separator.Index + separator.Length)..];
            if (left.Length == 0 || right.Length == 0) continue;
            if (left.Length > longest && _names.Contains(TitleNormalizer.Normalize(left)))
                (boundary, longest) = (separator, left.Length);
            if (right.Length > longest && _names.Contains(TitleNormalizer.Normalize(right)))
                (boundary, longest) = (separator, right.Length);
        }
        if (boundary == null) return [credit];
        var before = credit[..boundary.Index];
        var after = credit[(boundary.Index + boundary.Length)..];
        return before.Length == longest ? [before, .. NamedParts(after)] : [.. NamedParts(before), after];
    }

    public IReadOnlyList<MusicArtistRef> Resolve(IReadOnlyList<string> values, IReadOnlyList<string> ids)
    {
        if (values.Count == 0) return [];
        var pieces = values.SelectMany((value, index) => ExplicitNames(value).Select(name => (Name: name, Index: index))).ToList();
        var names = pieces.SelectMany(p => NamedParts(p.Name).Select(name => (Name: name, p.Index))).ToList();
        // Some taggers supply a single joined string and an ordered MusicBrainz id per performer.
        if (ids.Count > names.Count)
        {
            var split = pieces.SelectMany(p => Join().Split(p.Name).Select(name => (Name: name, p.Index))).ToList();
            if (split.Count == ids.Count && split.All(p => p.Name.Length > 0)) names = split;
        }

        var result = new List<MusicArtistRef>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < names.Count; i++)
        {
            var (name, index) = names[i];
            // Align ids to a complete expansion or to the first performer of each original value.
            string? id = null;
            var first = i == 0 || names[i - 1].Index != index;
            if (ids.Count == names.Count) id = ids[i];
            else if (ids.Count == values.Count && first) id = ids[index];
            else if (i == 0 && values.Count == 1 && ids.Count > 0) id = ids[0];
            var artist = new MusicArtistRef(name, id)
            {
                JoinedCredit = id != null && first && name != values[index] ? values[index] : null,
            };
            if (seen.Add(artist.Key)) result.Add(artist);
        }
        return result;
    }
}
