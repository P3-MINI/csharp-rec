using System.Globalization;
using System.Runtime.InteropServices;

namespace p3_rec;

internal sealed record DiagnosticContext(
    string VersionText,
    bool IsMockMode,
    string Username,
    string Hostname,
    bool TrayAvailable,
    string? LogFilePath,
    RecorderState State,
    int TotalRestartCount,
    string ElapsedText,
    string ErrorMessage);

/// <summary>Builds the sanitized clipboard summary shown to TAs when a student clicks "Copy Details".</summary>
internal static class DiagnosticSummaryBuilder
{
    public static string Build(
        DiagnosticContext context,
        IHostEnvironment environment,
        TimeProvider timeProvider)
    {
        var lines = new List<string>
        {
            $"App: FairPlay Recorder {context.VersionText}{(context.IsMockMode ? " [MOCK]" : string.Empty)}",
            $"Time (UTC): {timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)}",
            $"User: {context.Username}",
            $"Host: {context.Hostname}",
            $"OS: {RuntimeInformation.OSDescription} ({environment.Platform})",
            $"TrayAvailable: {context.TrayAvailable}"
        };

        if (environment.Platform == OSPlatform.Linux)
        {
            string session = environment.GetEnvironmentVariable("XDG_SESSION_TYPE") ?? "(unset)";
            string desktop = environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "(unset)";
            string display = environment.GetEnvironmentVariable("DISPLAY") ?? "(unset)";
            string wayland = environment.GetEnvironmentVariable("WAYLAND_DISPLAY") ?? "(unset)";
            lines.Add($"Display: XDG_SESSION_TYPE={session}, XDG_CURRENT_DESKTOP={desktop}, DISPLAY={display}, WAYLAND_DISPLAY={wayland}");
        }

        if (!string.IsNullOrWhiteSpace(context.LogFilePath))
        {
            lines.Add($"LogFile: {context.LogFilePath}");
        }

        lines.Add($"State: {context.State} (restarts: {context.TotalRestartCount})");
        lines.Add($"Elapsed: {context.ElapsedText}");
        lines.Add($"Error: {(string.IsNullOrWhiteSpace(context.ErrorMessage) ? "(none)" : context.ErrorMessage)}");
        return string.Join(Environment.NewLine, lines);
    }
}
