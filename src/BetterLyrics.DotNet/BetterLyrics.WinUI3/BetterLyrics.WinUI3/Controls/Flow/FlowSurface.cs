using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Models.Settings;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Linq;
using static BetterLyrics.WinUI3.Controls.Flow.Flow;

namespace BetterLyrics.WinUI3.Controls.Flow;

/// <summary>
/// The rounded card every Flow surface sits on: the style's background (album art, glass, album
/// colours or paper), its border and shadow. Content goes in <see cref="Body"/>.
/// </summary>
internal sealed class FlowSurface : Grid
{
    private readonly Grid _clip = new();
    private readonly Grid _background = new();
    private readonly Border _border = new() { BorderThickness = new Thickness(1), IsHitTestVisible = false };
    private double _radius = 26;

    public Grid Body { get; } = new();

    public FlowSurface()
    {
        _clip.Children.Add(_background);
        _clip.Children.Add(Body);
        Children.Add(_clip);
        Children.Add(_border);
    }

    public double Radius
    {
        get => _radius;
        set
        {
            _radius = value;
            var r = new CornerRadius(value);
            _clip.CornerRadius = r;
            _border.CornerRadius = r;
        }
    }

    /// <summary>Repaints the background for the current style, album art and settings.</summary>
    public void Paint(FlowStyleKind kind, AlbumPalette palette, ImageSource? blurredArt, double opacity, FlowTokens tokens, double radius)
    {
        Radius = radius;
        _background.Children.Clear();
        if (kind == FlowStyleKind.Glass)
        {
            // WinUI 3 cannot blur what is behind a window, so the glass gets a soft dark base to stay readable.
            _background.Children.Add(new Border { Background = B(0x73201828u), Opacity = opacity });
        }
        foreach (var layer in FlowStyles.Background(kind, palette, blurredArt, opacity)) _background.Children.Add(layer);
        _border.BorderBrush = tokens.Border is uint border ? B(border) : null;
        _border.BorderThickness = new Thickness(tokens.Border is null ? 0 : 1);
    }

    /// <summary>The style's shadow (mockup: 0 20 50 .45 for style 5, softer for glass, a coloured glow for style 2).</summary>
    public static void Shadow(FrameworkElement host, FlowStyleKind kind, AlbumPalette palette, double radius)
    {
        switch (kind)
        {
            case FlowStyleKind.Glass: DropShadow(host, 10, 40, 0x40000000u, radius); break;
            case FlowStyleKind.AlbumColor: DropShadow(host, 0, 60, (palette.C1 & 0x00FFFFFFu) | 0x73000000u, radius); break;
            case FlowStyleKind.Minimal: DropShadow(host, 8, 24, 0x2E000000u, radius); break;
            default: DropShadow(host, 20, 50, 0x73000000u, radius); break;
        }
    }
}

/// <summary>Quick A B C D mode buttons (mockup 상세 5) and mode helpers.</summary>
internal static class FlowModes
{
    public static readonly string[] Codes = ["A", "B", "C", "D"];

    private static IDesktopModeService Service => Ioc.Default.GetRequiredService<IDesktopModeService>();

    public static string? ActiveCode => Service.ActiveMode?.Code;

    public static void Apply(string code)
    {
        try
        {
            Service.ApplyMode(code);
        }
        catch (Exception)
        {
            // The mode service reports problems with its own toast.
        }
    }

    public static DesktopMode? Mode(string code) => Service.Modes.FirstOrDefault(m => string.Equals(m.Code, code, StringComparison.OrdinalIgnoreCase));

    public static string Label(string code) => $"{code} {Mode(code)?.Name ?? code}";

    /// <summary>
    /// The segmented A B C D control: the active mode is a white circle. Clicking applies the mode at once.
    /// </summary>
    public static Border Segment(double size, Action<string>? picked = null, uint activeBack = W, uint activeText = 0xFF2A1020,
        uint idleText = 0xB8FFFFFF, uint trackBack = 0x47000000u, uint trackBorder = 0x24FFFFFFu)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        var active = ActiveCode;
        foreach (var code in Codes)
        {
            var on = string.Equals(code, active, StringComparison.OrdinalIgnoreCase);
            var label = Text(code, 11, 900, on ? activeText : idleText);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            label.VerticalAlignment = VerticalAlignment.Center;
            // A real Button: inside a lyrics window's top bar (a drag area) only buttons get clicks.
            var cell = new Button
            {
                Width = size,
                Height = size,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(size / 2),
                Background = B(on ? activeBack : 0x00000000u),
                Content = label,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            var hover = B(on ? activeBack : 0x1FFFFFFFu);
            cell.Resources["ButtonBackgroundPointerOver"] = hover;
            cell.Resources["ButtonBackgroundPressed"] = hover;
            cell.Resources["ButtonBorderBrushPointerOver"] = B(0x00000000u);
            cell.Resources["ButtonBorderBrushPressed"] = B(0x00000000u);
            ToolTipService.SetToolTip(cell, $"{Label(code)} (Ctrl+Alt+{Array.IndexOf(Codes, code) + 1})");
            var c = code;
            cell.Click += (_, _) =>
            {
                Apply(c);
                picked?.Invoke(c);
            };
            MarkClickable(cell);
            row.Children.Add(cell);
        }
        return new Border
        {
            Padding = new Thickness(3),
            CornerRadius = new CornerRadius((size + 6) / 2),
            Background = B(trackBack),
            BorderBrush = B(trackBorder),
            BorderThickness = new Thickness(1),
            Child = row,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }
}
