using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using FlingLauncher.Services;

namespace FlingLauncher.Tests;

/// <summary>Bounded-fetch policy (redirect gates, refusal/status, size caps) exercised through a
/// scripted fake transport — no network. These pin the single FetchBoundedAsync loop shared by the
/// text and archive fetches, including its kind-specific error wording.</summary>
public class TrainerDownloadFetchTests
{
    const string Page = "https://flingtrainer.com/trainer/stray-trainer/";
    const string ArchiveUrl = "https://flingtrainer.com/wp-content/uploads/2024/06/stray-v1.zip";
    const string TextUrl = "https://flingtrainer.com/wp-json/get_trainer_file_list/stray-trainer";

    sealed class ScriptedHandler : HttpMessageHandler
    {
        readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _script = new();
        public List<Uri> Requests { get; } = [];

        public ScriptedHandler Respond(HttpStatusCode status, string body = "", string? location = null, long? contentLength = null)
        {
            _script.Enqueue(_ =>
            {
                var response = new HttpResponseMessage(status)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)),
                };
                if (location is not null)
                    response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
                if (contentLength is not null)
                    response.Content.Headers.ContentLength = contentLength;
                return response;
            });
            return this;
        }

        public ScriptedHandler RespondBytes(HttpStatusCode status, byte[] body)
        {
            _script.Enqueue(_ => new HttpResponseMessage(status)
            {
                Content = new ByteArrayContent(body),
            });
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            Requests.Add(request.RequestUri!);
            if (_script.Count == 0)
                throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
            return Task.FromResult(_script.Dequeue()(request));
        }
    }

    static HttpClient Client(ScriptedHandler handler) => new(handler);

    static byte[] PeImage()
    {
        var image = new byte[512];
        image[0] = (byte)'M';
        image[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(image, 0x3C);
        image[0x80] = (byte)'P';
        image[0x81] = (byte)'E';
        BitConverter.GetBytes((ushort)0x8664).CopyTo(image, 0x80 + 4);
        BitConverter.GetBytes((ushort)0x0002).CopyTo(image, 0x80 + 22);
        return image;
    }

    static byte[] ZipWithExe()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("trainer.exe");
            entry.ExternalAttributes = 0;
            using var s = entry.Open();
            s.Write(PeImage());
        }
        return stream.ToArray();
    }

    static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flingtests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ---- Text fetch policy ----

    [Fact]
    public async Task TextFetch_ReturnsBody()
    {
        var handler = new ScriptedHandler().Respond(HttpStatusCode.OK, "hello");
        var body = await TrainerDownload.FetchTextBoundedAsync(
            Client(handler), new Uri(TextUrl), TrainerDownload.MaxFileListBytes, TrainerDownload.IsSameFlingOrigin, TestContext.Current.CancellationToken);
        Assert.Equal("hello", body);
    }

    [Fact]
    public async Task TextFetch_FollowsSameOriginRedirect()
    {
        var handler = new ScriptedHandler()
            .Respond(HttpStatusCode.MovedPermanently, location: "/wp-json/get_trainer_file_list/stray-trainer")
            .Respond(HttpStatusCode.OK, "final");
        var body = await TrainerDownload.FetchTextBoundedAsync(
            Client(handler), new Uri(TextUrl), TrainerDownload.MaxFileListBytes, TrainerDownload.IsSameFlingOrigin, TestContext.Current.CancellationToken);
        Assert.Equal("final", body);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task TextFetch_RejectsCrossOriginRedirect()
    {
        var handler = new ScriptedHandler()
            .Respond(HttpStatusCode.Found, location: "https://evil.example/x");
        var ex = await Assert.ThrowsAsync<TrainerDownload.DownloadException>(() =>
            TrainerDownload.FetchTextBoundedAsync(
                Client(handler), new Uri(TextUrl), TrainerDownload.MaxFileListBytes, TrainerDownload.IsSameFlingOrigin, TestContext.Current.CancellationToken));
        Assert.Contains("unexpected URL", ex.Message);
    }

    [Fact]
    public async Task TextFetch_RedirectWithoutLocationFails()
    {
        var handler = new ScriptedHandler().Respond(HttpStatusCode.MovedPermanently);
        var ex = await Assert.ThrowsAsync<TrainerDownload.DownloadException>(() =>
            TrainerDownload.FetchTextBoundedAsync(
                Client(handler), new Uri(TextUrl), TrainerDownload.MaxFileListBytes, TrainerDownload.IsSameFlingOrigin, TestContext.Current.CancellationToken));
        Assert.Contains("without a Location", ex.Message);
    }

    [Fact]
    public async Task TextFetch_TooManyRedirectsFails()
    {
        var handler = new ScriptedHandler();
        for (var i = 0; i <= TrainerDownload.MaxRedirects; i++)
            handler.Respond(HttpStatusCode.MovedPermanently, location: "/wp-json/x");
        var ex = await Assert.ThrowsAsync<TrainerDownload.DownloadException>(() =>
            TrainerDownload.FetchTextBoundedAsync(
                Client(handler), new Uri(TextUrl), TrainerDownload.MaxFileListBytes, TrainerDownload.IsSameFlingOrigin, TestContext.Current.CancellationToken));
        Assert.Contains("Too many redirects", ex.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task TextFetch_RefusalStatusesFail(HttpStatusCode status)
    {
        var handler = new ScriptedHandler().Respond(status);
        var ex = await Assert.ThrowsAsync<TrainerDownload.DownloadException>(() =>
            TrainerDownload.FetchTextBoundedAsync(
                Client(handler), new Uri(TextUrl), TrainerDownload.MaxFileListBytes, TrainerDownload.IsSameFlingOrigin, TestContext.Current.CancellationToken));
        Assert.Contains("Site refused the request", ex.Message);
    }

    [Fact]
    public async Task TextFetch_ServerErrorFails()
    {
        var handler = new ScriptedHandler().Respond(HttpStatusCode.InternalServerError);
        var ex = await Assert.ThrowsAsync<TrainerDownload.DownloadException>(() =>
            TrainerDownload.FetchTextBoundedAsync(
                Client(handler), new Uri(TextUrl), TrainerDownload.MaxFileListBytes, TrainerDownload.IsSameFlingOrigin, TestContext.Current.CancellationToken));
        Assert.Contains("Request failed: HTTP 500", ex.Message);
    }

    [Fact]
    public async Task TextFetch_ContentLengthOverCapFailsBeforeBody()
    {
        var handler = new ScriptedHandler()
            .Respond(HttpStatusCode.OK, "tiny", contentLength: TrainerDownload.MaxFileListBytes + 1);
        var ex = await Assert.ThrowsAsync<TrainerDownload.DownloadException>(() =>
            TrainerDownload.FetchTextBoundedAsync(
                Client(handler), new Uri(TextUrl), TrainerDownload.MaxFileListBytes, TrainerDownload.IsSameFlingOrigin, TestContext.Current.CancellationToken));
        Assert.Contains("Response too large", ex.Message);
    }

    [Fact]
    public async Task TextFetch_StreamOverCapFails()
    {
        // No Content-Length: the cap must trip while streaming, not after buffering unbounded.
        var big = new string('x', 1024);
        var handler = new ScriptedHandler().Respond(HttpStatusCode.OK, big);
        await Assert.ThrowsAsync<TrainerDownload.DownloadException>(() =>
            TrainerDownload.FetchTextBoundedAsync(
                Client(handler), new Uri(TextUrl), 16, TrainerDownload.IsSameFlingOrigin, TestContext.Current.CancellationToken));
    }

    // ---- Archive fetch policy ----

    [Fact]
    public async Task ArchiveFetch_ExtractsSingleExe()
    {
        var handler = new ScriptedHandler().RespondBytes(HttpStatusCode.OK, ZipWithExe());
        var dest = Path.Combine(NewTempDir(), "trainer.exe");
        var result = await TrainerDownload.FetchAndValidateAsync(Client(handler), new Uri(ArchiveUrl), dest, TestContext.Current.CancellationToken);
        Assert.Equal(dest, result);
        Assert.True(File.Exists(dest));
        Assert.False(File.Exists(dest + ".zip"), "staging zip must be cleaned up");
    }

    [Fact]
    public async Task ArchiveFetch_RejectsNonArchiveRedirect()
    {
        var handler = new ScriptedHandler()
            .Respond(HttpStatusCode.Found, location: "https://flingtrainer.com/trainer/stray-trainer/");
        var dest = Path.Combine(NewTempDir(), "trainer.exe");
        var ex = await Assert.ThrowsAsync<TrainerDownload.DownloadException>(() =>
            TrainerDownload.FetchAndValidateAsync(Client(handler), new Uri(ArchiveUrl), dest, TestContext.Current.CancellationToken));
        Assert.Contains("non-archive URL", ex.Message);
    }

    [Fact]
    public async Task ArchiveFetch_RefusalMentionsManualDownload()
    {
        var handler = new ScriptedHandler().Respond(HttpStatusCode.Forbidden);
        var dest = Path.Combine(NewTempDir(), "trainer.exe");
        var ex = await Assert.ThrowsAsync<TrainerDownload.DownloadException>(() =>
            TrainerDownload.FetchAndValidateAsync(Client(handler), new Uri(ArchiveUrl), dest, TestContext.Current.CancellationToken));
        Assert.Contains("Site refused the download", ex.Message);
        Assert.Contains("download manually", ex.Message);
    }

    [Fact]
    public async Task ArchiveFetch_InvalidZipFailsAndCleansStaging()
    {
        var handler = new ScriptedHandler().RespondBytes(HttpStatusCode.OK, [1, 2, 3, 4]);
        var dest = Path.Combine(NewTempDir(), "trainer.exe");
        await Assert.ThrowsAnyAsync<Exception>(() =>
            TrainerDownload.FetchAndValidateAsync(Client(handler), new Uri(ArchiveUrl), dest, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(dest));
        Assert.False(File.Exists(dest + ".zip"));
    }

    [Fact]
    public async Task DownloadAsync_PublishesVerifiedTrainer()
    {
        var handler = new ScriptedHandler().RespondBytes(HttpStatusCode.OK, ZipWithExe());
        var release = new Release
        {
            Label = "Stray Trainer",
            PageUrl = new Uri(Page),
            DownloadUrl = new Uri(ArchiveUrl),
        };
        var dir = await TrainerDownload.DownloadAsync(Client(handler), release, "steam-1332010", TestContext.Current.CancellationToken);
        Assert.True(TrainerDownload.TryReadRunnable("steam-1332010", dir, out var record, out _, out _));
        Assert.Equal("Stray Trainer", record!.Label);
        Assert.Equal(64, record.Sha256.Length);
    }
}
