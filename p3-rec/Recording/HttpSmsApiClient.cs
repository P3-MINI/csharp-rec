using System.Net.Http.Headers;
using System.Text.Json;

namespace p3_rec;

public sealed class HttpSmsApiClient : ISmsApiClient, IDisposable
{
    private static readonly ReadOnlyMemory<byte> Utf8Bom = new byte[] { 0xEF, 0xBB, 0xBF };

    private readonly HttpClient _httpClient;
    private readonly Uri _baseUrl;
    private readonly TimeSpan _timeout;
    private readonly int _maxResponseBodyBytes;
    private readonly TimeProvider _timeProvider;
    private readonly bool _disposeHttpClient;

    public HttpSmsApiClient(
        HttpClient httpClient,
        Uri? baseUrl = null,
        TimeSpan? timeout = null,
        int maxResponseBodyBytes = 64 * 1024,
        TimeProvider? timeProvider = null,
        bool disposeHttpClient = false)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResponseBodyBytes);

        Uri resolvedBase = baseUrl ?? RecorderOptions.Default.ApiBaseUrl;
        if (!RecorderOptions.IsValidApiBaseUrl(resolvedBase))
        {
            throw new ArgumentException("SMS API base URL must be an absolute HTTPS URI without query or fragment.", nameof(baseUrl));
        }

        _baseUrl = resolvedBase.AbsoluteUri.EndsWith('/')
            ? resolvedBase
            : new Uri(resolvedBase.AbsoluteUri + "/");

        _httpClient = httpClient;
        _timeout = timeout ?? RecorderOptions.Default.HttpTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_timeout, TimeSpan.Zero, nameof(timeout));
        _maxResponseBodyBytes = maxResponseBodyBytes;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _disposeHttpClient = disposeHttpClient;
    }

    public static HttpSmsApiClient Create(
        RecorderOptions? options = null,
        HttpMessageHandler? handler = null,
        bool disposeHandler = true,
        TimeProvider? timeProvider = null)
    {
        options ??= RecorderOptions.Default;
        options.Validate();

        bool effectiveDisposeHandler = handler is null || disposeHandler;
        HttpMessageHandler effectiveHandler = handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = options.UseSystemProxy,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };

        var client = new HttpClient(effectiveHandler, effectiveDisposeHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        return new HttpSmsApiClient(
            client,
            options.ApiBaseUrl,
            options.HttpTimeout,
            options.MaxResponseBodyBytes,
            timeProvider,
            disposeHttpClient: true);
    }

    public async Task<SmsCreateRecordingResponse> CreateRecordingAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ArgumentException("Username cannot be empty.", nameof(username));
        }

        Uri requestUri = new(_baseUrl, $"create?username={Uri.EscapeDataString(username)}");

        using var timeoutCts = new CancellationTokenSource(_timeout, _timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };

        HttpResponseMessage response;
        try
        {
            response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new SmsApiException(
                SmsApiFailureKind.Timeout,
                $"Server did not respond within {(int)Math.Ceiling(_timeout.TotalSeconds)} seconds.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new SmsApiException(SmsApiFailureKind.Network, DescribeNetworkFailure(ex), ex);
        }

        using (response)
        {
            byte[] bodyBytes;
            try
            {
                bodyBytes = await ReadBoundedBytesAsync(response.Content, _maxResponseBodyBytes, linkedCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                throw new SmsApiException(
                    SmsApiFailureKind.Timeout,
                    $"Server response timed out after {(int)Math.Ceiling(_timeout.TotalSeconds)} seconds.");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                throw new SmsApiException(SmsApiFailureKind.Network, DescribeNetworkFailure(ex), ex);
            }

            ReadOnlySpan<byte> jsonSpan = bodyBytes;
            if (jsonSpan.StartsWith(Utf8Bom.Span))
            {
                jsonSpan = jsonSpan[Utf8Bom.Length..];
            }

            SmsCreateRecordingResponse? payload;
            try
            {
                payload = JsonSerializer.Deserialize(jsonSpan, RecordingJsonContext.Default.SmsCreateRecordingResponse);
            }
            catch (JsonException)
            {
                throw new SmsApiException(
                    SmsApiFailureKind.InvalidResponse,
                    $"Unexpected response from server (HTTP {(int)response.StatusCode}).");
            }

            if (!response.IsSuccessStatusCode)
            {
                string errorMessage = !string.IsNullOrWhiteSpace(payload?.Error)
                    ? SanitizeServerText(payload.Error, 300)
                    : $"HTTP {(int)response.StatusCode}";
                throw new SmsApiException(SmsApiFailureKind.ServerError, errorMessage);
            }

            if (payload is null)
            {
                throw new SmsApiException(SmsApiFailureKind.InvalidResponse, "Server returned an empty recording response.");
            }

            if (!string.IsNullOrWhiteSpace(payload.Error) &&
                (string.IsNullOrWhiteSpace(payload.Filename) || payload.Path is null))
            {
                throw new SmsApiException(SmsApiFailureKind.ServerError, SanitizeServerText(payload.Error, 300));
            }

            if (string.IsNullOrWhiteSpace(payload.Filename) || payload.Path is null)
            {
                throw new SmsApiException(SmsApiFailureKind.InvalidResponse, "Server returned an incomplete recording response.");
            }

            string? sanitizedHostname = string.IsNullOrWhiteSpace(payload.Hostname)
                ? null
                : SanitizeServerText(payload.Hostname, 128);

            return payload with { Hostname = sanitizedHostname };
        }
    }

    public void Dispose()
    {
        if (_disposeHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    internal static string DescribeNetworkFailure(Exception ex)
    {
        if (ex is HttpRequestException httpEx)
        {
            return httpEx.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "Cannot resolve server address",
                HttpRequestError.ConnectionError => "Cannot connect to server",
                HttpRequestError.SecureConnectionError => "Secure HTTPS connection failed",
                HttpRequestError.ProxyTunnelError => "Proxy connection failed",
                HttpRequestError.ResponseEnded => "Connection closed unexpectedly",
                HttpRequestError.InvalidResponse => "Server sent an invalid HTTP response",
                HttpRequestError.HttpProtocolError => "HTTP protocol error",
                HttpRequestError.VersionNegotiationError => "HTTP version negotiation failed",
                HttpRequestError.UserAuthenticationError => "Proxy or server authentication failed",
                _ => "Network connection error"
            };
        }

        return "Network I/O error";
    }

    internal static string SanitizeServerText(string value, int maxLength)
    {
        int cappedLen = Math.Min(value.Length, Math.Clamp(maxLength, 0, 512));
        if (cappedLen == 0)
        {
            return string.Empty;
        }

        Span<char> buffer = stackalloc char[cappedLen];
        int written = 0;
        foreach (char c in value.Trim())
        {
            if (written >= buffer.Length)
            {
                break;
            }

            if (!char.IsControl(c))
            {
                buffer[written++] = c;
            }
            else if (c is '\r' or '\n' or '\t')
            {
                buffer[written++] = ' ';
            }
        }

        return new string(buffer[..written]).Trim();
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long declaredLength && declaredLength > maxBytes)
        {
            throw new SmsApiException(SmsApiFailureKind.InvalidResponse, "Server response exceeded maximum allowed size.");
        }

        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var memory = new MemoryStream();
        int chunkSize = (int)Math.Min(4096L, (long)maxBytes + 1L);
        byte[] buffer = new byte[chunkSize];
        long totalRead = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > maxBytes)
            {
                throw new SmsApiException(SmsApiFailureKind.InvalidResponse, "Server response exceeded maximum allowed size.");
            }

            memory.Write(buffer, 0, read);
        }

        return memory.ToArray();
    }
}
