using System.Net;
using System.Runtime.InteropServices;

namespace p3_rec;

public sealed class SystemHostEnvironment : IHostEnvironment
{
    public string Username { get; } = Environment.UserName;
    public string Hostname { get; } = GetShortHostName();
    public OSPlatform Platform { get; } = DetectPlatform();

    public string? GetEnvironmentVariable(string name) => Environment.GetEnvironmentVariable(name);

    internal static string GetShortHostName()
    {
        string? dnsName = null;
        try
        {
            dnsName = Dns.GetHostName();
        }
        catch
        {
            // Fall back to MachineName.
        }

        return NormalizeShortHostName(dnsName, Environment.MachineName);
    }

    internal static string NormalizeShortHostName(string? dnsHostName, string? machineName)
    {
        string raw = !string.IsNullOrWhiteSpace(dnsHostName)
            ? dnsHostName
            : machineName ?? "unknown";

        int dotIndex = raw.IndexOf('.');
        string shortName = dotIndex >= 0 ? raw[..dotIndex] : raw;
        return shortName.Trim().ToLowerInvariant();
    }

    private static OSPlatform DetectPlatform()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return OSPlatform.Linux;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return OSPlatform.Windows;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return OSPlatform.OSX;
        }

        return OSPlatform.Create(RuntimeInformation.OSDescription);
    }
}
