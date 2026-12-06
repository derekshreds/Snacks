using System.Numerics;

namespace Snacks.MediaServer.Playback.Markers;

/// <summary>
///     Audio fingerprints for finding the same stretch of sound in two files (an episode's theme song, its end credits).
///     Pure: unit-tested.
///     <para>
///         Mono PCM at <see cref="SampleRate"/> is cut into frames of <see cref="FrameSize"/> samples (0.37 s) every
///         <see cref="Hop"/> samples (about 0.1 s). Each frame gives one 32-bit hash: bit <c>m</c> says whether the energy
///         difference between bands <c>m</c> and <c>m + 1</c> (33 log-spaced bands, 300–2000 Hz) grew since the frame
///         before (Haitsma and Kalker's robust hash). The same sound gives hashes a few bits apart, whatever its level;
///         different sound gives about half the bits different.
///     </para>
/// </summary>
public static class AudioFingerprint
{
    /// <summary> Sample rate the PCM must have (ffmpeg <c>-ar 5512 -ac 1 -f s16le</c>). </summary>
    public const int SampleRate = 5512;

    /// <summary> Samples per analysis frame (0.37 s). </summary>
    public const int FrameSize = 2048;

    /// <summary> Samples between frames (about 0.1 s). </summary>
    public const int Hop = 551;

    /// <summary> Seconds between two hashes. </summary>
    public const double SecondsPerHash = (double)Hop / SampleRate;

    private const int Bands = 33;
    private const double LowHz = 300;
    private const double HighHz = 2000;

    private static readonly double[] Window = HannWindow(FrameSize);
    private static readonly int[] BandEdges = Edges();

    /// <summary>
    ///     The hashes of <paramref name="pcm"/>: one per hop, the first for the frame starting at sample <see cref="Hop"/>
    ///     (each hash compares a frame with the one before it). Hash <c>i</c> covers the sound from
    ///     <c>(i + 1) × SecondsPerHash</c> seconds after the PCM's start. Too little sound gives none.
    /// </summary>
    /// <param name="pcm"> Mono 16-bit samples at <see cref="SampleRate"/>. </param>
    public static uint[] Compute(ReadOnlySpan<short> pcm)
    {
        var frames = pcm.Length < FrameSize ? 0 : (pcm.Length - FrameSize) / Hop + 1;
        if (frames < 2) return [];
        var hashes = new uint[frames - 1];
        var re = new double[FrameSize];
        var im = new double[FrameSize];
        var previous = new double[Bands];
        var current = new double[Bands];
        for (var f = 0; f < frames; f++)
        {
            var offset = f * Hop;
            for (var i = 0; i < FrameSize; i++)
            {
                re[i] = pcm[offset + i] * Window[i];
                im[i] = 0;
            }
            Fft(re, im);
            for (var b = 0; b < Bands; b++)
            {
                double energy = 0;
                for (var k = BandEdges[b]; k < BandEdges[b + 1]; k++) energy += re[k] * re[k] + im[k] * im[k];
                current[b] = energy;
            }
            if (f > 0)
            {
                uint hash = 0;
                for (var m = 0; m < Bands - 1; m++)
                {
                    var now = current[m] - current[m + 1];
                    var before = previous[m] - previous[m + 1];
                    if (now - before > 0) hash |= 1u << m;
                }
                hashes[f - 1] = hash;
            }
            (previous, current) = (current, previous);
        }
        return hashes;
    }

    /// <summary> Seconds from the PCM's start that hash <paramref name="index"/> stands for. </summary>
    /// <param name="index"> A hash index. </param>
    public static double SecondsOf(int index) => (index + 1) * SecondsPerHash;

    /// <summary> Bits that differ between two hashes. </summary>
    /// <param name="a"> A hash. </param>
    /// <param name="b"> Another. </param>
    public static int Distance(uint a, uint b) => BitOperations.PopCount(a ^ b);

    /// <summary> FFT bin edges of the bands (log-spaced from <see cref="LowHz"/> to <see cref="HighHz"/>). </summary>
    private static int[] Edges()
    {
        var edges = new int[Bands + 1];
        for (var b = 0; b <= Bands; b++)
        {
            var hz = LowHz * Math.Pow(HighHz / LowHz, (double)b / Bands);
            edges[b] = (int)Math.Round(hz * FrameSize / SampleRate);
        }
        for (var b = 1; b <= Bands; b++) edges[b] = Math.Max(edges[b], edges[b - 1] + 1);
        return edges;
    }

    private static double[] HannWindow(int size)
    {
        var window = new double[size];
        for (var i = 0; i < size; i++) window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (size - 1));
        return window;
    }

    /// <summary> In-place radix-2 FFT (length a power of two). </summary>
    private static void Fft(double[] re, double[] im)
    {
        var n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (var length = 2; length <= n; length <<= 1)
        {
            var angle = -2 * Math.PI / length;
            var wRe = Math.Cos(angle);
            var wIm = Math.Sin(angle);
            for (var start = 0; start < n; start += length)
            {
                double curRe = 1, curIm = 0;
                var half = length >> 1;
                for (var k = 0; k < half; k++)
                {
                    var a = start + k;
                    var b = a + half;
                    var tRe = re[b] * curRe - im[b] * curIm;
                    var tIm = re[b] * curIm + im[b] * curRe;
                    re[b] = re[a] - tRe;
                    im[b] = im[a] - tIm;
                    re[a] += tRe;
                    im[a] += tIm;
                    var nextRe = curRe * wRe - curIm * wIm;
                    curIm = curRe * wIm + curIm * wRe;
                    curRe = nextRe;
                }
            }
        }
    }
}
