using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace p3_rec;

internal static class TrayIconGenerator
{
    public static WindowIcon CreateStatusIcon(Color fillColor)
    {
        const int size = 32;
        var bitmap = new WriteableBitmap(
            new PixelSize(size, size),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Unpremul);

        using (var fb = bitmap.Lock())
        {
            byte[] pixels = new byte[size * size * 4];
            double center = (size - 1) / 2.0;
            double outerRadius = 13.5;
            double innerRadius = 10.5;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    double dx = x - center;
                    double dy = y - center;
                    double dist = Math.Sqrt(dx * dx + dy * dy);
                    int idx = (y * size + x) * 4;

                    if (dist <= innerRadius)
                    {
                        pixels[idx + 0] = fillColor.B;
                        pixels[idx + 1] = fillColor.G;
                        pixels[idx + 2] = fillColor.R;
                        pixels[idx + 3] = 255;
                    }
                    else if (dist <= outerRadius)
                    {
                        pixels[idx + 0] = 255;
                        pixels[idx + 1] = 255;
                        pixels[idx + 2] = 255;
                        pixels[idx + 3] = 235;
                    }
                }
            }

            Marshal.Copy(pixels, 0, fb.Address, pixels.Length);
        }

        return new WindowIcon(bitmap);
    }
}
