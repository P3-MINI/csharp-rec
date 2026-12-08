using Avalonia;

namespace p3_rec;

public readonly record struct ScreenBorderEdge(
    PixelPoint Position,
    int PixelWidth,
    int PixelHeight,
    double DipWidth,
    double DipHeight);

public static class ScreenBorderGeometry
{
    public const double DefaultBorderThicknessDip = 4.0;

    /// <summary>
    /// Computes 4 non-overlapping edge strips (Top, Bottom, Left, Right) around a monitor's bounds
    /// in both physical pixels (for native placement) and logical DIPs (for Avalonia Window sizing).
    /// </summary>
    public static ScreenBorderEdge[] ComputeMonitorEdges(
        PixelRect bounds,
        double scaling,
        double borderThicknessDip = DefaultBorderThicknessDip)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return [];
        }

        double safeScale = scaling > 0 && double.IsFinite(scaling) ? scaling : 1.0;
        double safeDip = borderThicknessDip > 0 && double.IsFinite(borderThicknessDip)
            ? borderThicknessDip
            : DefaultBorderThicknessDip;

        int thicknessPx = Math.Clamp(
            (int)Math.Round(safeDip * safeScale),
            min: 2,
            max: Math.Max(2, Math.Min(bounds.Width, bounds.Height) / 2));

        int sideHeightPx = Math.Max(0, bounds.Height - (2 * thicknessPx));

        var edges = new List<ScreenBorderEdge>(4)
        {
            // Top edge
            CreateEdge(bounds.X, bounds.Y, bounds.Width, thicknessPx, safeScale),
            // Bottom edge
            CreateEdge(bounds.X, bounds.Y + bounds.Height - thicknessPx, bounds.Width, thicknessPx, safeScale)
        };

        if (sideHeightPx > 0)
        {
            // Left edge (between top & bottom, no corner overlap)
            edges.Add(CreateEdge(bounds.X, bounds.Y + thicknessPx, thicknessPx, sideHeightPx, safeScale));
            // Right edge
            edges.Add(CreateEdge(bounds.X + bounds.Width - thicknessPx, bounds.Y + thicknessPx, thicknessPx, sideHeightPx, safeScale));
        }

        return [.. edges];
    }

    private static ScreenBorderEdge CreateEdge(int x, int y, int widthPx, int heightPx, double scale)
        => new(
            new PixelPoint(x, y),
            widthPx,
            heightPx,
            Math.Max(1.0, widthPx / scale),
            Math.Max(1.0, heightPx / scale));
}
