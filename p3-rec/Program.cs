using Avalonia;

namespace p3_rec;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (OperatingSystem.IsWindows())
        {
            // Harden process-wide DLL search order before any Win32/Avalonia native DLL loads.
            TryHardenWindowsDllSearch();

            if (args.Length > 0)
            {
                // WinExe detaches from cmd/PowerShell; re-attach so --help/--version/usage print visibly.
                TryAttachParentConsole();
            }
        }

        CliParseResult parsed = ParseArgs(args);
        if (parsed.ExitCode is int exitCode)
        {
            return exitCode;
        }

        // Logs go to a per-user folder in the temp directory; mock runs write their own file.
        IRecorderDiagnostics diagnostics = FileRecorderDiagnostics.CreateDefault(mock: parsed.UseMock);
        var environment = new SystemHostEnvironment();
        LogUnhandledExceptions(diagnostics);
        diagnostics.Info(
            $"FairPlay {AppMetadata.Version} launched on {environment.Platform} " +
            $"(pid {Environment.ProcessId}{(parsed.UseMock ? ", mock" : string.Empty)}).");

        SingleInstanceCoordinator? singleInstance = null;
        if (!parsed.UseMock)
        {
            SingleInstanceResult instance;
            try
            {
                instance = OperatingSystem.IsWindows()
                    ? WindowsSingleInstance.Acquire(baseName: null, diagnostics)
                    : UnixSingleInstance.Acquire(UnixSingleInstance.ResolvePrivateDirectory(), diagnostics);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                diagnostics.Error("Single-instance initialization failed.", ex);
                return FailStartup(
                    "FairPlay cannot start",
                    "FairPlay Recorder cannot access its local lock directory (disk full or permissions?). " +
                    "Recording has NOT started. Please contact your TA.",
                    args);
            }

            switch (instance.Outcome)
            {
                case SingleInstanceOutcome.ActivatedExisting:
                    // The running instance shows its window.
                    return 0;

                case SingleInstanceOutcome.ExistingUnresponsive:
                    return FailStartup(
                        "FairPlay is not responding",
                        "Another FairPlay Recorder is already running but does not respond. " +
                        "Check the FairPlay window or tray icon; if it is frozen, please contact your TA.",
                        args);
            }

            singleInstance = instance.Instance;
            DesktopShortcutInstaller.CreateDefault(environment, diagnostics).EnsureInstalled();
        }

        // Share one HttpSmsApiClient for the lifetime of the app so Retry reuses sockets and disposes cleanly at exit.
        using HttpSmsApiClient? sharedApiClient = parsed.UseMock ? null : HttpSmsApiClient.Create();
        using (singleInstance)
        {
            Func<IRecorderService> factory = CreateRecorderFactory(parsed, environment, sharedApiClient, diagnostics);

            AppBuilder.Configure(() => new App(
                    factory,
                    environment,
                    singleInstance,
                    parsed.UseMock,
                    diagnostics,
                    borderEnabled: !parsed.NoBorder))
                .UsePlatformDetect()
                .WithInterFont()
                .LogToTrace()
                .StartWithClassicDesktopLifetime(args);
        }

        diagnostics.Info("FairPlay exited.");
        return 0;
    }

    private static int FailStartup(string title, string message, string[] args)
    {
        if (OperatingSystem.IsWindows())
        {
            TryAttachParentConsole();
        }

        Console.Error.WriteLine(message);
        StartupErrorApp.Show(title, message, args);
        return 2;
    }

    private static void LogUnhandledExceptions(IRecorderDiagnostics diagnostics)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            diagnostics.Error("Unhandled exception; FairPlay is terminating.", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            diagnostics.Error("Unobserved background task exception.", e.Exception);
            e.SetObserved();
        };
    }

    // Kept for Avalonia XAML previewer compatibility.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    internal static CliParseResult ParseArgs(string[] args, TextWriter? stdout = null, TextWriter? stderr = null)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;

        bool useMock = false;
        bool mockError = false;
        bool mockRestart = false;
        bool noBorder = false;
        TimeSpan mockDelay = TimeSpan.FromMilliseconds(400);

        foreach (string arg in args)
        {
            if (arg is "--help" or "-h")
            {
                WriteHelp(stdout);
                return new CliParseResult(ExitCode: 0, UseMock: false, MockError: false, MockRestart: false, MockDelay: mockDelay, NoBorder: false);
            }

            if (arg is "--version" or "-v")
            {
                stdout.WriteLine($"FairPlay Recorder (p3-rec) v{AppMetadata.Version}");
                return new CliParseResult(ExitCode: 0, UseMock: false, MockError: false, MockRestart: false, MockDelay: mockDelay, NoBorder: false);
            }

            if (string.Equals(arg, "--no-border", StringComparison.OrdinalIgnoreCase))
            {
                noBorder = true;
                continue;
            }

#if DEBUG
            if (string.Equals(arg, "--mock", StringComparison.OrdinalIgnoreCase))
            {
                useMock = true;
                continue;
            }

            if (string.Equals(arg, "--mock-error", StringComparison.OrdinalIgnoreCase))
            {
                useMock = true;
                mockError = true;
                continue;
            }

            if (string.Equals(arg, "--mock-restart", StringComparison.OrdinalIgnoreCase))
            {
                useMock = true;
                mockRestart = true;
                continue;
            }

            if (string.Equals(arg, "--mock-delay", StringComparison.OrdinalIgnoreCase))
            {
                useMock = true;
                mockDelay = TimeSpan.FromSeconds(2);
                continue;
            }
#endif

            stderr.WriteLine($"Unknown option: {arg}");
            WriteHelp(stderr);
            return new CliParseResult(ExitCode: 1, UseMock: false, MockError: false, MockRestart: false, MockDelay: mockDelay, NoBorder: false);
        }

        return new CliParseResult(ExitCode: null, useMock, mockError, mockRestart, mockDelay, noBorder);
    }

    private static Func<IRecorderService> CreateRecorderFactory(
        CliParseResult parsed,
        IHostEnvironment environment,
        HttpSmsApiClient? sharedApiClient,
        IRecorderDiagnostics diagnostics)
    {
#if DEBUG
        if (parsed.UseMock)
        {
            var scenario = new MockScenarioOptions(parsed.MockDelay, parsed.MockError, parsed.MockRestart);
            return () => MockRecorderFactory.Create(environment: environment, scenario: scenario, diagnostics: diagnostics);
        }
#endif
        return () => RecorderCompositionRoot.CreateProduction(sharedApiClient!, environment, diagnostics: diagnostics);
    }

    private static void WriteHelp(TextWriter writer)
    {
        writer.WriteLine($"FairPlay Recorder (p3-rec) v{AppMetadata.Version}");
        writer.WriteLine("Usage: p3-rec [options]");
        writer.WriteLine("  -h, --help      Show this help message and exit");
        writer.WriteLine("  -v, --version   Show version and exit");
        writer.WriteLine("  --no-border     Disable the yellow screen border while recording");
#if DEBUG
        writer.WriteLine("  --mock          [DEBUG] Run offline with mocked SMS API, storage, and ffmpeg");
        writer.WriteLine("  --mock-error    [DEBUG] Simulate an SMS API error in mock mode");
        writer.WriteLine("  --mock-restart  [DEBUG] Simulate an abrupt ffmpeg crash and recovery in mock mode");
        writer.WriteLine("  --mock-delay    [DEBUG] Simulate slow initialization (2s) in mock mode");
#endif
    }

    private static void TryHardenWindowsDllSearch()
    {
        try
        {
            Win32.SetDefaultDllDirectories(Win32.LoadLibrarySearchDefaultDirs);
        }
        catch
        {
            // Best effort on older Windows builds.
        }
    }

    private static void TryAttachParentConsole()
    {
        try
        {
            Win32.AttachConsole(Win32.AttachParentProcess);
        }
        catch
        {
            // Ignore when launched without a parent console (GUI double-click).
        }
    }
}

internal sealed record CliParseResult(
    int? ExitCode,
    bool UseMock,
    bool MockError,
    bool MockRestart,
    TimeSpan MockDelay,
    bool NoBorder = false);
