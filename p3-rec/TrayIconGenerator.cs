using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace p3_rec;

internal enum TrayIconGlyph
{
    ReadyPlay,
    RecordingDot,
    PausedBars,
    BusyDots,
    ErrorExclamation,
    StoppedSquare
}

internal static class TrayIconGenerator
{
    public static WindowIcon CreateStatusIcon(Color fillColor, TrayIconGlyph glyph)
    {
        const int size = 32;
        using var bitmap = new WriteableBitmap(
            new PixelSize(size, size),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Unpremul);

        using (var fb = bitmap.Lock())
        {
            byte[] row = new byte[size * 4];
            double center = (size - 1) / 2.0;
            const double darkOutlineRadius = 14.5;
            const double whiteRingRadius = 13.0;
            const double fillRadius = 11.2;

            for (int y = 0; y < size; y++)
            {
                Array.Clear(row);

                for (int x = 0; x < size; x++)
                {
                    double dx = x - center;
                    double dy = y - center;
                    double dist = Math.Sqrt(dx * dx + dy * dy);
                    int idx = x * 4;

                    // Antialiased coverage of the outer icon disc.
                    double outerCov = SmoothCoverage(dist - darkOutlineRadius);
                    if (outerCov <= 0.001)
                    {
                        continue;
                    }

                    // Start with subtle dark contrast border (visible on light panels).
                    double r = 24.0;
                    double g = 24.0;
                    double b = 27.0;
                    double a = outerCov * 0.75;

                    // Blend white ring over dark border.
                    double whiteCov = SmoothCoverage(dist - whiteRingRadius);
                    if (whiteCov > 0)
                    {
                        r = Lerp(r, 255.0, whiteCov);
                        g = Lerp(g, 255.0, whiteCov);
                        b = Lerp(b, 255.0, whiteCov);
                        a = Math.Max(a, whiteCov * 0.96);
                    }

                    // Blend colored fill over white ring.
                    double fillCov = SmoothCoverage(dist - fillRadius);
                    if (fillCov > 0)
                    {
                        r = Lerp(r, fillColor.R, fillCov);
                        g = Lerp(g, fillColor.G, fillCov);
                        b = Lerp(b, fillColor.B, fillCov);
                        a = Math.Max(a, fillCov);
                    }

                    // Blend crisp white state glyph on top (colorblind accessibility).
                    double glyphCov = ComputeGlyphCoverage(dx, dy, glyph);
                    if (glyphCov > 0)
                    {
                        r = Lerp(r, 255.0, glyphCov);
                        g = Lerp(g, 255.0, glyphCov);
                        b = Lerp(b, 255.0, glyphCov);
                        a = Math.Max(a, glyphCov);
                    }

                    row[idx + 0] = (byte)Math.Clamp(Math.Round(b), 0, 255);
                    row[idx + 1] = (byte)Math.Clamp(Math.Round(g), 0, 255);
                    row[idx + 2] = (byte)Math.Clamp(Math.Round(r), 0, 255);
                    row[idx + 3] = (byte)Math.Clamp(Math.Round(a * 255.0), 0, 255);
                }

                nint destRow = fb.Address + (y * fb.RowBytes);
                Marshal.Copy(row, 0, destRow, row.Length);
            }
        }

        return new WindowIcon(bitmap);
    }

    private static double ComputeGlyphCoverage(double dx, double dy, TrayIconGlyph glyph) => glyph switch
    {
        TrayIconGlyph.ReadyPlay => SmoothCoverage(PlayTriangleSdf(dx, dy)),

        TrayIconGlyph.RecordingDot => SmoothCoverage(CircleSdf(dx, dy, 3.2)),

        TrayIconGlyph.PausedBars => Math.Max(
            SmoothCoverage(BoxSdf(dx + 2.7, dy, 1.4, 4.2)),
            SmoothCoverage(BoxSdf(dx - 2.7, dy, 1.4, 4.2))),

        TrayIconGlyph.BusyDots => Math.Max(
            Math.Max(
                SmoothCoverage(CircleSdf(dx + 5.0, dy, 1.7)),
                SmoothCoverage(CircleSdf(dx, dy, 1.7))),
            SmoothCoverage(CircleSdf(dx - 5.0, dy, 1.7))),

        TrayIconGlyph.ErrorExclamation => Math.Max(
            SmoothCoverage(BoxSdf(dx, dy + 2.5, 1.6, 4.0)),
            SmoothCoverage(CircleSdf(dx, dy - 5.0, 1.8))),

        TrayIconGlyph.StoppedSquare => SmoothCoverage(BoxSdf(dx, dy, 4.0, 4.0)),

        _ => 0.0
    };

    // Right-pointing equilateral-ish play triangle centered slightly right for optical balance.
    private static double PlayTriangleSdf(double dx, double dy)
    {
        double leftEdge = -3.2 - dx;
        double topSlope = (dy + 0.56 * dx - 2.65) / 1.146;
        double bottomSlope = (-dy + 0.56 * dx - 2.65) / 1.146;
        return Math.Max(leftEdge, Math.Max(topSlope, bottomSlope));
    }

    private static double CircleSdf(double dx, double dy, double radius)
        => Math.Sqrt(dx * dx + dy * dy) - radius;

    private static double BoxSdf(double dx, double dy, double halfW, double halfH)
    {
        double qx = Math.Abs(dx) - halfW;
        double qy = Math.Abs(dy) - halfH;
        return Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0))
            + Math.Min(Math.Max(qx, qy), 0);
    }

    private static double SmoothCoverage(double signedDistance)
    {
        double t = Math.Clamp(0.5 - signedDistance, 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
}
