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
    public async Task SingleInstance_WindowsMutexAndNamedPipe_WorksOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string uniqueName = $"p3-rec-test-{Guid.NewGuid():N}";
        string stateDir = Path.Combine(_tempDir, "win-state");
        using SingleInstanceCoordinator? primary = WindowsSingleInstance.Acquire(uniqueName, stateDirectory: stateDir).Instance;
        Assert.NotNull(primary);

        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        primary!.ActivationRequested += () => activated.TrySetResult();
        primary.StartListening();

        SingleInstanceResult second = WindowsSingleInstance.Acquire(uniqueName, stateDirectory: stateDir);
        Assert.Equal(SingleInstanceOutcome.ActivatedExisting, second.Outcome);

        await activated.Task.WaitAsync(TimeSpan.FromSeconds(3));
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
        string? bat = DesktopShortcutInstaller.ReadEmbeddedResourceText(DesktopShortcutInstaller.WindowsResourceName);
        string? desktop = DesktopShortcutInstaller.ReadEmbeddedResourceText(DesktopShortcutInstaller.LinuxResourceName);

        Assert.NotNull(bat);
        Assert.Contains("nonus.mini.pw.edu.pl", bat, StringComparison.Ordinal);
        Assert.Contains("p3-rec.exe", bat, StringComparison.Ordinal);

        Assert.NotNull(desktop);
        Assert.Contains("[Desktop Entry]", desktop, StringComparison.Ordinal);
        Assert.Contains("FairPlay Recorder", desktop, StringComparison.Ordinal);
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
    public void DesktopShortcutInstaller_WindowsInstallsCrlfBatchFileOnceWithoutOverwriting()
    {
        string fakeDesktop = Path.Combine(_tempDir, "win-desktop");
        Directory.CreateDirectory(fakeDesktop);
        var installer = new DesktopShortcutInstaller(OSPlatform.Windows, fakeDesktop);

        bool firstRun = installer.EnsureInstalled();
        string targetPath = Path.Combine(fakeDesktop, "fairplay.bat");

        Assert.True(firstRun);
        Assert.True(File.Exists(targetPath));
        string content = File.ReadAllText(targetPath);
        Assert.Contains("\r\n", content, StringComparison.Ordinal);
        Assert.Contains("p3-rec.exe", content, StringComparison.Ordinal);

        bool secondRun = installer.EnsureInstalled();
        Assert.False(secondRun);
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
}
