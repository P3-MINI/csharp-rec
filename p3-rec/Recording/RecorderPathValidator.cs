using System.Runtime.InteropServices;

namespace p3_rec;

public static class RecorderPathValidator
{
    private static readonly char[] WindowsInvalidSegmentChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string Validate(
        SmsRecordingPaths? paths,
        OSPlatform platform,
        RecorderOptions options,
        string? expectedFilename = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (paths is null)
        {
            throw new RecordingPathRejectedException("Server response did not include recording paths.");
        }

        if (expectedFilename is not null)
        {
            ValidateExpectedFilename(expectedFilename, platform);
        }

        IReadOnlyList<string> prefixes = options.GetAllowedPrefixes(platform);
        if (platform == OSPlatform.Linux)
        {
            return ValidateLinuxPath(paths.Linux, prefixes[0], expectedFilename);
        }

        if (platform == OSPlatform.Windows)
        {
            return ValidateWindowsPath(paths.Windows, prefixes, expectedFilename);
        }

        throw new RecordingPathRejectedException("Unsupported operating system. Only Linux and Windows are supported.");
    }

    private static void ValidateExpectedFilename(string filename, OSPlatform platform)
    {
        if (string.IsNullOrWhiteSpace(filename) ||
            ContainsControlChars(filename) ||
            filename.Contains('/') ||
            filename.Contains('\\') ||
            filename is "." or ".." ||
            filename != filename.Trim() ||
            !filename.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
        {
            throw new RecordingPathRejectedException("Server returned an invalid recording filename.");
        }

        if (platform == OSPlatform.Windows && !IsSafeWindowsSegment(filename))
        {
            throw new RecordingPathRejectedException("Server returned an invalid recording filename.");
        }
    }

    private static string ValidateLinuxPath(string? linuxPath, string allowedPrefix, string? expectedFilename)
    {
        if (string.IsNullOrWhiteSpace(allowedPrefix) || !allowedPrefix.StartsWith('/'))
        {
            throw new RecordingPathRejectedException("Invalid Linux allowed recording prefix configuration.");
        }

        string normalizedPrefix = allowedPrefix.EndsWith('/') ? allowedPrefix : allowedPrefix + "/";

        if (string.IsNullOrWhiteSpace(linuxPath) ||
            ContainsControlChars(linuxPath) ||
            linuxPath.Contains('\\') ||
            !linuxPath.StartsWith(normalizedPrefix, StringComparison.Ordinal) ||
            linuxPath.EndsWith('/'))
        {
            throw new RecordingPathRejectedException("Server returned an invalid Linux recording path.");
        }

        string relative = linuxPath[normalizedPrefix.Length..];
        string[] segments = relative.Split('/');
        if (segments.Length == 0)
        {
            throw new RecordingPathRejectedException("Server returned an invalid Linux recording path.");
        }

        foreach (string segment in segments)
        {
            if (string.IsNullOrEmpty(segment) ||
                segment is "." or ".." ||
                segment != segment.Trim())
            {
                throw new RecordingPathRejectedException("Server returned an invalid Linux recording path.");
            }
        }

        string leaf = segments[^1];
        if (!leaf.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
        {
            throw new RecordingPathRejectedException("Server returned an invalid Linux recording path.");
        }

        if (expectedFilename is not null && !string.Equals(leaf, expectedFilename, StringComparison.Ordinal))
        {
            throw new RecordingPathRejectedException("Server recording path does not match filename.");
        }

        return linuxPath;
    }

    private static string ValidateWindowsPath(
        string? winPath,
        IReadOnlyList<string> allowedPrefixes,
        string? expectedFilename)
    {
        if (allowedPrefixes.Count == 0 || allowedPrefixes.Any(static p => string.IsNullOrWhiteSpace(p) || !p.StartsWith(@"\\", StringComparison.Ordinal)))
        {
            throw new RecordingPathRejectedException("Invalid Windows allowed recording prefix configuration.");
        }

        if (string.IsNullOrWhiteSpace(winPath) ||
            ContainsControlChars(winPath) ||
            winPath.Contains('/') ||
            winPath.EndsWith('\\'))
        {
            throw new RecordingPathRejectedException("Server returned an invalid Windows recording path.");
        }

        string? matchedPrefix = allowedPrefixes
            .Select(prefix => MatchWindowsPrefix(winPath, prefix))
            .FirstOrDefault(static match => match is not null);

        if (matchedPrefix is null)
        {
            throw new RecordingPathRejectedException("Server returned an invalid Windows recording path.");
        }

        string relative = winPath[matchedPrefix.Length..];
        string[] segments = relative.Split('\\');
        if (segments.Length == 0)
        {
            throw new RecordingPathRejectedException("Server returned an invalid Windows recording path.");
        }

        foreach (string segment in segments)
        {
            if (!IsSafeWindowsSegment(segment))
            {
                throw new RecordingPathRejectedException("Server returned an invalid Windows recording path.");
            }
        }

        string leaf = segments[^1];
        if (!leaf.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
        {
            throw new RecordingPathRejectedException("Server returned an invalid Windows recording path.");
        }

        if (expectedFilename is not null && !string.Equals(leaf, expectedFilename, StringComparison.OrdinalIgnoreCase))
        {
            throw new RecordingPathRejectedException("Server recording path does not match filename.");
        }

        return winPath;
    }

    private static string? MatchWindowsPrefix(string winPath, string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix) || !prefix.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        string normalized = prefix.EndsWith('\\') ? prefix : prefix + "\\";
        return winPath.StartsWith(normalized, StringComparison.OrdinalIgnoreCase) ? normalized : null;
    }

    private static bool IsSafeWindowsSegment(string segment)
    {
        if (string.IsNullOrEmpty(segment) ||
            segment is "." or ".." ||
            segment != segment.Trim() ||
            segment.EndsWith('.') ||
            segment.IndexOfAny(WindowsInvalidSegmentChars) >= 0)
        {
            return false;
        }

        int dotIndex = segment.IndexOf('.');
        string stem = (dotIndex >= 0 ? segment[..dotIndex] : segment).TrimEnd(' ');
        return !WindowsReservedDeviceNames.Contains(stem);
    }

    private static bool ContainsControlChars(string value)
    {
        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }
}
