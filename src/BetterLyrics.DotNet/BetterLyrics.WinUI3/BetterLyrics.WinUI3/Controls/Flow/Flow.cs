using CommunityToolkit.WinUI;
using CommunityToolkit.WinUI.Media;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Xaml.Media.Animation;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using System;
using System.Collections.Generic;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Text;

namespace BetterLyrics.WinUI3.Controls.Flow;

/// <summary>
/// Building blocks of the approved "흐름 v2" music panel design. Every size, colour, gradient and spacing
/// here is copied from the mockup generator (flow2.py) so the app matches the mockup boards.
/// </summary>
internal static class Flow
{
    // ---- Colours (mockup: W / T2 .72 / T3 .55 / dark text #1A1020) -------------------------------
    public const uint W = 0xFFFFFFFF;
    public const uint T2 = 0xB8FFFFFF;
    public const uint T3 = 0x8CFFFFFF;
    public const uint Dark = 0xFF1A1020;
    public const uint Heart = 0xFFFF6B8A;
    public const uint Text85 = 0xD9FFFFFF;
    public const uint Text88 = 0xE0FFFFFF;
    public const uint GlassFill = 0x12FFFFFF;   // rgba(255,255,255,.07)
    public const uint GlassLine = 0x1AFFFFFF;   // rgba(255,255,255,.10)
    public const uint Line12 = 0x1FFFFFFF;      // rgba(255,255,255,.12)
    public const uint Line14 = 0x24FFFFFF;      // rgba(255,255,255,.14)
    public const uint Line22 = 0x38FFFFFF;      // rgba(255,255,255,.22)

    public static Color C(uint argb) => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
    public static SolidColorBrush B(uint argb) => new(C(argb));

    // Cover placeholders and card art of the mockup (COVERS / CARD_ART), used while pictures load.
    public static readonly (double Angle, (uint Color, double At)[] Stops)[] Covers =
    [
        (135, [(0xFF3A7BD5, 0), (0xFF00D2FF, 1)]),
        (135, [(0xFFF7971E, 0), (0xFFFFD200, 1)]),
        (135, [(0xFF8E2DE2, 0), (0xFF4A00E0, 1)]),
        (135, [(0xFF11998E, 0), (0xFF38EF7D, 1)]),
        (135, [(0xFFFC466B, 0), (0xFF3F5EFB, 1)]),
        (135, [(0xFF232526, 0), (0xFF6B6B6B, 1)]),
    ];

    public static readonly (double Angle, (uint Color, double At)[] Stops)[] CardArt =
    [
        (160, [(0xFFFF9A8B, 0), (0xFFFF6A88, 0.5), (0xFF6A3093, 1)]),
        (160, [(0xFF43C6AC, 0), (0xFF191654, 1)]),
        (160, [(0xFFF7971E, 0), (0xFFB91D73, 1)]),
        (160, [(0xFF4568DC, 0), (0xFFB06AB3, 1)]),
        (160, [(0xFF0F2027, 0), (0xFF2C5364, 1)]),
        (160, [(0xFFED4264, 0), (0xFFFFEDBC, 1)]),
    ];

    public static readonly (double Angle, (uint Color, double At)[] Stops) Liked = (135, [(0xFFFF5A7A, 0), (0xFF8E2DE2, 1)]);

    // ---- Fonts: Noto Sans KR (the mockup font), one file per weight ----------------------------
    private static readonly Dictionary<int, FontFamily> Families = [];

    /// <summary>What was found in each font file (for the log / troubleshooting).</summary>
    public static readonly Dictionary<int, string> FontStatus = [];

    public static FontFamily Font(int weight)
    {
        var w = weight >= 900 ? 900 : weight >= 800 ? 800 : weight >= 700 ? 700 : weight >= 600 ? 600 : weight >= 500 ? 500 : 400;
        if (Families.TryGetValue(w, out var family)) return family;
        var name = w switch { 900 => "Black", 800 => "ExtraBold", 700 => "Bold", 600 => "SemiBold", 500 => "Medium", _ => "Regular" };
        var uri = $"ms-appx:///Assets/Fonts/NotoSansKR-{name}.ttf";
        var familyName = $"Flow Sans {name}";
        try
        {
            // Read the family name stored inside the file, so XAML is pointed at exactly what DirectWrite sees.
            using var set = new CanvasFontSet(new Uri(uri));
            if (set.Fonts.Count > 0 && set.Fonts[0].FamilyNames.Values.FirstOrDefault() is { Length: > 0 } stored) familyName = stored;
            FontStatus[w] = $"{name}: {familyName} ({set.Fonts.Count} face)";
        }
        catch (Exception ex)
        {
            FontStatus[w] = $"{name}: not loaded ({ex.Message})";
        }
        family = new FontFamily($"{uri}#{familyName}");
        Families[w] = family;
        return family;
    }

    public static FontWeight Weight(int weight) => new() { Weight = (ushort)(weight >= 900 ? 900 : weight >= 800 ? 800 : weight >= 700 ? 700 : weight >= 600 ? 600 : weight >= 500 ? 500 : 400) };

    /// <summary>One line of text: line-height 1.3, ellipsis (mockup t()).</summary>
    public static TextBlock Text(string text, double size = 13, int weight = 700, uint color = W, double letterSpacingEm = 0)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontFamily = Font(weight),
            FontWeight = Weight(weight),
            Foreground = B(color),
            LineHeight = Math.Round(size * 1.3),
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (letterSpacingEm != 0) tb.CharacterSpacing = (int)Math.Round(letterSpacingEm * 1000);
        return tb;
    }

    // ---- Icons --------------------------------------------------------------------------------
    public static FrameworkElement Icon(string name, uint color, double size, double stroke = 2) => Icon(name, B(color), size, stroke);

    public static FrameworkElement Icon(string name, Brush brush, double size, double stroke = 2)
    {
        var canvas = new Canvas { Width = 24, Height = 24 };
        foreach (var data in FlowIcons.Paths[name])
        {
            var path = (Path)XamlReader.Load($"<Path xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" Data=\"{data}\"/>");
            path.Stroke = brush;
            path.StrokeThickness = stroke;
            path.StrokeStartLineCap = PenLineCap.Round;
            path.StrokeEndLineCap = PenLineCap.Round;
            path.StrokeLineJoin = PenLineJoin.Round;
            canvas.Children.Add(path);
        }
        return new Viewbox { Width = size, Height = size, Stretch = Stretch.Uniform, Child = canvas, VerticalAlignment = VerticalAlignment.Center };
    }

    /// <summary>A filled icon (e.g. the liked heart).</summary>
    public static FrameworkElement IconFilled(string name, uint color, double size, double stroke = 2)
    {
        var icon = (Viewbox)Icon(name, color, size, stroke);
        foreach (var child in ((Canvas)icon.Child).Children) ((Path)child).Fill = B(color);
        return icon;
    }

    // ---- Gradients ----------------------------------------------------------------------------
    /// <summary>CSS linear-gradient(angle, stops) for a box of the given size.</summary>
    public static LinearGradientBrush Linear(double angleDeg, double width, double height, params (uint Color, double At)[] stops)
    {
        var a = angleDeg * Math.PI / 180;
        var dx = Math.Sin(a);
        var dy = -Math.Cos(a);
        var w = Math.Max(1, width);
        var h = Math.Max(1, height);
        var length = Math.Abs(w * dx) + Math.Abs(h * dy);
        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            StartPoint = new Point((w / 2 - dx * length / 2) / w, (h / 2 - dy * length / 2) / h),
            EndPoint = new Point((w / 2 + dx * length / 2) / w, (h / 2 + dy * length / 2) / h),
        };
        foreach (var (color, at) in stops) brush.GradientStops.Add(new GradientStop { Color = C(color), Offset = at });
        return brush;
    }

    public static LinearGradientBrush Linear((double Angle, (uint Color, double At)[] Stops) g, double w, double h) => Linear(g.Angle, w, h, g.Stops);

    /// <summary>Keeps a CSS-angle gradient right while a stretching element changes its aspect ratio.</summary>
    public static void LinearFill(Border border, (double Angle, (uint Color, double At)[] Stops) g)
    {
        border.Background = Linear(g, Math.Max(1, border.Width), Math.Max(1, border.Height));
        border.SizeChanged += (_, e) => border.Background = Linear(g, e.NewSize.Width, e.NewSize.Height);
    }

    /// <summary>Panel background: two soft glows over a dark plum gradient (mockup BG).</summary>
    public static void PanelBackground(Panel host)
    {
        var baseLayer = new Border();
        var lin = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        lin.GradientStops.Add(new GradientStop { Color = C(0xFF2A1220), Offset = 0 });
        lin.GradientStops.Add(new GradientStop { Color = C(0xFF150A17), Offset = 0.5 });
        lin.GradientStops.Add(new GradientStop { Color = C(0xFF0C0711), Offset = 1 });
        baseLayer.Background = lin;

        host.Children.Insert(0, baseLayer);
        host.Children.Insert(1, new Border { Background = Glow(new Point(0.2, 0), 1.2, 0.6, 0x80FF8C5A) });
        host.Children.Insert(2, new Border { Background = Glow(new Point(1, 1), 0.9, 0.6, 0x667846DC) });
    }

    private static RadialGradientBrush Glow(Point center, double rx, double ry, uint color)
    {
        var brush = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            Center = center,
            GradientOrigin = center,
            RadiusX = rx,
            RadiusY = ry,
        };
        brush.GradientStops.Add(new GradientStop { Color = C(color), Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = C(color & 0x00FFFFFF), Offset = 0.6 });
        return brush;
    }

    /// <summary>Dark fade behind the floating mini player and menu (mockup: 170px).</summary>
    public static Brush BottomFade()
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        brush.GradientStops.Add(new GradientStop { Color = C(0x000C0711), Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = C(0xF50C0711), Offset = 0.55 });
        brush.GradientStops.Add(new GradientStop { Color = C(0xF50C0711), Offset = 1 });
        return brush;
    }

    // ---- Shadows ------------------------------------------------------------------------------
    /// <summary>CSS box-shadow: 0 offsetY blur colour.</summary>
    public static void DropShadow(FrameworkElement element, double offsetY, double blur, uint color, double cornerRadius)
    {
        Effects.SetShadow(element, new AttachedCardShadow
        {
            BlurRadius = blur,
            Offset = $"0,{offsetY}",
            Color = C(color | 0xFF000000),
            Opacity = (color >> 24) / 255.0,
            CornerRadius = cornerRadius,
        });
    }

    // ---- Rounding -----------------------------------------------------------------------------
    /// <summary>
    /// Fully rounded ends (CSS border-radius: 999px). XAML draws an oversized radius as an ellipse,
    /// so the radius is kept at exactly half the height instead.
    /// </summary>
    public static T Pill<T>(T element) where T : FrameworkElement
    {
        void Apply(double w, double h)
        {
            var r = Math.Max(0, Math.Min(w, h) / 2);
            if (element is Border b) b.CornerRadius = new CornerRadius(r);
            else if (element is Grid g) g.CornerRadius = new CornerRadius(r);
            else if (element is StackPanel sp) sp.CornerRadius = new CornerRadius(r);
        }
        if (!double.IsNaN(element.Height)) Apply(double.IsNaN(element.Width) ? double.MaxValue : element.Width, element.Height);
        element.SizeChanged += (_, e) => Apply(e.NewSize.Width, e.NewSize.Height);
        return element;
    }

    private static CornerRadius Radius(double radius, double w, double h) => new(Math.Min(radius, Math.Min(w, h) / 2));

    // ---- Surfaces -----------------------------------------------------------------------------
    public static Border Glass(double radius)
    {
        var border = new Border
        {
            Background = B(GlassFill),
            BorderBrush = B(GlassLine),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(radius >= 999 ? 0 : radius),
        };
        return radius >= 999 ? Pill(border) : border;
    }

    /// <summary>A cover picture with the mockup gradient underneath while it loads.</summary>
    public static Grid Cover(string? url, double size, double radius, int placeholder, ImageSource? source = null)
    {
        var grid = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        radius = Math.Min(radius, size / 2);
        var under = new Border { CornerRadius = new CornerRadius(radius), Background = Linear(Covers[Math.Abs(placeholder) % Covers.Length], size, size) };
        grid.Children.Add(under);
        SetPicture(grid, url, source, radius, (int)Math.Ceiling(size * 2));
        return grid;
    }

    /// <summary>Square card art: picture over one of the mockup card gradients.</summary>
    public static Grid CardCover(string? url, double width, double height, double radius, int art)
    {
        var grid = new Grid { Width = width, Height = height };
        radius = Math.Min(radius, Math.Min(width, height) / 2);
        grid.Children.Add(new Border { CornerRadius = new CornerRadius(radius), Background = Linear(CardArt[Math.Abs(art) % CardArt.Length], width, height) });
        SetPicture(grid, url, null, radius, (int)Math.Ceiling(Math.Max(width, height) * 2));
        return grid;
    }

    /// <summary>Swaps the picture of a cover made by <see cref="Cover"/> (the gradient underneath stays).</summary>
    public static void SetCover(Grid cover, ImageSource? source, double radius)
    {
        while (cover.Children.Count > 1) cover.Children.RemoveAt(cover.Children.Count - 1);
        var size = double.IsNaN(cover.Width) ? 0 : cover.Width;
        SetPicture(cover, null, source, size > 0 ? Math.Min(radius, size / 2) : radius, 0);
    }

    private static void SetPicture(Grid grid, string? url, ImageSource? source, double radius, int decode)
    {
        ImageSource? image = source;
        if (image == null && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            image = new BitmapImage(uri) { DecodePixelWidth = Math.Min(decode, 600), DecodePixelType = DecodePixelType.Logical };
        if (image == null) return;
        grid.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(radius),
            Background = new ImageBrush { ImageSource = image, Stretch = Stretch.UniformToFill },
        });
    }

    // ---- Interaction --------------------------------------------------------------------------
    private static readonly ConditionalWeakTable<UIElement, object> Clickables = new();

    public static bool IsClickable(UIElement element) => Clickables.TryGetValue(element, out _);

    /// <summary>Marks an element that handles its own taps (seek bars, sliders) so drags never start on it.</summary>
    public static void MarkClickable(UIElement element) => Clickables.AddOrUpdate(element, true);

    /// <summary>True when the element (or one of its parents up to <paramref name="stop"/>) is a button.</summary>
    public static bool IsInsideClickable(DependencyObject? element, DependencyObject stop)
    {
        while (element != null && element != stop)
        {
            if (element is UIElement ui && Clickables.TryGetValue(ui, out _)) return true;
            element = VisualTreeHelper.GetParent(element);
        }
        return false;
    }

    /// <summary>Makes any element act as a button: tap, and an eased hover dim and press shrink.</summary>
    public static T Click<T>(T element, Action onClick, string? tooltip = null) where T : FrameworkElement
    {
        // Motion uses RenderTransform storyboards, never the Scale/Translation properties: those clash with
        // the composition shadows (ElementCompositionPreview) some elements carry.
        // (OpacityTransition is avoided too: it also blocks the composition shadows.)
        Clickables.AddOrUpdate(element, true);
        double pressed() => element.ActualWidth > 200 ? 0.985 : 0.94;

        element.Tapped += (_, e) => { e.Handled = true; onClick(); };
        element.PointerEntered += (_, _) => FadeTo(element, 0.86);
        element.PointerExited += (_, _) => { FadeTo(element, 1); ScaleTo(element, 1); };
        element.PointerPressed += (_, _) => ScaleTo(element, pressed());
        element.PointerReleased += (_, _) => ScaleTo(element, 1);
        element.PointerCanceled += (_, _) => { FadeTo(element, 1); ScaleTo(element, 1); };
        element.PointerCaptureLost += (_, _) => { FadeTo(element, 1); ScaleTo(element, 1); };
        if (element is Panel { Background: null } panel) panel.Background = B(0x00000000);
        if (element is Border { Background: null } border) border.Background = B(0x00000000);
        if (tooltip != null) ToolTipService.SetToolTip(element, tooltip);
        return element;
    }

    // ---- Motion (eased like macOS: fast start, long soft settle) ------------------------------
    public static EasingFunctionBase Ease => new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 6 };

    private static CompositeTransform TransformOf(UIElement element)
    {
        if (element.RenderTransform is CompositeTransform t) return t;
        t = new CompositeTransform();
        element.RenderTransform = t;
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        return t;
    }

    /// <summary>Eases an element's opacity (hover feedback).</summary>
    public static void FadeTo(UIElement element, double opacity, int ms = 160)
    {
        if (Math.Abs(element.Opacity - opacity) < 0.001) return;
        var a = new DoubleAnimation { To = opacity, Duration = TimeSpan.FromMilliseconds(ms), EasingFunction = Ease, FillBehavior = FillBehavior.Stop };
        Storyboard.SetTarget(a, element);
        Storyboard.SetTargetProperty(a, "Opacity");
        var sb = new Storyboard();
        sb.Children.Add(a);
        sb.Completed += (_, _) => element.Opacity = opacity;
        sb.Begin();
    }

    /// <summary>Eases an element's scale (press feedback).</summary>
    public static void ScaleTo(UIElement element, double scale, int ms = 180)
    {
        var t = TransformOf(element);
        if (Math.Abs(t.ScaleX - scale) < 0.001) return;
        var sb = new Storyboard();
        foreach (var path in new[] { "ScaleX", "ScaleY" })
        {
            var a = new DoubleAnimation { To = scale, Duration = TimeSpan.FromMilliseconds(ms), EasingFunction = Ease, FillBehavior = FillBehavior.Stop };
            Storyboard.SetTarget(a, t);
            Storyboard.SetTargetProperty(a, path);
            sb.Children.Add(a);
        }
        sb.Completed += (_, _) => { t.ScaleX = scale; t.ScaleY = scale; };
        sb.Begin();
    }

    /// <summary>Eases an element's horizontal/vertical offset to a target (sliding selection, snap back).</summary>
    public static void MoveTo(UIElement element, double x, double y, int ms = 420)
    {
        var t = TransformOf(element);
        var sb = new Storyboard();
        void Add(string path, double to)
        {
            var a = new DoubleAnimation { To = to, Duration = TimeSpan.FromMilliseconds(ms), EasingFunction = Ease, FillBehavior = FillBehavior.Stop };
            Storyboard.SetTarget(a, t);
            Storyboard.SetTargetProperty(a, path);
            sb.Children.Add(a);
        }
        Add("TranslateX", x);
        Add("TranslateY", y);
        sb.Completed += (_, _) => { t.TranslateX = x; t.TranslateY = y; };
        sb.Begin();
    }

    public static CompositeTransform Transform(UIElement element) => TransformOf(element);

    /// <summary>Slides/scales an element in from an offset while fading it in.</summary>
    public static Storyboard Enter(UIElement element, double dx, double dy, double fromScale = 1, int ms = 320)
    {
        var t = TransformOf(element);
        var sb = new Storyboard();
        void Add(DependencyObject target, string path, double from, double to)
        {
            var a = new DoubleAnimation { From = from, To = to, Duration = TimeSpan.FromMilliseconds(ms), EasingFunction = Ease, FillBehavior = FillBehavior.Stop };
            Storyboard.SetTarget(a, target);
            Storyboard.SetTargetProperty(a, path);
            sb.Children.Add(a);
        }
        Add(element, "Opacity", 0, 1);
        if (dx != 0) Add(t, "TranslateX", dx, 0);
        if (dy != 0) Add(t, "TranslateY", dy, 0);
        if (fromScale != 1) { Add(t, "ScaleX", fromScale, 1); Add(t, "ScaleY", fromScale, 1); }
        element.Opacity = 1;
        t.TranslateX = 0; t.TranslateY = 0; t.ScaleX = 1; t.ScaleY = 1;
        sb.Begin();
        return sb;
    }

    /// <summary>Fades/scales an element out, then runs <paramref name="done"/>.</summary>
    public static void Exit(UIElement element, double dx, double dy, double toScale, int ms, Action done)
    {
        var t = TransformOf(element);
        var sb = new Storyboard();
        void Add(DependencyObject target, string path, double to)
        {
            var a = new DoubleAnimation { To = to, Duration = TimeSpan.FromMilliseconds(ms), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
            Storyboard.SetTarget(a, target);
            Storyboard.SetTargetProperty(a, path);
            sb.Children.Add(a);
        }
        Add(element, "Opacity", 0);
        if (dx != 0) Add(t, "TranslateX", dx);
        if (dy != 0) Add(t, "TranslateY", dy);
        if (toScale != 1) { Add(t, "ScaleX", toScale); Add(t, "ScaleY", toScale); }
        sb.Completed += (_, _) =>
        {
            done();
            sb.Stop();
            element.Opacity = 1;
            t.TranslateX = 0; t.TranslateY = 0; t.ScaleX = 1; t.ScaleY = 1;
        };
        sb.Begin();
    }

    /// <summary>Smoothly changes a brush colour (used for the menu labels as the selection slides).</summary>
    public static void AnimateColor(SolidColorBrush brush, uint to, int ms = 260)
    {
        var a = new ColorAnimation { To = C(to), Duration = TimeSpan.FromMilliseconds(ms), EasingFunction = Ease, EnableDependentAnimation = true };
        Storyboard.SetTarget(a, brush);
        Storyboard.SetTargetProperty(a, "Color");
        var sb = new Storyboard();
        sb.Children.Add(a);
        sb.Begin();
    }

    // ---- Components (mockup helpers) ------------------------------------------------------------
    public static StackPanel Row(double spacing, params UIElement[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing, VerticalAlignment = VerticalAlignment.Center };
        foreach (var c in children) row.Children.Add(c);
        return row;
    }

    public static StackPanel Column(double spacing, params UIElement[] children)
    {
        var column = new StackPanel { Spacing = spacing };
        foreach (var c in children) column.Children.Add(c);
        return column;
    }

    /// <summary>Grid with an auto / star / auto layout and the mockup's flex gap.</summary>
    public static Grid Bar(double gap, UIElement? left, UIElement middle, UIElement? right)
    {
        var grid = new Grid { ColumnSpacing = gap };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (left != null) grid.Children.Add(left);
        Grid.SetColumn((FrameworkElement)middle, 1);
        grid.Children.Add(middle);
        if (right != null)
        {
            Grid.SetColumn((FrameworkElement)right, 2);
            grid.Children.Add(right);
        }
        return grid;
    }

    /// <summary>Pill button: white primary or translucent secondary (mockup btn()).</summary>
    public static Border PillButton(string label, string? icon, bool primary, Action onClick)
    {
        var fg = primary ? Dark : W;
        var row = Row(6);
        if (icon != null) row.Children.Add(Icon(icon, fg, 13, 2.2));
        row.Children.Add(Text(label, 12, 800, fg));
        var border = new Border
        {
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            CornerRadius = new CornerRadius(16),
            Background = B(primary ? 0xFFFFFFFF : 0x24FFFFFF),
            Child = row,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        return Click(border, onClick);
    }

    /// <summary>Filter chip (30px, fully round). Selection eases between white and translucent.</summary>
    public static Border Chip(string label, bool on, Action onClick)
    {
        var text = Text(label, 12, 700, on ? Dark : Text85);
        var chip = new Border
        {
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(15),
            Background = B(on ? 0xFFFFFFFF : 0x1AFFFFFF),
            BackgroundTransition = new BrushTransition { Duration = TimeSpan.FromMilliseconds(220) },
            Child = text,
        };
        return Click(chip, onClick);
    }

    private static void SetChip(Border chip, bool on)
    {
        chip.Background = B(on ? 0xFFFFFFFF : 0x1AFFFFFF);
        if (chip.Child is TextBlock t) t.Foreground = B(on ? Dark : Text85);
    }

    /// <summary>A scrolling row of chips; picking one moves the selection there before <c>onPick</c> runs.</summary>
    public static ScrollViewer Chips(IReadOnlyList<string> labels, int selected, Action<int> onPick)
    {
        var row = Row(8);
        var chips = new List<Border>();
        for (var i = 0; i < labels.Count; i++)
        {
            var index = i;
            var chip = Chip(labels[i], i == selected, () =>
            {
                for (var k = 0; k < chips.Count; k++) SetChip(chips[k], k == index);
                onPick(index);
            });
            chips.Add(chip);
            row.Children.Add(chip);
        }
        return HorizontalScroll(row);
    }

    /// <summary>Chips that only navigate (no lasting selection), e.g. home moods.</summary>
    public static ScrollViewer Chips(IEnumerable<(string Label, bool On, Action Click)> chips)
    {
        var row = Row(8);
        foreach (var (label, on, click) in chips) row.Children.Add(Chip(label, on, click));
        return HorizontalScroll(row);
    }

    public static ScrollViewer HorizontalScroll(UIElement content) => new()
    {
        Content = content,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        HorizontalScrollMode = ScrollMode.Enabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollMode = ScrollMode.Disabled,
        IsHorizontalRailEnabled = true,
    };

    /// <summary>Section heading 15/900 with an optional link on the right.</summary>
    public static Grid Head(string title, string? link = null, Action? onLink = null)
        => Bar(12, null, Text(title, 15, 900), link == null ? null : Click(Text(link, 12, 700, T2), onLink ?? (() => { })));

    public static TextBlock Muted(string text) => new()
    {
        Text = text,
        FontSize = 12,
        FontFamily = Font(500),
        FontWeight = Weight(500),
        Foreground = B(T2),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 18,
        Margin = new Thickness(8, 4, 8, 4),
    };

    public static Border SearchTrigger(Action onClick)
    {
        var kbd = new Border
        {
            Padding = new Thickness(6, 1, 6, 1),
            CornerRadius = new CornerRadius(5),
            BorderBrush = B(Line22),
            BorderThickness = new Thickness(1),
            Child = Text("Ctrl K", 10, 400, T3),
        };
        var glass = Glass(16);
        glass.Height = 32;
        glass.Padding = new Thickness(12, 0, 12, 0);
        glass.Child = Row(8, Icon("search", W, 14), Text("검색", 12, 400, T2), kbd);
        return Click(glass, onClick, "검색 (Ctrl+K)");
    }

    /// <summary>Round close button (32px glass circle with the mockup's X).</summary>
    public static Border CloseButton(Action onClick)
    {
        var glass = Glass(16);
        glass.Width = 32;
        glass.Height = 32;
        glass.Child = new Grid { Children = { Icon("close", T2, 12, 2) } };
        ((Grid)glass.Child).HorizontalAlignment = HorizontalAlignment.Center;
        ((Grid)glass.Child).VerticalAlignment = VerticalAlignment.Center;
        return Click(glass, onClick, "닫기");
    }

    public static Border Kbd(string label) => new()
    {
        Padding = new Thickness(6, 1, 6, 1),
        CornerRadius = new CornerRadius(5),
        BorderBrush = B(Line22),
        BorderThickness = new Thickness(1),
        Child = Text(label, 10, 400, T3),
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>"‹ label" back link of sub screens.</summary>
    public static StackPanel Back(string label, uint color, Action onClick)
        => Click(Row(8, Icon("back", color, 16), Text(label, 12, 700, color)), onClick, "뒤로");

    /// <summary>Round white play button with a dark play glyph (sizes from the mockup).</summary>
    public static Border RoundPlay(double size, double iconSize, Action onClick, string icon = "play", double stroke = 2.4) => Click(new Border
    {
        Width = size,
        Height = size,
        CornerRadius = new CornerRadius(size / 2),
        Background = B(0xFFFFFFFF),
        Child = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Children = { Icon(icon, Dark, iconSize, stroke) } },
    }, onClick, "재생");

    public static Grid Centered(UIElement child) => new()
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Children = { child },
    };

    public static FrameworkElement Gap(double height) => new Border { Height = height };

    public static void OnTapped(UIElement element, TappedEventHandler handler) => element.Tapped += handler;
}
