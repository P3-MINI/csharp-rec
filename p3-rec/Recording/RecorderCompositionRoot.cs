namespace p3_rec;

internal static class RecorderCompositionRoot
{
    public static RecorderService CreateProduction(
        RecorderOptions? options = null,
        IRecorderDiagnostics? diagnostics = null)
    {
        options ??= RecorderOptions.Default;
        options.Validate();

        IRecorderDiagnostics diag = diagnostics ?? FileRecorderDiagnostics.CreateDefault();
        var apiClient = HttpSmsApiClient.Create(options);
        var environment = new SystemHostEnvironment();
        // Same prefixes the path validator accepts, so a validated path never trips the symlink walk at the share root.
        var storage = new FileRecordingStorage(
            options.CopyBufferSize,
            allowedRootPrefixes: options.GetAllowedPrefixes(environment.Platform),
            writeThrough: options.WriteThrough);
        var ffmpegRunner = new FFmpegProcessRunner(options.MaxBufferedErrorLines, options.FFmpegExecutablePath);

        return new RecorderService(
            apiClient,
            storage,
            ffmpegRunner,
            environment,
            options,
            TimeProvider.System,
            diag,
            ownsApiClient: true);
    }
}
