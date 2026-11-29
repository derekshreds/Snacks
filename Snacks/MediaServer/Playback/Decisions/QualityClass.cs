using System.Globalization;

namespace Snacks.MediaServer.Playback.Decisions;

/// <summary>
///     The one quality rule of playback: a picture's <b>class</b> is
///     the height of the smallest standard 16:9 box that holds its displayed size — 854×480, 1280×720, 1920×1080, 3840×2160 —
///     so a 2.39:1 1920×804 picture and a 2.76:1 1920×696 one are 1080, a 1280×536 one 720, and a 4:3 1440×1080 one 1080.
///     A picture of up to 1080 lines that is wider than the 1080 box (DCI 1998×1080 or 2048×858, 2560×1080) is still 1080,
///     one of up to 2160 lines wider than the 2160 box (DCI 4096×1716) still 2160; taller pictures are 4320. Sizes get the
///     player's slack (one line, 1 % of the width): rung sizes are rounded to even numbers.
///     <list type="bullet">
///         <item>A numeric <c>quality</c> q (create or PATCH) keeps a picture whose class is at most q: the Original is
///               kept exactly when its class ≤ q, and transcoded rungs are fitted into q's box (their class ≤ q).</item>
///         <item><c>variants[].quality</c> of a rung is its class (the Original's stays <c>original</c>).</item>
///         <item>Labels name the class: <c>480p</c>, <c>720p</c>, <c>1080p</c>, <c>4K</c>, <c>8K</c> (<see cref="Label"/>).</item>
///     </list>
///     SnacksPlayer's <c>quality.js</c> <c>classOfSize</c> applies the same boxes and slack.
/// </summary>
public static class QualityClass
{
    /// <summary> The standard boxes, smallest first: class (its height) and width. </summary>
    public static IReadOnlyList<(int Height, int Width)> Boxes { get; } = [(480, 854), (720, 1280), (1080, 1920), (2160, 3840)];

    /// <summary> Width slack of a box (a rebuilt or even-rounded width may be a few pixels over). </summary>
    public const double WidthSlack = 1.01;

    /// <summary> Height slack of a box, in lines. </summary>
    public const int HeightSlack = 1;

    /// <summary> The class above every box (taller than 2160 lines + slack). </summary>
    public const int AboveTopBox = 4320;

    /// <summary> The highest class a transcoded rung reaches (<see cref="TranscodeRungPlanner.MaxRungHeight"/>). </summary>
    private const int TopRungClass = 1080;

    /// <summary> The class of a <paramref name="width"/>×<paramref name="height"/> picture (as displayed). </summary>
    /// <param name="width"> Displayed width (≤ 0 = unknown: a 16:9 width is assumed). </param>
    /// <param name="height"> Displayed height. </param>
    public static int Of(int width, int height)
    {
        if (height <= 0) return Boxes[0].Height;
        var w = width > 0 ? width : (int)Math.Round(height * 16.0 / 9);
        // From the 1080 box up, a picture of the box's height that is wider than it stays in it (a 2560×1080 picture is no
        // 4K picture); below, a wider one is the next box's (1920×696 is 1080).
        foreach (var (boxHeight, boxWidth) in Boxes)
            if (height <= boxHeight + HeightSlack && (w <= boxWidth * WidthSlack || boxHeight >= TopRungClass)) return boxHeight;
        return AboveTopBox;
    }

    /// <summary> The name of a class: <c>480p</c>, <c>720p</c>, <c>1080p</c>, <c>4K</c> or <c>8K</c>. </summary>
    /// <param name="qualityClass"> A class from <see cref="Of"/>. </param>
    public static string Name(int qualityClass) => qualityClass switch
    {
        >= AboveTopBox => "8K",
        >= 2160        => "4K",
        _              => qualityClass.ToString(CultureInfo.InvariantCulture) + "p",
    };

    /// <summary> The label of a picture: the name of its class (a 1920×696 Original is <c>1080p</c>, a 640×360 one <c>480p</c>). </summary>
    /// <param name="width"> Displayed width. </param>
    /// <param name="height"> Displayed height. </param>
    public static string Label(int width, int height) => Name(Of(width, height));

    /// <summary> Whether a numeric <paramref name="quality"/> keeps a <paramref name="width"/>×<paramref name="height"/> picture (its class ≤ quality). </summary>
    /// <param name="quality"> The requested quality height (480, 720, 1080, 2160). </param>
    /// <param name="width"> Displayed width. </param>
    /// <param name="height"> Displayed height. </param>
    public static bool Keeps(int quality, int width, int height) => Of(width, height) <= quality;
}
