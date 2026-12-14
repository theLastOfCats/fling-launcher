using System.IO.Compression;
using System.Net;
using System.Text.Json;
using FlingLauncher.Cli;

namespace FlingLauncher.Tests;

public class CliRunnerTests
{
    sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(reply(request));
    }

    static byte[] PeImage()
    {
        var image = new byte[512];
        image[0] = (byte)'M';
        image[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(image, 0x3C);
        image[0x80] = (byte)'P';
        image[0x81] = (byte)'E';
        BitConverter.GetBytes((ushort)0x8664).CopyTo(image, 0x84);
        BitConverter.GetBytes((ushort)0x0002).CopyTo(image, 0x96);
        return image;
    }

    static byte[] ZipWithExe()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var e = zip.CreateEntry("trainer.exe");
            e.ExternalAttributes = 0;
            using var s = e.Open();
            s.Write(PeImage());
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task Version_returns_ok_json()
    {
        using var sw = new StringWriter();
        var rc = await CliRunner.RunAsync(["version"], sw);

        Assert.Equal(0, rc);
        using var doc = JsonDocument.Parse(sw.ToString());
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(CliRunner.AppVersion, doc.RootElement.GetProperty("version").GetString());
    }

    [Fact]
    public async Task Unknown_command_returns_error_json()
    {
        using var sw = new StringWriter();
        var rc = await CliRunner.RunAsync(["nope"], sw);

        Assert.NotEqual(0, rc);
        using var doc = JsonDocument.Parse(sw.ToString());
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("Unknown CLI command", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Run_requires_explicit_confirm_flag()
    {
        using var sw = new StringWriter();
        var rc = await CliRunner.RunAsync(["run", "--appid", "1332010"], sw);

        Assert.NotEqual(0, rc);
        using var doc = JsonDocument.Parse(sw.ToString());
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("--confirm", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Search_and_releases_and_download_and_delete_work_via_json_cli()
    {
        TestAppBuilder.ResetHome();
        const string azHtml = """
            <div class="az-listing">
              <a href="https://flingtrainer.com/trainer/stray-trainer/">Stray Trainer</a>
            </div>
            """;
        const string fileList = "https://flingtrainer.com/wp-content/uploads/2024/06/Stray-v1.zip\n";
        var zipBytes = ZipWithExe();

        using var client = new HttpClient(new StubHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/all-trainers/"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(azHtml) };
            if (url.Contains("get_trainer_file_list/stray-trainer"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(fileList) };
            if (url.EndsWith("Stray-v1.zip"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        // 1. Search
        using var searchOut = new StringWriter();
        Assert.Equal(0, await CliRunner.RunAsync(["search", "--query", "Stray"], searchOut, client));
        using var searchDoc = JsonDocument.Parse(searchOut.ToString());
        var match = Assert.Single(searchDoc.RootElement.GetProperty("matches").EnumerateArray());
        Assert.Equal("stray-trainer", match.GetProperty("slug").GetString());

        // 2. Releases
        using var relOut = new StringWriter();
        Assert.Equal(0, await CliRunner.RunAsync(["releases", "--slug", "stray-trainer"], relOut, client));
        using var relDoc = JsonDocument.Parse(relOut.ToString());
        var rel = Assert.Single(relDoc.RootElement.GetProperty("releases").EnumerateArray());
        var dlUrl = rel.GetProperty("download_url").GetString()!;
        var pageUrl = rel.GetProperty("page_url").GetString()!;

        // 3. Download
        using var dlOut = new StringWriter();
        Assert.Equal(0, await CliRunner.RunAsync(
            ["download", "--appid", "1332010", "--url", dlUrl, "--page", pageUrl, "--label", "Stray v1"],
            dlOut, client));
        using var dlDoc = JsonDocument.Parse(dlOut.ToString());
        Assert.True(dlDoc.RootElement.GetProperty("ok").GetBoolean());
        var dir = dlDoc.RootElement.GetProperty("dir").GetString()!;
        Assert.True(Directory.Exists(dir));

        // 4. Delete
        using var delOut = new StringWriter();
        Assert.Equal(0, await CliRunner.RunAsync(["delete", "--appid", "1332010", "--dir", dir], delOut, client));
        using var delDoc = JsonDocument.Parse(delOut.ToString());
        Assert.True(delDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public async Task Releases_rejects_unsafe_slug()
    {
        using var sw = new StringWriter();
        var rc = await CliRunner.RunAsync(["releases", "--slug", "../bad"], sw);

        Assert.NotEqual(0, rc);
        using var doc = JsonDocument.Parse(sw.ToString());
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
    }
}
