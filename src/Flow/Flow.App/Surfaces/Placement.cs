namespace Flow.Surfaces;

internal enum TaskbarEdge { None, Bottom, Top, Left, Right }

// Work area and requested outer bounds are both in signed, physical desktop pixels.
internal static class Placement
{
    public static Native.RECT Fit(Native.RECT work, int x, int y, int width, int height)
    {
        // On a high-DPI display even the menu can be taller than the desktop.
        width = Math.Clamp(width, 1, Math.Max(1, work.Width));
        height = Math.Clamp(height, 1, Math.Max(1, work.Height));
        x = Math.Clamp(x, work.Left, Math.Max(work.Left, work.Right - width));
        y = Math.Clamp(y, work.Top, Math.Max(work.Top, work.Bottom - height));
        return new Native.RECT { Left = x, Top = y, Right = x + width, Bottom = y + height };
    }

    // Prefer the original position on either side. If neither fits, move the
    // pair together and take excess width from the lyrics first.
    internal static (Native.RECT Lyrics, Native.RECT Panel)? Dock(Native.RECT work, Native.RECT lyrics, double scale, double panelWidth, bool? rightSide = null)
    {
        int Px(double css) => (int)Math.Round(css * scale);
        int gap = Px(PanelSurface.Gap), minPanel = Px(340), minLyrics = Px(420), minHeight = Px(420);
        var available = work.Width - gap;
        if (available < minPanel + minLyrics || work.Height < minHeight) return null;
        var pw = Math.Clamp(Px(panelWidth), minPanel, available - minLyrics);
        var lw = Math.Clamp(lyrics.Width, minLyrics, available - pw);
        var h = Math.Clamp(lyrics.Height, minHeight, work.Height);
        var fitsRight = lyrics.Left + lw + gap + pw <= work.Right;
        var fitsLeft = lyrics.Left - gap - pw >= work.Left;
        var right = rightSide == false ? !fitsLeft && fitsRight : fitsRight || !fitsLeft;
        var pair = Fit(work, right ? lyrics.Left : lyrics.Left - gap - pw, lyrics.Top, lw + gap + pw, h);
        return (Fit(work, right ? pair.Left : pair.Right - lw, pair.Top, lw, h),
            Fit(work, right ? pair.Right - pw : pair.Left, pair.Top, pw, h));
    }

    internal static TaskbarEdge Edge(Native.RECT screen, Native.RECT bar)
    {
        if (bar.Width <= 0 || bar.Height <= 0) return TaskbarEdge.None;
        if (bar.Height > bar.Width)
            return bar.Left - screen.Left < screen.Right - bar.Right ? TaskbarEdge.Left : TaskbarEdge.Right;
        return bar.Top - screen.Top < screen.Bottom - bar.Bottom ? TaskbarEdge.Top : TaskbarEdge.Bottom;
    }
}
