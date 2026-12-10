namespace p3_rec;

internal static class RecorderCompositionRoot
{
    public static RecorderService CreateProduction(
        ISmsApiClient apiClient,
        IHostEnvironment environment,
        RecorderOptions? options = null,
        IRecorderDiagnostics? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(apiClient);
        ArgumentNullException.ThrowIfNull(environment);

        options ??= RecorderOptions.Default;
        options.Validate();

        IRecorderDiagnostics diag = diagnostics ?? FileRecorderDiagnostics.CreateDefault();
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
            diag);
    }
}
