using System.Net;
using System.Text;
using p3_rec;
using Xunit;

namespace p3_rec.Tests;

public sealed class HttpSmsApiClientTests
{
    [Fact]
    public async Task CreateRecordingAsync_ValidResponse_DeserializesAndEscapesUsername()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, """
            {
                "ip": "10.0.0.5",
                "hostname": "p3-lab-12",
                "filename": "abc123.ts",
                "path": {
                    "linux": "/home2/samba/recordings/abc123.ts",
                    "windows": "\\\\nonus\\teachers\\recordings\\abc123.ts"
                }
            }
            """);

        using var client = HttpSmsApiClient.Create(RecorderOptions.Default, handler);
        SmsCreateRecordingResponse result = await client.CreateRecordingAsync("jan+kowalski&test");

        Assert.Equal(1, handler.CallCount);
        Assert.Equal(
            "https://sms.mini.pw.edu.pl/create?username=jan%2Bkowalski%26test",
            handler.RequestedUris[0]?.AbsoluteUri);
        Assert.Equal("p3-lab-12", result.Hostname);
        Assert.Equal("abc123.ts", result.Filename);
        Assert.Equal("/home2/samba/recordings/abc123.ts", result.Path?.Linux);
        Assert.Equal(@"\\nonus\teachers\recordings\abc123.ts", result.Path?.Windows);
    }

    [Fact]
    public async Task CreateRecordingAsync_BaseUrlWithPathWithoutTrailingSlash_PreservesBasePath()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, """
            {
                "hostname": "lab1",
                "filename": "abc.ts",
                "path": { "linux": "/home2/samba/abc.ts" }
            }
            """);

        var options = RecorderOptions.Default with { ApiBaseUrl = new Uri("https://sms.mini.pw.edu.pl/api/v1") };
        using var client = HttpSmsApiClient.Create(options, handler);
        await client.CreateRecordingAsync("student");

        Assert.Equal("https://sms.mini.pw.edu.pl/api/v1/create?username=student", handler.RequestedUris[0]?.AbsoluteUri);
    }

    [Fact]
    public async Task CreateRecordingAsync_Utf8BomResponse_DeserializesSuccessfully()
    {
        byte[] jsonBytes = Encoding.UTF8.GetBytes("""
            {"hostname":"lab1","filename":"bom.ts","path":{"linux":"/home2/samba/bom.ts"}}
            """);
        byte[] withBom = [0xEF, 0xBB, 0xBF, .. jsonBytes];

        var handler = new FakeHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ChunkedBytesHttpContent(withBom)
        }));

        using var client = HttpSmsApiClient.Create(RecorderOptions.Default, handler);
        SmsCreateRecordingResponse result = await client.CreateRecordingAsync("student");

        Assert.Equal("bom.ts", result.Filename);
    }

    [Fact]
    public async Task CreateRecordingAsync_HttpErrorWithJsonErrorField_ThrowsSanitizedServerError()
    {
        var handler = FakeHttpMessageHandler.Json(
            HttpStatusCode.Forbidden,
            """{"error":"User not registered\nfor active session"}""");

        using var client = HttpSmsApiClient.Create(RecorderOptions.Default, handler);
        var ex = await Assert.ThrowsAsync<SmsApiException>(
            () => client.CreateRecordingAsync("student1"));

        Assert.Equal("User not registered for active session", ex.Message);
        Assert.Equal(SmsApiFailureKind.ServerError, ex.Kind);
    }

    [Fact]
    public async Task CreateRecordingAsync_Http200WithErrorFieldAndNoFilename_ThrowsServerError()
    {
        var handler = FakeHttpMessageHandler.Json(
            HttpStatusCode.OK,
            """{"error":"Lab session not active"}""");

        using var client = HttpSmsApiClient.Create(RecorderOptions.Default, handler);
        var ex = await Assert.ThrowsAsync<SmsApiException>(
            () => client.CreateRecordingAsync("student1"));

        Assert.Equal("Lab session not active", ex.Message);
    }

    [Fact]
    public async Task CreateRecordingAsync_HttpErrorWithoutErrorField_ThrowsStatusCode()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.BadGateway, "{}");

        using var client = HttpSmsApiClient.Create(RecorderOptions.Default, handler);
        var ex = await Assert.ThrowsAsync<SmsApiException>(
            () => client.CreateRecordingAsync("student1"));

        Assert.Equal("HTTP 502", ex.Message);
        Assert.Equal(SmsApiFailureKind.ServerError, ex.Kind);
    }

    [Fact]
    public async Task CreateRecordingAsync_MalformedJson_ThrowsInvalidOperation()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("<html>500</html>", Encoding.UTF8, "text/html")
        }));

        using var client = HttpSmsApiClient.Create(RecorderOptions.Default, handler);
        var ex = await Assert.ThrowsAsync<SmsApiException>(
            () => client.CreateRecordingAsync("student1"));

        Assert.Contains("HTTP 500", ex.Message, StringComparison.Ordinal);
        Assert.Equal(SmsApiFailureKind.InvalidResponse, ex.Kind);
    }

    [Fact]
    public async Task CreateRecordingAsync_IncompletePayload_ThrowsInvalidOperation()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"hostname":"lab1"}""");

        using var client = HttpSmsApiClient.Create(RecorderOptions.Default, handler);
        await Assert.ThrowsAsync<SmsApiException>(
            () => client.CreateRecordingAsync("student1"));
    }

    [Fact]
    public async Task CreateRecordingAsync_OversizedChunkedResponseWithoutContentLength_ThrowsInvalidOperation()
    {
        byte[] hugeBody = Encoding.UTF8.GetBytes(new string('a', 2048));
        var handler = new FakeHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ChunkedBytesHttpContent(hugeBody)
        }));
        var options = RecorderOptions.Default with { MaxResponseBodyBytes = 256 };

        using var client = HttpSmsApiClient.Create(options, handler);
        var ex = await Assert.ThrowsAsync<SmsApiException>(
            () => client.CreateRecordingAsync("student1"));

        Assert.Contains("maximum allowed size", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateRecordingAsync_StalledBodyReadAfterHeaders_ThrowsTimeoutException()
    {
        var time = new ManualTimeProvider();
        byte[] body = Encoding.UTF8.GetBytes("""{"filename":"a.ts","path":{"linux":"/home2/samba/a.ts"}}""");
        var handler = new FakeHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ChunkedBytesHttpContent(body, delayBeforeBody: TimeSpan.FromSeconds(30))
        }));

        var options = RecorderOptions.Default with { HttpTimeout = TimeSpan.FromSeconds(15) };
        using var client = HttpSmsApiClient.Create(options, handler, timeProvider: time);

        Task<SmsCreateRecordingResponse> requestTask = client.CreateRecordingAsync("student1");
        await time.WaitForActiveTimerAsync(TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromSeconds(15));

        var ex = await Assert.ThrowsAsync<SmsApiException>(() => requestTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(SmsApiFailureKind.Timeout, ex.Kind);
    }

    [Fact]
    public async Task CreateRecordingAsync_CancelledToken_ThrowsOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        var handler = new FakeHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var client = HttpSmsApiClient.Create(RecorderOptions.Default, handler);
        Task<SmsCreateRecordingResponse> task = client.CreateRecordingAsync("student1", cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task CreateRecordingAsync_ConnectionFailure_ThrowsNetworkKind()
    {
        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("Connection refused")));

        using var client = HttpSmsApiClient.Create(RecorderOptions.Default, handler);
        var ex = await Assert.ThrowsAsync<SmsApiException>(() => client.CreateRecordingAsync("student1"));

        Assert.Equal(SmsApiFailureKind.Network, ex.Kind);
        Assert.Equal("Network connection error", ex.Message);
        Assert.DoesNotContain("Connection refused", ex.Message, StringComparison.Ordinal);
        Assert.IsType<HttpRequestException>(ex.InnerException);
    }

    [Fact]
    public void Constructor_NonHttpsBaseUrl_ThrowsArgumentException()
    {
        using var http = new HttpClient();
        Assert.Throws<ArgumentException>(() => new HttpSmsApiClient(http, new Uri("http://sms.mini.pw.edu.pl/")));
    }

    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, "resolve")]
    [InlineData(HttpRequestError.ConnectionError, "connect")]
    [InlineData(HttpRequestError.SecureConnectionError, "HTTPS")]
    [InlineData(HttpRequestError.ProxyTunnelError, "Proxy")]
    public async Task CreateRecordingAsync_TypedHttpRequestErrors_ReturnStudentFriendlyMessages(
        HttpRequestError errorKind,
        string expectedSubstring)
    {
        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(
                new HttpRequestException(errorKind, "Raw technical error, see inner exception.")));

        using var client = HttpSmsApiClient.Create(RecorderOptions.Default, handler);
        var ex = await Assert.ThrowsAsync<SmsApiException>(() => client.CreateRecordingAsync("student1"));

        Assert.Equal(SmsApiFailureKind.Network, ex.Kind);
        Assert.Contains(expectedSubstring, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("inner exception", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateRecordingAsync_BodyReadIoError_ReturnsSanitizedNetworkMessage()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ThrowingBodyHttpContent(new IOException("Raw internal socket failure, see inner exception."))
        }));

        using var client = HttpSmsApiClient.Create(RecorderOptions.Default, handler);
        var ex = await Assert.ThrowsAsync<SmsApiException>(() => client.CreateRecordingAsync("student1"));

        Assert.Equal(SmsApiFailureKind.Network, ex.Kind);
        Assert.DoesNotContain("inner exception", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Raw internal", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class ThrowingBodyHttpContent(Exception exception) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.FromException(exception);

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromException<Stream>(exception);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
