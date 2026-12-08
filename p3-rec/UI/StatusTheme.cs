using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace p3_rec;

/// <summary>View-layer mapping of <see cref="StatusKind"/> to colours, brushes and tray glyphs.</summary>
internal static class StatusTheme
{
    public static readonly Color RecordingColor = Color.Parse("#16A34A");
    public static readonly Color BusyColor = Color.Parse("#D97706");
    public static readonly Color ErrorColor = Color.Parse("#DC2626");
    public static readonly Color StoppedColor = Color.Parse("#6B7280");

    private static readonly IBrush RecordingBrush = new ImmutableSolidColorBrush(RecordingColor);
    private static readonly IBrush BusyBrush = new ImmutableSolidColorBrush(BusyColor);
    private static readonly IBrush ErrorBrush = new ImmutableSolidColorBrush(ErrorColor);
    private static readonly IBrush StoppedBrush = new ImmutableSolidColorBrush(StoppedColor);

    public static IBrush BrushFor(StatusKind kind) => kind switch
    {
        StatusKind.Recording => RecordingBrush,
        StatusKind.Error => ErrorBrush,
        StatusKind.Stopped => StoppedBrush,
        _ => BusyBrush
    };

    public static (Color Color, TrayIconGlyph Glyph) IconFor(StatusKind kind) => kind switch
    {
        StatusKind.Recording => (RecordingColor, TrayIconGlyph.RecordingDot),
        StatusKind.Error => (ErrorColor, TrayIconGlyph.ErrorExclamation),
        StatusKind.Stopped => (StoppedColor, TrayIconGlyph.StoppedSquare),
        _ => (BusyColor, TrayIconGlyph.BusyDots)
    };
}

/// <summary>Binds <see cref="StatusKind"/> to the status dot fill.</summary>
internal sealed class StatusKindBrushConverter : IValueConverter
{
    public static StatusKindBrushConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is StatusKind kind ? StatusTheme.BrushFor(kind) : StatusTheme.BrushFor(StatusKind.Busy);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
