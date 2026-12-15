namespace Flow.Surfaces;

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
}
