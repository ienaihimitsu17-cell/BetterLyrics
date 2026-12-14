using System.Collections.Generic;

namespace BetterLyrics.WinUI3.Controls.Flow;

/// <summary>
/// Line icons of the approved "흐름 v2" mockup (24×24, stroked, round caps), generated from the same SVG
/// so the app draws exactly what the design shows.
/// </summary>
internal static class FlowIcons
{
    public static readonly IReadOnlyDictionary<string, string[]> Paths = new Dictionary<string, string[]>
    {
        ["play"] = ["M 7 5 l 12 7 -12 7 V 5 z"],
        ["pause"] = ["M 8 5 v 14 M 16 5 v 14"],
        ["prev"] = ["M 19 5 L 9 12 l 10 7 V 5 z", "M 5 5 v 14"],
        ["next"] = ["M 5 5 l 10 7 -10 7 V 5 z", "M 19 5 v 14"],
        ["shuffle"] = ["M 4 7 h 3 l 10 10 h 3 M 4 17 h 3 l 3 -3 M 14 10 l 3 -3 h 3", "M 18 4 l 3 3 -3 3 M 18 14 l 3 3 -3 3"],
        ["heart"] = ["M 12 20 s -7 -4.5 -7 -10 a 4 4 0 0 1 7 -2.6 A 4 4 0 0 1 19 10 c 0 5.5 -7 10 -7 10 z"],
        ["search"] = ["M 4 11 A 7 7 0 1 1 18 11 A 7 7 0 1 1 4 11 Z", "M 20 20 l -4 -4"],
        ["addnext"] = ["M 4 6 h 11 M 4 12 h 11 M 4 18 h 7", "M 18 14 v 6 M 15 17 h 6"],
        ["grip"] = ["M 9 6 h 0.01 M 15 6 h 0.01 M 9 12 h 0.01 M 15 12 h 0.01 M 9 18 h 0.01 M 15 18 h 0.01"],
        ["back"] = ["M 15 6 l -6 6 6 6"],
        ["close"] = ["M 6 6 l 12 12 M 18 6 L 6 18"],
        ["music"] = ["M 9 18 V 5 l 11 -2 v 13", "M 3 18 A 3 3 0 1 1 9 18 A 3 3 0 1 1 3 18 Z", "M 14 16 A 3 3 0 1 1 20 16 A 3 3 0 1 1 14 16 Z"],
        ["home"] = ["M 4 11 l 8 -7 8 7 v 9 h -5 v -6 H 9 v 6 H 4 z"],
        ["lib"] = ["M 5 4 H 9 A 1 1 0 0 1 10 5 V 19 A 1 1 0 0 1 9 20 H 5 A 1 1 0 0 1 4 19 V 5 A 1 1 0 0 1 5 4 Z", "M 14 4 l 6 2 -4 14 -6 -2 z"],
        ["layers"] = ["M 12 3 l 9 5 -9 5 -9 -5 9 -5 z", "M 3 13 l 9 5 9 -5"],
        ["lock"] = ["M 7 11 H 17 A 2 2 0 0 1 19 13 V 18 A 2 2 0 0 1 17 20 H 7 A 2 2 0 0 1 5 18 V 13 A 2 2 0 0 1 7 11 Z", "M 8 11 V 8 a 4 4 0 0 1 8 0 v 3"],
        ["vol"] = ["M 4 9 v 6 h 4 l 5 4 V 5 L 8 9 H 4 z", "M 16 9 a 4 4 0 0 1 0 6", "M 18.5 6.5 a 8 8 0 0 1 0 11"],
        ["gear"] = ["M 9 12 A 3 3 0 1 1 15 12 A 3 3 0 1 1 9 12 Z", "M 12 2 v 3 M 12 19 v 3 M 2 12 h 3 M 19 12 h 3 M 4.9 4.9 l 2.1 2.1 M 17 17 l 2.1 2.1 M 4.9 19.1 L 7 17 M 17 7 l 2.1 -2.1"],
        ["auto"] = ["M 4 12 a 8 8 0 0 1 14 -5.3 L 20 9", "M 20 4 v 5 h -5", "M 20 12 a 8 8 0 0 1 -14 5.3 L 4 15", "M 4 20 v -5 h 5"],
        ["check"] = ["M 5 12 l 5 5 9 -10"],
        ["radio"] = ["M 10 12 A 2 2 0 1 1 14 12 A 2 2 0 1 1 10 12 Z", "M 8 8 a 6 6 0 0 0 0 8 M 16 8 a 6 6 0 0 1 0 8 M 5 5 a 10 10 0 0 0 0 14 M 19 5 a 10 10 0 0 1 0 14"],
    };
}
