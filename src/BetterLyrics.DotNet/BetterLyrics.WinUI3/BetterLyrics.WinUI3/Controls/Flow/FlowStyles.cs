using BetterLyrics.Core.Models.Lyrics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using static BetterLyrics.WinUI3.Controls.Flow.Flow;

namespace BetterLyrics.WinUI3.Controls.Flow;

/// <summary>The four widget styles of the approved mockups (numbers as in the mockups).</summary>
public enum FlowStyleKind
{
    Glass = 1,
    AlbumColor = 2,
    Minimal = 3,
    AlbumBackground = 5,
}

/// <summary>Colours of one style (mockup 상세 4 · 스타일별 위젯).</summary>
internal sealed record FlowTokens(
    uint Text, uint Sub, uint Dim, uint Track, uint Fill,
    uint Accent, uint AccentText, uint Heart,
    double CoverRadius, double PanelRadius, uint? Border, bool IsDark)
{
    public const uint Liked = 0xFFFF5A7A;
}

/// <summary>Colours taken from the album art (for styles 2 and 3).</summary>
internal sealed record AlbumPalette(uint C1, uint C2, uint C3, uint Tint, uint Deep)
{
    /// <summary>The mockup's own colours, used until the album art is read.</summary>
    public static readonly AlbumPalette Default = new(0xFFE2553F, 0xFFA83273, 0xFF4A2384, 0xFFFFE3D6, 0xFF5A1A2E);

    public static async Task<AlbumPalette> FromImageAsync(byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0) return Default;
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            var writer = new DataWriter(stream.GetOutputStreamAt(0));
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            const uint n = 12;
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                new BitmapTransform { ScaledWidth = n, ScaledHeight = n, InterpolationMode = BitmapInterpolationMode.Fant },
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            var px = data.DetachPixelData();
            var colors = new List<(double H, double S, double L)>();
            for (var i = 0; i + 3 < px.Length; i += 4) colors.Add(ToHsl(px[i + 2], px[i + 1], px[i]));

            // Most colourful pixel leads; the second colour is the colourful one with the most different hue.
            var vivid = colors.OrderByDescending(c => c.S * (1 - Math.Abs(c.L - 0.5) * 2)).ToList();
            var lead = vivid[0];
            if (lead.S < 0.15) lead = (8, 0.7, 0.55); // grey cover: the mockup's coral
            var second = vivid.Take(vivid.Count / 2).OrderByDescending(c => HueDistance(c.H, lead.H)).FirstOrDefault();
            var h2 = second.S >= 0.2 && HueDistance(second.H, lead.H) > 25 ? second.H : lead.H - 43;

            var c1 = FromHsl(lead.H, Math.Max(lead.S, 0.62), 0.56);
            var c2 = FromHsl(h2, Math.Max(lead.S, 0.55), 0.43);
            var c3 = FromHsl(h2 - 60, 0.55, 0.32);
            var tint = FromHsl(lead.H, 1.0, 0.92);
            var deep = FromHsl(h2, 0.55, 0.23);
            return new AlbumPalette(c1, c2, c3, tint, deep);
        }
        catch (Exception)
        {
            return Default;
        }
    }

    private static double HueDistance(double a, double b)
    {
        var d = Math.Abs(((a - b) % 360 + 360) % 360);
        return Math.Min(d, 360 - d);
    }

    private static (double H, double S, double L) ToHsl(byte rb, byte gb, byte bb)
    {
        double r = rb / 255.0, g = gb / 255.0, b = bb / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var l = (max + min) / 2;
        if (max - min < 1e-6) return (0, 0, l);
        var d = max - min;
        var s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        double h = max == r ? (g - b) / d + (g < b ? 6 : 0) : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
        return (h * 60, s, l);
    }

    public static uint FromHsl(double h, double s, double l)
    {
        h = ((h % 360) + 360) % 360 / 360;
        s = Math.Clamp(s, 0, 1);
        l = Math.Clamp(l, 0, 1);
        double r, g, b;
        if (s == 0) r = g = b = l;
        else
        {
            var q = l < 0.5 ? l * (1 + s) : l + s - l * s;
            var p = 2 * l - q;
            r = Hue(p, q, h + 1.0 / 3);
            g = Hue(p, q, h);
            b = Hue(p, q, h - 1.0 / 3);
        }
        return 0xFF000000 | ((uint)Math.Round(r * 255) << 16) | ((uint)Math.Round(g * 255) << 8) | (uint)Math.Round(b * 255);
    }

    private static double Hue(double p, double q, double t)
    {
        if (t < 0) t += 1;
        if (t > 1) t -= 1;
        if (t < 1.0 / 6) return p + (q - p) * 6 * t;
        if (t < 0.5) return q;
        if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
        return p;
    }
}

internal static class FlowStyles
{
    public static FlowStyleKind Kind(int value) => value switch
    {
        1 => FlowStyleKind.Glass,
        2 => FlowStyleKind.AlbumColor,
        3 => FlowStyleKind.Minimal,
        _ => FlowStyleKind.AlbumBackground,
    };

    public static string Name(FlowStyleKind kind) => kind switch
    {
        FlowStyleKind.Glass => "1 글래스",
        FlowStyleKind.AlbumColor => "2 앨범 색 강조",
        FlowStyleKind.Minimal => "3 미니멀 클린",
        _ => "5 앨범 배경 (기본)",
    };

    /// <summary>Each style's own corner radius in the mockups (the slider starts there when a style is picked).</summary>
    public static int DefaultRadius(FlowStyleKind kind) => kind switch
    {
        FlowStyleKind.Glass => 18,
        FlowStyleKind.AlbumColor => 22,
        FlowStyleKind.Minimal => 10,
        _ => 26,
    };

    public static FlowTokens Tokens(FlowStyleKind kind, AlbumPalette p) => kind switch
    {
        FlowStyleKind.Glass => new(W, 0x9EFFFFFF, 0x59FFFFFFu, 0x38FFFFFFu, W, W, 0xFF1A1020, W, 12, 18, 0x38FFFFFFu, true),
        FlowStyleKind.AlbumColor => new(W, 0xBFFFFFFF, 0x73FFFFFFu, 0x47FFFFFFu, p.Tint, p.Tint, p.Deep, p.Tint, 16, 22, null, true),
        FlowStyleKind.Minimal => new(0xFF1C1C1E, 0xFF6E6E73, 0xFFB0B0B5, 0xFFE2E0DA, 0xFF1C1C1E, p.C1, W, p.C1, 6, 10, 0xFFDEDCD6, false),
        _ => new(W, 0xB8FFFFFF, 0x6BFFFFFFu, 0x40FFFFFFu, W, W, 0xFF2A1020, W, 12, 26, 0x1FFFFFFFu, true),
    };

    /// <summary>
    /// The background layers of a style's panel (album art, gradient, glass or paper), faded by the
    /// transparency setting. Returned layers go under the content inside a clipped, rounded border.
    /// </summary>
    public static IEnumerable<UIElement> Background(FlowStyleKind kind, AlbumPalette p, ImageSource? blurredArt, double opacity)
    {
        switch (kind)
        {
            case FlowStyleKind.Glass:
                // The window's acrylic blurs what is behind; this is the white glass tint on top.
                yield return new Border { Background = B(0x1AFFFFFFu), Opacity = opacity };
                break;

            case FlowStyleKind.AlbumColor:
            {
                var g = new Border { Opacity = opacity };
                LinearFill(g, (150, [(p.C1, 0), (p.C2, 0.55), (p.C3, 1)]));
                yield return g;
                break;
            }

            case FlowStyleKind.Minimal:
                yield return new Border { Background = B(0xFFFBFAF8), Opacity = opacity };
                break;

            default:
            {
                // Album art, heavily blurred (decoded tiny, stretched), under a dark wash for legible text.
                var art = new Grid { Opacity = opacity };
                art.Children.Add(new Border { Background = Linear(180, 1, 1, (0xFFA8553F, 0), (0xFF7A2F55, 0.55), (0xFF2E1848, 1)) });
                if (blurredArt != null)
                    art.Children.Add(new Border { Background = new ImageBrush { ImageSource = blurredArt, Stretch = Stretch.UniformToFill } });
                var wash = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
                wash.GradientStops.Add(new GradientStop { Color = C(0x800C0810), Offset = 0 });
                wash.GradientStops.Add(new GradientStop { Color = C(0xB80C0810), Offset = 1 });
                art.Children.Add(new Border { Background = wash });
                yield return art;
                break;
            }
        }
    }

    /// <summary>Album art decoded at a tiny size so stretching it gives a soft blur (blur 0–100%).</summary>
    public static async Task<ImageSource?> BlurredArtAsync(byte[]? bytes, int blurPercent)
    {
        if (bytes == null || bytes.Length == 0) return null;
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            var writer = new DataWriter(stream.GetOutputStreamAt(0));
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
            stream.Seek(0);
            var width = (int)Math.Round(160 - (160 - 6) * Math.Clamp(blurPercent, 0, 100) / 100.0);
            var bitmap = new BitmapImage { DecodePixelWidth = Math.Max(4, width), DecodePixelType = DecodePixelType.Physical };
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static async Task<ImageSource?> ArtAsync(byte[]? bytes, int decodeWidth)
    {
        if (bytes == null || bytes.Length == 0) return null;
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            var writer = new DataWriter(stream.GetOutputStreamAt(0));
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
            stream.Seek(0);
            var bitmap = new BitmapImage { DecodePixelWidth = decodeWidth, DecodePixelType = DecodePixelType.Logical };
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

/// <summary>Lyric lines around the playing position (shared by the widget and the music panel).</summary>
internal static class FlowLyrics
{
    public static int IndexAt(IList<LyricsLine>? lines, double ms)
    {
        if (lines == null || lines.Count == 0) return -1;
        var index = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].StartMs <= ms) index = i;
            else break;
        }
        return index;
    }

    public static string Line(IList<LyricsLine>? lines, int index) =>
        lines != null && index >= 0 && index < lines.Count ? lines[index].PrimaryText ?? string.Empty : string.Empty;

    /// <summary>The current line split into the part already sung and the rest.</summary>
    public static (string Sung, string Remaining) Parts(IList<LyricsLine>? lines, double ms)
    {
        if (lines == null || lines.Count == 0) return (string.Empty, string.Empty);
        var index = IndexAt(lines, ms);
        if (index < 0) return (string.Empty, lines[0].PrimaryText ?? string.Empty);
        var line = lines[index];
        var text = line.PrimaryText ?? string.Empty;
        if (text.Length == 0) return (string.Empty, string.Empty);

        int count;
        if (line.IsPrimaryHasRealSyllableInfo && line.PrimarySyllables.Count > 0)
            count = line.PrimarySyllables.Where(s => s.StartMs <= ms).Sum(s => s.Text.Length);
        else
        {
            var end = line.EndMs ?? (index + 1 < lines.Count ? lines[index + 1].StartMs : line.StartMs + 4000);
            var span = Math.Max(1, end - line.StartMs);
            count = (int)Math.Round(Math.Clamp((ms - line.StartMs) / span, 0, 1) * text.Length);
        }
        count = Math.Clamp(count, 0, text.Length);
        return (text[..count], text[count..]);
    }
}
