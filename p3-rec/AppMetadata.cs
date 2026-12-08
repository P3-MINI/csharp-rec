using System.Reflection;

namespace p3_rec;

internal static class AppMetadata
{
    public static string Version { get; } = ResolveVersion();

    private static string ResolveVersion()
    {
        var infoAttr = typeof(AppMetadata).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (!string.IsNullOrWhiteSpace(infoAttr?.InformationalVersion))
        {
            int plusIdx = infoAttr.InformationalVersion.IndexOf('+');
            return plusIdx >= 0 ? infoAttr.InformationalVersion[..plusIdx] : infoAttr.InformationalVersion;
        }

        return typeof(AppMetadata).Assembly.GetName().Version?.ToString(3) ?? "2.0.0";
    }
}
