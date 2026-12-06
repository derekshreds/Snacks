namespace Snacks.MediaServer.Playback.Markers;

/// <summary> A stretch of sound two fingerprints share: hashes <c>StartA…StartA + Length − 1</c> of one are hashes <c>StartB…</c> of the other. </summary>
/// <param name="StartA"> First hash of the stretch in the first fingerprint. </param>
/// <param name="StartB"> First hash of the stretch in the second. </param>
/// <param name="Length"> Hashes it spans (first to last matching one). </param>
/// <param name="Matching"> Hashes inside it that match (the rest are short gaps: speech or an effect over the music). </param>
public readonly record struct SharedRun(int StartA, int StartB, int Length, int Matching)
{
    /// <summary> Seconds it lasts. </summary>
    public double Seconds => Length * AudioFingerprint.SecondsPerHash;
}

/// <summary> Finds the longest stretch of sound two fingerprints share (<see cref="AudioFingerprint"/>). Pure: unit-tested. </summary>
public static class FingerprintMatch
{
    /// <summary> A hash this close (bits) to its counterpart is the same sound. </summary>
    public const int MaxBitErrors = 10;

    /// <summary> Non-matching hashes in a row a stretch may hold (about 2 s: a line of dialogue over the theme). </summary>
    public const int MaxGap = 20;

    /// <summary> Share of a stretch's hashes that must match. </summary>
    public const double MinMatchingShare = 0.5;

    /// <summary>
    ///     A stretch starts and ends only where matches are dense: <see cref="DenseCount"/> of <see cref="DenseWindow"/> hashes
    ///     in a row. (Unrelated hashes match by chance about 2.5 % of the time; a lone one just outside the shared sound must not
    ///     pull its edge out by up to a gap.)
    /// </summary>
    public const int DenseWindow = 6;

    /// <summary> Matching hashes in <see cref="DenseWindow"/> that make a dense spot. </summary>
    public const int DenseCount = 4;

    /// <summary>
    ///     The longest stretch, over every alignment of the two, of at least <paramref name="minLength"/> hashes in which
    ///     hashes match (<see cref="MaxBitErrors"/>) with gaps of at most <see cref="MaxGap"/> between dense spots, from the
    ///     first matching hash of its first dense spot to the last of its last; null when there is none.
    /// </summary>
    /// <param name="a"> One fingerprint. </param>
    /// <param name="b"> The other. </param>
    /// <param name="minLength"> Shortest stretch (hashes). </param>
    public static SharedRun? Longest(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b, int minLength)
    {
        SharedRun? best = null;
        // Offset: index in b minus index in a.
        for (var offset = -(a.Length - 1); offset < b.Length; offset++)
        {
            var from = Math.Max(0, -offset);
            var to = Math.Min(a.Length, b.Length - offset);
            if (to - from < minLength || (best is { } known && to - from <= known.Length)) continue;
            // The last DenseWindow hashes' matches, as bits (bit 0 = this hash).
            var window = 0u;
            var runStart = -1;
            var lastDense = -1;
            var good = 0;
            for (var i = from; i < to; i++)
            {
                var match = AudioFingerprint.Distance(a[i], b[i + offset]) <= MaxBitErrors;
                window = ((window << 1) | (match ? 1u : 0u)) & ((1u << DenseWindow) - 1);
                if (match && runStart >= 0) good++;
                if (match && System.Numerics.BitOperations.PopCount(window) >= DenseCount)
                {
                    if (runStart < 0)
                    {
                        // The stretch starts at the dense spot's first matching hash.
                        var first = i - DenseWindow + 1;
                        while (first < i && ((window >> (i - first)) & 1u) == 0) first++;
                        runStart = Math.Max(from, first);
                        good = System.Numerics.BitOperations.PopCount(window);
                    }
                    lastDense = i;
                }
                else if (runStart >= 0 && i - lastDense > MaxGap)
                {
                    best = Better(best, runStart, lastDense, good, offset, minLength);
                    runStart = -1;
                    good = 0;
                }
            }
            if (runStart >= 0) best = Better(best, runStart, lastDense, good, offset, minLength);
        }
        return best;
    }

    private static SharedRun? Better(SharedRun? best, int start, int last, int good, int offset, int minLength)
    {
        var length = last - start + 1;
        good = Math.Min(good, length);
        if (length < minLength || good < length * MinMatchingShare) return best;
        if (best is { } known && known.Length >= length) return best;
        return new SharedRun(start, start + offset, length, good);
    }
}
