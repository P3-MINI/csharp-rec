using System.Runtime.InteropServices;
using p3_rec;
using Xunit;

namespace p3_rec.Tests;

public sealed class FFmpegAndUiHelperTests
{
    [Fact]
    public void BuildArguments_LinuxUsesDisplayEnvAndProperlyPairedArgs()
    {
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        env.EnvironmentVariables["DISPLAY"] = ":1.0";

        string[] args = FFmpegProcessRunner.BuildArguments(env);

        AssertArgPair(args, "-f", "x11grab");
        AssertArgPair(args, "-i", ":1.0");
        AssertArgPair(args, "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2");
        AssertArgPair(args, "-f", "mpegts");
        Assert.Equal("pipe:1", args[^1]);
    }

    [Fact]
    public void BuildArguments_LinuxFallsBackToDefaultDisplay()
    {
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        string[] args = FFmpegProcessRunner.BuildArguments(env);
        AssertArgPair(args, "-i", ":0.0");
    }

    [Theory]
    [InlineData("wayland", null)]
    [InlineData("Wayland", null)]
    [InlineData("x11", "wayland-0")]
    public void ValidateEnvironment_LinuxWaylandSession_ReturnsClearError(string? sessionType, string? waylandDisplay)
    {
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        env.EnvironmentVariables["XDG_SESSION_TYPE"] = sessionType;
        env.EnvironmentVariables["WAYLAND_DISPLAY"] = waylandDisplay;

        var runner = new FFmpegProcessRunner();
        string? err = runner.ValidateEnvironment(env);

        Assert.NotNull(err);
        Assert.Contains("Wayland", err, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("X11", err, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("remote:0")]
    [InlineData(":0.0+1920,1080")]
    [InlineData("-f")]
    [InlineData(":9999")]
    public void ValidateDisplay_RejectsUnsafeDisplayValues(string badDisplay)
    {
        Assert.Throws<InvalidOperationException>(() => FFmpegProcessRunner.ValidateDisplay(badDisplay));
    }

    [Fact]
    public void BuildArguments_WindowsUsesGdigrabAndEvenDimensionPad()
    {
        var env = new FakeHostEnvironment { Platform = OSPlatform.Windows };
        string[] args = FFmpegProcessRunner.BuildArguments(env);

        AssertArgPair(args, "-f", "gdigrab");
        AssertArgPair(args, "-i", "desktop");
        AssertArgPair(args, "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2");
        Assert.Equal("pipe:1", args[^1]);
    }

    [Fact]
    public void BuildArguments_UnsupportedOs_Throws()
    {
        var env = new FakeHostEnvironment { Platform = OSPlatform.OSX };
        Assert.Throws<PlatformNotSupportedException>(() => FFmpegProcessRunner.BuildArguments(env));
    }

    [Fact]
    public void ResolveExecutablePath_LinuxPrefersTrustedSystemPathBeforeBundled()
    {
        string system = FFmpegExecutableResolver.Resolve(
            OSPlatform.Linux,
            configuredPath: null,
            fileExists: p => p is "/usr/bin/ffmpeg" or "/app/ffmpeg",
            baseDirectory: "/app");
        Assert.Equal("/usr/bin/ffmpeg", system);

        string bundled = FFmpegExecutableResolver.Resolve(
            OSPlatform.Linux,
            configuredPath: null,
            fileExists: p => p == "/app/ffmpeg",
            baseDirectory: "/app");
        Assert.Equal("/app/ffmpeg", bundled);

        Assert.Throws<FFmpegNotFoundException>(() => FFmpegExecutableResolver.Resolve(
            OSPlatform.Linux,
            configuredPath: null,
            fileExists: _ => false,
            baseDirectory: "/app"));
    }

    [Fact]
    public void ResolveExecutablePath_WindowsHandlesQuotedMachinePathAndRejectsUntrustedPaths()
    {
        // Only admin-protected OS roots (Program Files / Program Files (x86) / System32) are allowed in Machine PATH.
        const string machineExpected = @"C:\Program Files\Tools\ffmpeg\bin\ffmpeg.exe";
        string resolved = FFmpegExecutableResolver.Resolve(
            OSPlatform.Windows,
            configuredPath: null,
            fileExists: p =>
                string.Equals(p, @"C:\ffmpeg\bin\ffmpeg.exe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, @"\\evil\share\ffmpeg.exe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, @"X:\system32\ffmpeg.exe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, @"C:\lab\system32\ffmpeg.exe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, machineExpected, StringComparison.OrdinalIgnoreCase),
            baseDirectory: @"C:\App",
            machinePathEnv: @".;relative\dir;\\evil\share;X:\system32;C:\lab\system32;""%ProgramFiles%\Tools\ffmpeg\bin""");

        Assert.Equal(machineExpected, resolved);
    }

    [Fact]
    public void ResolveExecutablePath_WindowsPrefersProgramFilesBeforeBundledAndEnforcesAllowlist()
    {
        string preferred = FFmpegExecutableResolver.Resolve(
            OSPlatform.Windows,
            configuredPath: null,
            fileExists: p =>
                string.Equals(p, @"C:\Program Files\ffmpeg\bin\ffmpeg.exe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, @"\\nonus\teachers\p3-rec\ffmpeg.exe", StringComparison.OrdinalIgnoreCase),
            baseDirectory: @"\\nonus\teachers\p3-rec");
        Assert.Equal(@"C:\Program Files\ffmpeg\bin\ffmpeg.exe", preferred);

        // Strict allowlist blocks subst drives, arbitrary C:\ dirs, env-var tricks, traversal, and user-writable dirs.
        Assert.False(FFmpegExecutableResolver.IsSafeWindowsMachinePathEntry(@"%SystemRoot%\System32"));
        Assert.False(FFmpegExecutableResolver.IsSafeWindowsMachinePathEntry(@"C:\Program Files\..\Users\evil"));
        Assert.False(FFmpegExecutableResolver.IsSafeWindowsMachinePathEntry(@"C:\Users\student\bin"));
        Assert.False(FFmpegExecutableResolver.IsSafeWindowsMachinePathEntry(@"C:\ProgramData\chocolatey\bin"));
        Assert.False(FFmpegExecutableResolver.IsSafeWindowsMachinePathEntry(@"C:\ffmpeg\bin"));
        Assert.False(FFmpegExecutableResolver.IsSafeWindowsMachinePathEntry(@"X:\system32"));
        Assert.False(FFmpegExecutableResolver.IsSafeWindowsMachinePathEntry(@"C:\Tools\ffmpeg\bin"));
        Assert.True(FFmpegExecutableResolver.IsSafeWindowsMachinePathEntry(@"C:\Program Files\ffmpeg\bin"));
        Assert.True(FFmpegExecutableResolver.IsSafeWindowsMachinePathEntry(@"C:\Windows\System32"));
    }

    [Fact]
    public void ResolveExecutablePath_WindowsNamedRoots_SupportsNonCDriveAndPartialRoots()
    {
        var nonCRoots = new TrustedWindowsRoots(
            ProgramFiles: @"D:\Program Files\",
            ProgramFilesX86: @"D:\Program Files (x86)\",
            System32: @"D:\Windows\System32\",
            WindowsDir: @"D:\Windows");

        string nonC = FFmpegExecutableResolver.Resolve(
            OSPlatform.Windows,
            configuredPath: null,
            fileExists: p => string.Equals(p, @"D:\Program Files\ffmpeg\bin\ffmpeg.exe", StringComparison.OrdinalIgnoreCase),
            baseDirectory: @"D:\App",
            trustedWindowsRoots: nonCRoots);
        Assert.Equal(@"D:\Program Files\ffmpeg\bin\ffmpeg.exe", nonC);

        // Partial roots (ProgramFiles null, only System32 allowed) must not alias %ProgramFiles% to System32.
        var system32Only = new TrustedWindowsRoots(
            ProgramFiles: null,
            ProgramFilesX86: null,
            System32: @"C:\Windows\System32\",
            WindowsDir: @"C:\Windows");
        Assert.Throws<FFmpegNotFoundException>(() => FFmpegExecutableResolver.Resolve(
            OSPlatform.Windows,
            configuredPath: null,
            fileExists: p => string.Equals(p, @"C:\Windows\System32\Tools\ffmpeg.exe", StringComparison.OrdinalIgnoreCase),
            baseDirectory: @"C:\App",
            machinePathEnv: @"%ProgramFiles%\Tools",
            trustedWindowsRoots: system32Only));
    }

    [Fact]
    public void FormatRecentErrors_ReturnsLastFiveLinesAndTruncatesLongLines()
    {
        string longLine = new('x', 700);
        string truncated = SystemFFmpegProcess.TruncateErrorLine(longLine);
        Assert.Equal(515, truncated.Length);
        Assert.EndsWith("...", truncated, StringComparison.Ordinal);

        string? combined = SystemFFmpegProcess.FormatRecentErrors(["l1", "l2", "l3", "l4", "l5", "l6", "l7"]);
        Assert.NotNull(combined);
        Assert.DoesNotContain("l1", combined, StringComparison.Ordinal);
        Assert.DoesNotContain("l2", combined, StringComparison.Ordinal);
        Assert.Contains("l3", combined, StringComparison.Ordinal);
        Assert.Contains("l7", combined, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("LAB01.mini.pw.edu.pl", "FALLBACK", "lab01")]
    [InlineData("  PC-07  ", "FALLBACK", "pc-07")]
    [InlineData(null, "WINBOX.DOMAIN", "winbox")]
    public void NormalizeShortHostName_ExtractsLowercaseShortName(string? dns, string? machine, string expected)
    {
        Assert.Equal(expected, SystemHostEnvironment.NormalizeShortHostName(dns, machine));
    }

    [Theory]
    [InlineData(0, 0, 0, "00:00:00")]
    [InlineData(1, 5, 9, "01:05:09")]
    [InlineData(26, 3, 4, "26:03:04")]
    public void FormatElapsed_HandlesOver24HoursAndInvariantFormat(int hours, int mins, int secs, string expected)
    {
        var ts = new TimeSpan(hours, mins, secs);
        Assert.Equal(expected, MainWindowViewModel.FormatElapsed(ts));
    }

    [Fact]
    public void FormatElapsed_NegativeDurationClampsToZero()
    {
        Assert.Equal("00:00:00", MainWindowViewModel.FormatElapsed(TimeSpan.FromSeconds(-5)));
    }

    [Fact]
    public void ParseArgs_RejectsUnknownFlagsAndHandlesHelpVersion()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        CliParseResult help = Program.ParseArgs(["--help"], stdout, stderr);
        Assert.Equal(0, help.ExitCode);
        Assert.Contains("Usage:", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("--no-border", stdout.ToString(), StringComparison.Ordinal);

        stdout.GetStringBuilder().Clear();
        CliParseResult version = Program.ParseArgs(["--version"], stdout, stderr);
        Assert.Equal(0, version.ExitCode);
        Assert.Contains("FairPlay Recorder", stdout.ToString(), StringComparison.Ordinal);

        CliParseResult noBorder = Program.ParseArgs(["--no-border"], stdout, stderr);
        Assert.Null(noBorder.ExitCode);
        Assert.True(noBorder.NoBorder);

        CliParseResult defaultArgs = Program.ParseArgs([], stdout, stderr);
        Assert.Null(defaultArgs.ExitCode);
        Assert.False(defaultArgs.NoBorder);

        CliParseResult unknown = Program.ParseArgs(["--mok"], stdout, stderr);
        Assert.Equal(1, unknown.ExitCode);
        Assert.Contains("Unknown option: --mok", stderr.ToString(), StringComparison.Ordinal);
    }

#if DEBUG
    [Fact]
    public void ParseArgs_DebugMockFlagsAreRecognized()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        CliParseResult parsed = Program.ParseArgs(["--mock", "--mock-delay", "--mock-restart"], stdout, stderr);
        Assert.Null(parsed.ExitCode);
        Assert.True(parsed.UseMock);
        Assert.True(parsed.MockRestart);
        Assert.Equal(TimeSpan.FromSeconds(2), parsed.MockDelay);
    }
#else
    [Fact]
    public void ParseArgs_ReleaseBuildRejectsMockFlags()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        CliParseResult parsed = Program.ParseArgs(["--mock"], stdout, stderr);
        Assert.Equal(1, parsed.ExitCode);
        Assert.False(parsed.UseMock);
        Assert.Contains("Unknown option: --mock", stderr.ToString(), StringComparison.Ordinal);
    }
#endif

    private static void AssertArgPair(string[] args, string flag, string expectedValue)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == flag && args[i + 1] == expectedValue)
            {
                return;
            }
        }

        Assert.Fail($"Expected argument pair '{flag} {expectedValue}' was not found.");
    }
}
