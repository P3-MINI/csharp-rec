using System.Runtime.InteropServices;
using p3_rec;
using Xunit;

namespace p3_rec.Tests;

public sealed class InfrastructureTests : IDisposable
{
    private readonly string _tempDir;

    public InfrastructureTests()
    {
        // Keep temp dir short so AF_UNIX socket paths stay well below the 107-byte sun_path limit on Windows CI.
        _tempDir = Path.Combine(Path.GetTempPath(), $"p3-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup issues.
        }
    }

    [Fact]
    public async Task FileRecordingStorage_MissingFile_ThrowsSanitizedExceptionWithoutLeakingPath()
    {
        string secretPath = Path.Combine(_tempDir, "top-secret-file-98765.ts");
        var storage = new FileRecordingStorage(missingFileRetries: 0);

        var ex = await Assert.ThrowsAsync<RecordingStorageException>(() => storage.OpenWriteAsync(secretPath));
        Assert.DoesNotContain("top-secret-file-98765", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_tempDir, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FileRecordingStorage_MissingFileRetrySucceedsWhenFileAppears()
    {
        string filePath = Path.Combine(_tempDir, "delayed.ts");
        var time = new ManualTimeProvider();
        var storage = new FileRecordingStorage(
            missingFileRetries: 2,
            missingFileRetryDelay: TimeSpan.FromMilliseconds(100),
            timeProvider: time);

        Task<Stream> openTask = storage.OpenWriteAsync(filePath);
        await time.WaitForActiveTimerAsync(TimeSpan.FromSeconds(2));

        // Create the file before the retry timer fires.
        File.WriteAllBytes(filePath, []);
        time.Advance(TimeSpan.FromMilliseconds(100));

        await using Stream stream = await openTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(stream.CanWrite);
    }

    [Fact]
    public async Task FileRecordingStorage_DirectoryPath_IsRejected()
    {
        var storage = new FileRecordingStorage(missingFileRetries: 0);
        await Assert.ThrowsAsync<RecordingStorageException>(() => storage.OpenWriteAsync(_tempDir));
    }

    [Fact]
    public async Task FileRecordingStorage_ValidPreCreatedFile_OpensForWriteAndAllowsConcurrentRead()
    {
        string filePath = Path.Combine(_tempDir, "recording.ts");
        File.WriteAllBytes(filePath, []);

        var storage = new FileRecordingStorage(missingFileRetries: 0);
        await using Stream writeStream = await storage.OpenWriteAsync(filePath);
        writeStream.Write([0x47, 0x11, 0x22]);
        writeStream.Flush();

        using var reader = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] readBack = new byte[3];
        int count = reader.Read(readBack, 0, readBack.Length);

        Assert.Equal(3, count);
        Assert.Equal([0x47, 0x11, 0x22], readBack);
    }

    [Fact]
    public async Task FileRecordingStorage_SymbolicLink_IsRejected()
    {
        string targetPath = Path.Combine(_tempDir, "real-target.ts");
        string linkPath = Path.Combine(_tempDir, "symlink.ts");
        File.WriteAllBytes(targetPath, []);

        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }
        catch (IOException)
        {
            return;
        }

        var storage = new FileRecordingStorage(missingFileRetries: 0);
        var ex = await Assert.ThrowsAsync<RecordingStorageException>(() => storage.OpenWriteAsync(linkPath));
        Assert.Contains("not a regular file", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FileRecordingStorage_SymlinkedShareMount_AcceptedWhenAnyAllowedPrefixMatches()
    {
        // Simulates the FQDN share alias (\\nonus.mini.pw.edu.pl\teachers\) being a symlink/junction mount.
        string realShare = Path.Combine(_tempDir, "real-share");
        string aliasShare = Path.Combine(_tempDir, "alias-share");
        Directory.CreateDirectory(Path.Combine(realShare, "p3"));
        File.WriteAllBytes(Path.Combine(realShare, "p3", "rec.ts"), []);

        try
        {
            Directory.CreateSymbolicLink(aliasShare, realShare);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return;
        }

        string filePath = Path.Combine(aliasShare, "p3", "rec.ts");

        var primaryOnly = new FileRecordingStorage(
            missingFileRetries: 0,
            allowedRootPrefixes: [Path.Combine(_tempDir, "other-share")]);
        await Assert.ThrowsAsync<RecordingStorageException>(() => primaryOnly.OpenWriteAsync(filePath));

        var withAlias = new FileRecordingStorage(
            missingFileRetries: 0,
            allowedRootPrefixes: [Path.Combine(_tempDir, "other-share"), aliasShare + Path.DirectorySeparatorChar]);
        await using Stream stream = await withAlias.OpenWriteAsync(filePath);
        Assert.True(stream.CanWrite);
    }

    [Fact]
    public async Task FileRecordingStorage_ExistingFootageIsKeptAndNewDataAppended()
    {
        string share = Path.Combine(_tempDir, "share");
        Directory.CreateDirectory(share);
        string file = Path.Combine(share, "rec.ts");
        await File.WriteAllBytesAsync(file, [1, 2, 3]);

        var storage = new FileRecordingStorage(missingFileRetries: 0, allowedRootPrefixes: [share]);
        await using (Stream stream = await storage.OpenWriteAsync(file))
        {
            await stream.WriteAsync(new byte[] { 4, 5 });
        }

        Assert.Equal([1, 2, 3, 4, 5], await File.ReadAllBytesAsync(file));
    }

    [Fact]
    public void DiagnosticsDescribe_NamesThrowingMethodButNeverTheSecretMessage()
    {
        Exception caught;
        try
        {
            ThrowWithSecret();
            return;
        }
        catch (Exception ex)
        {
            caught = new RecordingStorageException("wrapped", ex);
        }

        string described = FileRecorderDiagnostics.Describe(caught);

        Assert.Contains("IOException in", described, StringComparison.Ordinal);
        Assert.Contains(nameof(ThrowWithSecret), described, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-recording", described, StringComparison.Ordinal);
        Assert.DoesNotContain(".cs:line", described, StringComparison.Ordinal);
    }

    private static void ThrowWithSecret() =>
        throw new IOException("/home2/samba/p3/secret-recording.ts is not reachable");

    [Fact]
    public void RecorderOptions_AllowedPrefixesAreTheSingleSourceForBothPlatforms()
    {
        RecorderOptions options = RecorderOptions.Default;

        Assert.Equal([options.AllowedLinuxPrefix], options.GetAllowedPrefixes(OSPlatform.Linux));
        Assert.Equal(
            [options.AllowedWindowsPrefix, options.AdditionalAllowedWindowsPrefix!],
            options.GetAllowedPrefixes(OSPlatform.Windows));
        Assert.True(options.WriteThrough);
        Assert.True(options.ExitDrainTimeout > options.CopyDrainTimeout);
    }

    [Fact]
    public void RecorderOptions_DefaultRetryPolicy_HasNoTotalCapAndToleratesLongerOutages()
    {
        RecorderOptions.Default.Validate();
        Assert.Null(RecorderOptions.Default.MaxTotalRestarts);
        Assert.Equal(8, RecorderOptions.Default.MaxRestartAttempts);
        Assert.Equal(TimeSpan.FromSeconds(20), RecorderOptions.Default.StallTimeout);
        Assert.True(RecorderOptions.Default.RestartOnDisplayChange);

        (RecorderOptions.Default with { MaxRestartAttempts = 100 }).Validate();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            (RecorderOptions.Default with { StallTimeout = TimeSpan.FromSeconds(-1) }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            (RecorderOptions.Default with { StorageOpenTimeout = TimeSpan.Zero }).Validate());
    }

    [Fact]
    public async Task SingleInstance_SecondLaunchActivatesListeningPrimary()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string privateDir = Path.Combine(_tempDir, "ipc");
        SingleInstanceResult first = UnixSingleInstance.Acquire(privateDir);
        using SingleInstanceCoordinator? primary = first.Instance;
        Assert.Equal(SingleInstanceOutcome.Acquired, first.Outcome);

        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        primary!.ActivationRequested += () => activated.TrySetResult();
        primary.StartListening();

        SingleInstanceResult second = UnixSingleInstance.Acquire(privateDir);
        Assert.Equal(SingleInstanceOutcome.ActivatedExisting, second.Outcome);
        Assert.Null(second.Instance);

        await activated.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void SingleInstance_PrimaryThatNeverAnswers_IsReportedUnresponsive()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string privateDir = Path.Combine(_tempDir, "ipc-hung");
        using SingleInstanceCoordinator? primary = UnixSingleInstance.Acquire(privateDir).Instance;
        Assert.NotNull(primary); // holds the lock but never listens (hung)

        SingleInstanceResult second = UnixSingleInstance.Acquire(privateDir, takeOverWait: TimeSpan.FromMilliseconds(300));

        Assert.Equal(SingleInstanceOutcome.ExistingUnresponsive, second.Outcome);
        Assert.Null(second.Instance);
    }

    [Fact]
    public async Task SingleInstance_PrimaryExitingWithoutAnswering_IsTakenOver()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string privateDir = Path.Combine(_tempDir, "ipc-exiting");
        SingleInstanceCoordinator primary = UnixSingleInstance.Acquire(privateDir).Instance!;
        Task exit = Task.Run(async () =>
        {
            await Task.Delay(150);
            primary.Dispose();
        });

        SingleInstanceResult second = UnixSingleInstance.Acquire(privateDir, takeOverWait: TimeSpan.FromSeconds(3));
        await exit;
        using SingleInstanceCoordinator? taken = second.Instance;

        Assert.Equal(SingleInstanceOutcome.Acquired, second.Outcome);
        Assert.NotNull(taken);
    }

    [Theory]
    [InlineData(11, true)]   // EWOULDBLOCK: another process holds the lock
    [InlineData(28, false)]  // ENOSPC: disk full is an error, not "already running"
    [InlineData(116, false)] // ESTALE: stale NFS home
    public void SingleInstance_OnlyRealLockContentionCountsAsRunningInstance(int hresult, bool expected)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(expected, UnixSingleInstance.IsLockContention(new IOException("x", hresult)));
    }

    [Fact]
    public void SingleInstance_WindowsMutexAndNamedPipe_WorksOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string uniqueName = $"p3-rec-test-{Guid.NewGuid():N}";
        string stateDir = Path.Combine(_tempDir, "win-state");
        using SingleInstanceCoordinator? primary = WindowsSingleInstance.Acquire(uniqueName, stateDirectory: stateDir).Instance;
        Assert.NotNull(primary);

        using var activated = new ManualResetEventSlim(false);
        primary!.ActivationRequested += () => activated.Set();
        primary.StartListening();

        // Acquire from a distinct OS thread to exercise real Win32 mutex contention (Win32 mutexes are re-entrant per thread).
        SingleInstanceResult? second = null;
        Exception? threadError = null;
        var contender = new Thread(() =>
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    second = WindowsSingleInstance.Acquire(uniqueName, stateDirectory: stateDir);
                }
            }
            catch (Exception ex)
            {
                threadError = ex;
            }
        });
        contender.Start();
        Assert.True(contender.Join(TimeSpan.FromSeconds(10)));
        Assert.Null(threadError);
        Assert.NotNull(second);
        Assert.Equal(SingleInstanceOutcome.ActivatedExisting, second!.Outcome);

        // Also verify same-thread re-acquisition reports contention instead of recursing on the Win32 mutex.
        SingleInstanceResult sameThread = WindowsSingleInstance.Acquire(uniqueName, stateDirectory: stateDir);
        Assert.Equal(SingleInstanceOutcome.ActivatedExisting, sameThread.Outcome);

        Assert.True(activated.Wait(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void SingleInstance_WindowsPipeName_DiffersPerUserSessionAndRun()
    {
        string a = WindowsSingleInstance.BuildScopedPipeName("FairPlay", "alice", 1);
        string b = WindowsSingleInstance.BuildScopedPipeName("FairPlay", "bob", 1);
        string c = WindowsSingleInstance.BuildScopedPipeName("FairPlay", "alice", 2);

        Assert.NotEqual(a, b);
        Assert.NotEqual(a, c);
        Assert.EndsWith("-activate", a, StringComparison.Ordinal);
        // The random per-run nonce makes the real pipe name unguessable for other users.
        Assert.NotEqual(WindowsSingleInstance.WithNonce(a, "n1"), WindowsSingleInstance.WithNonce(a, "n2"));
    }

    [Fact]
    public void TempLogDirectory_IsPrivatePerUserFolder()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string? dir = UserPrivatePaths.ResolveTempLogDirectory(_tempDir, "student1");

        Assert.Equal(Path.Combine(_tempDir, "fairplay-student1"), dir);
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(dir!));
    }

    [Fact]
    public void TempLogDirectory_PlantedSymlink_FallsBackToFreshPrivateFolder()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string elsewhere = Path.Combine(_tempDir, "attacker-dir");
        Directory.CreateDirectory(elsewhere);
        string planted = Path.Combine(_tempDir, "fairplay-student1");
        Directory.CreateSymbolicLink(planted, elsewhere);

        string? dir = UserPrivatePaths.ResolveTempLogDirectory(_tempDir, "student1");

        Assert.NotNull(dir);
        Assert.NotEqual(planted, dir);
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(dir!));
        Directory.Delete(dir!);
    }

    [Fact]
    public void TempLogDirectory_StripsUnsafeCharactersFromUserName()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string? dir = UserPrivatePaths.ResolveTempLogDirectory(_tempDir, "../evil user");

        Assert.Equal(Path.Combine(_tempDir, "fairplay-..eviluser"), dir);
    }

    [Theory]
    [InlineData("/tmp")]
    [InlineData("//tmp/subdir")]
    [InlineData("/var/tmp")]
    [InlineData("/dev/shm")]
    public void UserPrivatePaths_IsSafeUnixBaseDirectory_RejectsSharedTempDirs(string unsafeXdg)
    {
        Assert.False(UserPrivatePaths.IsSafeUnixBaseDirectory(unsafeXdg));
        Assert.True(UserPrivatePaths.IsSafeUnixBaseDirectory("/run/user/1000"));
    }

    [Fact]
    public void FileRecorderDiagnostics_RotatesLogAndNeverLogsExceptionMessage()
    {
        string logPath = Path.Combine(_tempDir, "diag", "p3-rec.log");
        var time = new ManualTimeProvider();
        var diag = new FileRecorderDiagnostics(logPath, maxLogBytes: 120, timeProvider: time);

        diag.Error(
            "Storage failed",
            new IOException("Access denied to /home2/samba/p3/secret-filename-999.ts"));
        diag.Info("Second line triggering rotation after exceeding max bytes");
        diag.Info("Third line in fresh file");

        Assert.True(File.Exists(logPath));
        Assert.True(File.Exists(logPath + ".old"));

        string allLogs = File.ReadAllText(logPath) + File.ReadAllText(logPath + ".old");
        Assert.Contains("Storage failed (IOException)", allLogs, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-filename-999", allLogs, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RecorderPathValidator_AcceptsFqdnWindowsPrefix()
    {
        var paths = new SmsRecordingPaths(
            Windows: @"\\nonus.mini.pw.edu.pl\teachers\p3\exam.ts",
            Linux: null);

        string validated = RecorderPathValidator.Validate(
            paths,
            OSPlatform.Windows,
            RecorderOptions.Default,
            "exam.ts");

        Assert.Equal(@"\\nonus.mini.pw.edu.pl\teachers\p3\exam.ts", validated);
    }

    [Fact]
    public void RecorderOptions_Validate_RejectsInvalidConfiguration()
    {
        Assert.Throws<ArgumentException>(() =>
            (RecorderOptions.Default with { ApiBaseUrl = new Uri("http://insecure.local/") }).Validate());
        Assert.Throws<ArgumentException>(() =>
            (RecorderOptions.Default with { ApiBaseUrl = new Uri("https://sms.mini.pw.edu.pl/?foo=1") }).Validate());
        Assert.Throws<ArgumentException>(() =>
            (RecorderOptions.Default with { AllowedLinuxPrefix = "/no/trailing/slash" }).Validate());
        Assert.Throws<ArgumentException>(() =>
            (RecorderOptions.Default with { AllowedWindowsPrefix = @"C:\not\unc\" }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            (RecorderOptions.Default with { MaxRestartAttempts = -1 }).Validate());
        Assert.Throws<ArgumentException>(() =>
            (RecorderOptions.Default with
            {
                RestartDelay = TimeSpan.FromSeconds(10),
                MaxRestartDelay = TimeSpan.FromSeconds(5)
            }).Validate());
        Assert.Throws<ArgumentException>(() =>
            (RecorderOptions.Default with
            {
                MaxRestartAttempts = 5,
                MaxTotalRestarts = 2
            }).Validate());
    }

    [Fact]
    public void DesktopShortcutInstaller_EmbeddedResourcesArePresentInAssembly()
    {
        string? desktop = DesktopShortcutInstaller.ReadEmbeddedResourceText(DesktopShortcutInstaller.LinuxResourceName);

        Assert.NotNull(desktop);
        Assert.Contains("[Desktop Entry]", desktop, StringComparison.Ordinal);
        Assert.Contains("FairPlay Recorder", desktop, StringComparison.Ordinal);
        Assert.StartsWith(@"\\nonus\teachers\", DesktopShortcutInstaller.WindowsTargetExecutable, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("p3-rec.exe", DesktopShortcutInstaller.WindowsTargetExecutable, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DesktopShortcutInstaller_LinuxInstallsExecutableDesktopFileOnceWithoutOverwriting()
    {
        string fakeDesktop = Path.Combine(_tempDir, "linux-desktop");
        Directory.CreateDirectory(fakeDesktop);
        var installer = new DesktopShortcutInstaller(OSPlatform.Linux, fakeDesktop);

        bool firstRun = installer.EnsureInstalled();
        string targetPath = Path.Combine(fakeDesktop, "fairplay.desktop");

        Assert.True(firstRun);
        Assert.True(File.Exists(targetPath));
        string content = File.ReadAllText(targetPath);
        Assert.Contains("[Desktop Entry]", content, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\n", content, StringComparison.Ordinal);

        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode mode = File.GetUnixFileMode(targetPath);
            Assert.True(mode.HasFlag(UnixFileMode.UserExecute));
        }

        // Subsequent runs must NOT overwrite existing file.
        File.WriteAllText(targetPath, "# customized");
        bool secondRun = installer.EnsureInstalled();
        Assert.False(secondRun);
        Assert.Equal("# customized", File.ReadAllText(targetPath));
    }

    [Fact]
    public void DesktopShortcutInstaller_WindowsInstallsLnkOnceWithoutOverwriting()
    {
        string fakeDesktop = Path.Combine(_tempDir, "win-desktop");
        Directory.CreateDirectory(fakeDesktop);

        int calls = 0;
        string? capturedShortcutPath = null;
        string? capturedTargetPath = null;
        string? capturedDescription = null;

        var installer = new DesktopShortcutInstaller(
            OSPlatform.Windows,
            fakeDesktop,
            NullRecorderDiagnostics.Instance,
            markLinuxDesktopFileTrusted: null,
            createWindowsShortcut: (shortcutPath, targetPath, _, description) =>
            {
                calls++;
                capturedShortcutPath = shortcutPath;
                capturedTargetPath = targetPath;
                capturedDescription = description;
                File.WriteAllBytes(shortcutPath, [0x4C, 0x00, 0x00, 0x00]);
            });

        bool firstRun = installer.EnsureInstalled();
        string targetPath = Path.Combine(fakeDesktop, DesktopShortcutInstaller.WindowsShortcutFileName);

        Assert.True(firstRun);
        Assert.Equal(1, calls);
        Assert.Equal(targetPath, capturedShortcutPath);
        Assert.Equal(DesktopShortcutInstaller.WindowsTargetExecutable, capturedTargetPath);
        Assert.Equal(DesktopShortcutInstaller.WindowsShortcutDescription, capturedDescription);
        Assert.True(File.Exists(targetPath));

        bool secondRun = installer.EnsureInstalled();
        Assert.False(secondRun);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void DesktopShortcutInstaller_MissingDirectoryOrUnsupportedOsReturnsFalseSafely()
    {
        string missingDir = Path.Combine(_tempDir, "does-not-exist");
        Assert.False(new DesktopShortcutInstaller(OSPlatform.Linux, missingDir).EnsureInstalled());
        Assert.False(new DesktopShortcutInstaller(OSPlatform.OSX, _tempDir).EnsureInstalled());
    }

    [Fact]
    public void DesktopShortcutInstaller_ExistingSymlinkAtTargetIsNotOverwritten()
    {
        string fakeDesktop = Path.Combine(_tempDir, "sym-desktop");
        Directory.CreateDirectory(fakeDesktop);
        string victimFile = Path.Combine(_tempDir, "victim.txt");
        File.WriteAllText(victimFile, "do-not-touch");

        string linkPath = Path.Combine(fakeDesktop, "fairplay.desktop");
        try
        {
            File.CreateSymbolicLink(linkPath, victimFile);
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }
        catch (IOException)
        {
            return;
        }

        bool installed = new DesktopShortcutInstaller(OSPlatform.Linux, fakeDesktop).EnsureInstalled();
        Assert.False(installed);
        Assert.Equal("do-not-touch", File.ReadAllText(victimFile));
    }

    [Fact]
    public async Task SingleInstance_StopListeningDuringShutdown_LetsRelaunchTakeOverInsteadOfActivating()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string privateDir = Path.Combine(_tempDir, "ipc-stop");
        SingleInstanceCoordinator primary = UnixSingleInstance.Acquire(privateDir).Instance!;
        primary.StartListening();

        // Simulate App.DetachActivation() stopping the listener while teardown runs, then disposing the lock shortly after.
        primary.StopListening();
        Task delayedRelease = Task.Run(async () =>
        {
            await Task.Delay(150);
            primary.Dispose();
        });

        SingleInstanceResult relaunch = UnixSingleInstance.Acquire(privateDir, takeOverWait: TimeSpan.FromSeconds(3));
        await delayedRelease;
        using SingleInstanceCoordinator? taken = relaunch.Instance;

        Assert.Equal(SingleInstanceOutcome.Acquired, relaunch.Outcome);
        Assert.NotNull(taken);
    }

    [Fact]
    public async Task SingleInstance_PrimaryStartsListeningShortlyAfterSecondLaunch_ActivatesInsteadOfUnresponsive()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string privateDir = Path.Combine(_tempDir, "ipc-boot");
        using SingleInstanceCoordinator primary = UnixSingleInstance.Acquire(privateDir).Instance!;
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.ActivationRequested += () => activated.TrySetResult();

        // Primary finishes booting and binds its socket 150ms after the second instance starts waiting.
        Task delayedListen = Task.Run(async () =>
        {
            await Task.Delay(150);
            primary.StartListening();
        });

        SingleInstanceResult second = UnixSingleInstance.Acquire(privateDir, takeOverWait: TimeSpan.FromSeconds(3));
        await delayedListen;

        Assert.Equal(SingleInstanceOutcome.ActivatedExisting, second.Outcome);
        await activated.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void SingleInstance_UnixResolvePrivateDirectory_UsesFallbacksAndRejectsSharedTemp()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string resolved = UnixSingleInstance.ResolvePrivateDirectory(
            getEnv: _ => "/tmp/evil",
            dirExists: _ => true,
            getSpecialFolder: folder => folder == Environment.SpecialFolder.LocalApplicationData
                ? "/tmp"
                : "/home/student");

        Assert.Equal("/home/student/.local/share/p3-rec", resolved);
    }

    [Fact]
    public void SingleInstance_WindowsMutexNameAndNonceValidation_EnforcesIsolationAndHexFormat()
    {
        string alice = WindowsSingleInstance.BuildScopedMutexName("FairPlay", "alice");
        string bob = WindowsSingleInstance.BuildScopedMutexName("FairPlay", "bob");
        Assert.StartsWith(@"Local\FairPlay-", alice, StringComparison.Ordinal);
        Assert.NotEqual(alice, bob);

        Assert.True(WindowsSingleInstance.IsValidNonce("0123456789abcdef0123456789abcdef"));
        Assert.False(WindowsSingleInstance.IsValidNonce("too-short"));
        Assert.False(WindowsSingleInstance.IsValidNonce(@"..\evil-pipe-name-0123456789abcd"));
    }

    [Fact]
    public void EnsurePrivateDirectory_TrailingSlashOnSymlink_IsRejected()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string realDir = Path.Combine(_tempDir, "real-dir");
        Directory.CreateDirectory(realDir);
        string linkDir = Path.Combine(_tempDir, "link-dir");
        Directory.CreateSymbolicLink(linkDir, realDir);

        Assert.Throws<UnauthorizedAccessException>(() =>
            UserPrivatePaths.EnsurePrivateDirectory(linkDir + "/"));
    }

    [Fact]
    public void DesktopShortcutInstaller_LinuxCallsTrustCallbackAfterInstall()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string fakeDesktop = Path.Combine(_tempDir, "trust-desktop");
        Directory.CreateDirectory(fakeDesktop);
        string? trustedPath = null;
        int trustedBytes = 0;

        var installer = new DesktopShortcutInstaller(
            OSPlatform.Linux,
            fakeDesktop,
            NullRecorderDiagnostics.Instance,
            (path, bytes) =>
            {
                trustedPath = path;
                trustedBytes = bytes.Length;
            });

        Assert.True(installer.EnsureInstalled());
        Assert.Equal(Path.Combine(fakeDesktop, "fairplay.desktop"), trustedPath);
        Assert.True(trustedBytes > 0);
    }

    [Fact]
    public void SingleInstance_AcquireWithTakeOver_DeterministicRetrySucceedsOnLateSignalOrUnresponsive()
    {
        var time = new ManualTimeProvider();
        int signalAttempts = 0;

        SingleInstanceResult lateActivated = SingleInstanceCoordinator.AcquireWithTakeOver(
            tryAcquire: _ => null,
            trySignal: () => ++signalAttempts >= 3,
            waitBudget: TimeSpan.FromSeconds(1),
            diagnostics: NullRecorderDiagnostics.Instance,
            timeProvider: time,
            sleep: d => time.Advance(d));

        Assert.Equal(SingleInstanceOutcome.ActivatedExisting, lateActivated.Outcome);
        Assert.Equal(3, signalAttempts);

        SingleInstanceResult unresponsive = SingleInstanceCoordinator.AcquireWithTakeOver(
            tryAcquire: _ => null,
            trySignal: () => false,
            waitBudget: TimeSpan.FromSeconds(1),
            diagnostics: NullRecorderDiagnostics.Instance,
            timeProvider: time,
            sleep: d => time.Advance(d));

        Assert.Equal(SingleInstanceOutcome.ExistingUnresponsive, unresponsive.Outcome);
    }

    [Fact]
    public void Win32_ReadRawMachinePath_ReturnsNonEmptyOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string? rawPath = Win32.ReadRawMachinePath();
        Assert.False(string.IsNullOrWhiteSpace(rawPath));
    }

    [Fact]
    public async Task FileRecordingStorage_LinuxRejectsCharacterDeviceAndReaderlessFifoWithoutBlocking()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var storage = new FileRecordingStorage(missingFileRetries: 0);

        // Seekable character device (/dev/null) must be rejected by statx S_IFREG check.
        var devEx = await Assert.ThrowsAsync<RecordingStorageException>(() => storage.OpenWriteAsync("/dev/null"));
        Assert.Contains("not a regular file", devEx.Message, StringComparison.OrdinalIgnoreCase);

        // Readerless FIFO must fail fast via O_NONBLOCK (ENXIO -> RecordingStorageException), never hanging.
        string fifoPath = Path.Combine(_tempDir, "test.fifo");
        using (var proc = System.Diagnostics.Process.Start("mkfifo", fifoPath))
        {
            proc?.WaitForExit(2000);
        }

        if (File.Exists(fifoPath))
        {
            var fifoEx = await Assert.ThrowsAsync<RecordingStorageException>(() =>
                storage.OpenWriteAsync(fifoPath).WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Contains("not a regular file", fifoEx.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task FileRecordingStorage_LinuxRejectsIntermediateDirectorySymlinkBeneathShareRoot()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string shareRoot = Path.Combine(_tempDir, "share-root");
        string outsideDir = Path.Combine(_tempDir, "outside");
        Directory.CreateDirectory(shareRoot);
        Directory.CreateDirectory(outsideDir);
        File.WriteAllBytes(Path.Combine(outsideDir, "rec.ts"), []);

        string symlinkSubdir = Path.Combine(shareRoot, "course-link");
        Directory.CreateSymbolicLink(symlinkSubdir, outsideDir);

        var storage = new FileRecordingStorage(
            missingFileRetries: 0,
            allowedRootPrefixes: [shareRoot + Path.DirectorySeparatorChar]);

        await Assert.ThrowsAsync<RecordingStorageException>(() =>
            storage.OpenWriteAsync(Path.Combine(symlinkSubdir, "rec.ts")));

        // Root prefix "/" must also preserve the openat(..., O_NOFOLLOW) walk rather than trimming to "".
        var rootPrefixStorage = new FileRecordingStorage(
            missingFileRetries: 0,
            allowedRootPrefixes: ["/"]);
        await Assert.ThrowsAsync<RecordingStorageException>(() =>
            rootPrefixStorage.OpenWriteAsync(Path.Combine(symlinkSubdir, "rec.ts")));
    }

    [Fact]
    public async Task FileRecordingStorage_LinuxOpensWritableFileInsideExecuteOnlyDirectory()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string shareRoot = Path.Combine(_tempDir, "exec-only-share");
        string dropboxDir = Path.Combine(shareRoot, "recordings");
        Directory.CreateDirectory(dropboxDir);
        string filePath = Path.Combine(dropboxDir, "exam-001.ts");
        await File.WriteAllBytesAsync(filePath, [0x47]);

        File.SetUnixFileMode(
            filePath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite);

        // Execute-only (0111) directory: cannot be listed/opened with O_RDONLY, only traversed with O_PATH.
        File.SetUnixFileMode(
            dropboxDir,
            UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        try
        {
            var storage = new FileRecordingStorage(
                missingFileRetries: 0,
                allowedRootPrefixes: [shareRoot + Path.DirectorySeparatorChar],
                writeThrough: false);

            await using (Stream stream = await storage.OpenWriteAsync(filePath))
            {
                await stream.WriteAsync(new byte[] { 0x11, 0x22 });
            }

            Assert.Equal([0x47, 0x11, 0x22], await File.ReadAllBytesAsync(filePath));
        }
        finally
        {
            File.SetUnixFileMode(
                dropboxDir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
