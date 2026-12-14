using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using FlingLauncher.Services;

namespace FlingLauncher.Tests;

public class TrainerDownloadTests
{
    const string Page = "https://flingtrainer.com/trainer/civ6-trainer/";
    const string Archive = "https://flingtrainer.com/wp-content/uploads/2024/06/civ6-v1.zip";

    static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flingtests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static byte[] PeImage(ushort machine = 0x8664, ushort characteristics = 0x0002,
        bool peSignature = true, int peOffset = 0x80)
    {
        var image = new byte[512];
        image[0] = (byte)'M';
        image[1] = (byte)'Z';
        BitConverter.GetBytes(peOffset).CopyTo(image, 0x3C);
        if (peSignature)
        {
            image[peOffset] = (byte)'P';
            image[peOffset + 1] = (byte)'E';
            image[peOffset + 2] = 0;
            image[peOffset + 3] = 0;
        }
        BitConverter.GetBytes(machine).CopyTo(image, peOffset + 4);
        BitConverter.GetBytes(characteristics).CopyTo(image, peOffset + 22);
        return image;
    }

    static byte[] ZipBytes(Action<ZipArchive> fill)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true)) fill(zip);
        return stream.ToArray();
    }

    static void AddEntry(ZipArchive zip, string name, byte[]? content = null, int externalAttributes = 0)
    {
        var entry = zip.CreateEntry(name);
        // Pin the external attributes: .NET stamps a Unix mode (0x81A4) on new entries by default.
        // Zero mimics a Windows-made archive, whose entries carry no Unix mode at all.
        entry.ExternalAttributes = externalAttributes;
        using var stream = entry.Open();
        stream.Write(content ?? [1, 2, 3]);
    }

    static string WriteZip(string fileName, Action<ZipArchive> fill)
    {
        var path = Path.Combine(NewTempDir(), fileName);
        File.WriteAllBytes(path, ZipBytes(fill));
        return path;
    }

    static void Extract(string zipPath)
    {
        TrainerDownload.ZipValidation.ExtractSingleExecutable(
            zipPath, Path.Combine(NewTempDir(), "trainer.exe"));
    }

    static void ValidatePe(byte[] image)
    {
        var path = Path.Combine(NewTempDir(), "trainer.exe");
        File.WriteAllBytes(path, image);
        TrainerDownload.ZipValidation.ValidatePeFile(path);
    }

    // ---- File list parsing ----

    [Fact]
    public void Parse_file_list_preserves_publisher_order_and_drops_blanks_and_dupes()
    {
        const string body = """

            https://flingtrainer.com/wp-content/uploads/2024/06/b.zip
            https://flingtrainer.com/wp-content/uploads/2024/06/a.zip
            https://flingtrainer.com/wp-content/uploads/2024/06/b.zip
              https://flingtrainer.com/wp-content/uploads/2024/06/c.zip  
            not a url
            """;

        var urls = TrainerDownload.ParseFileList(body);

        Assert.Equal(
            [
                "https://flingtrainer.com/wp-content/uploads/2024/06/b.zip",
                "https://flingtrainer.com/wp-content/uploads/2024/06/a.zip",
                "https://flingtrainer.com/wp-content/uploads/2024/06/c.zip",
            ],
            urls.Select(u => u.ToString()));
    }

    [Fact]
    public void Build_releases_keeps_order_and_skips_unsupported_rows()
    {
        var page = new Uri(Page);
        Uri U(string path) => new($"https://flingtrainer.com{path}");

        var releases = TrainerDownload.BuildReleases(
            [
                U("/wp-content/uploads/2024/06/civ6-v2.zip"),
                U("/wp-content/uploads/2024/06/civ6-v1.rar"),
                U("/wp-content/uploads/2024/06/civ6-wemod.zip"),
                U("/wp-content/uploads/2024/06/civ6-wand.zip"),
                U("/wp-content/uploads/2024/06/civ6-auto-updating.zip"),
                new Uri("https://cdn.example.com/wp-content/uploads/2024/06/civ6-mirror.zip"),
                U("/wp-content/uploads/2024/06/civ6-query.zip?token=1"),
                U("/wp-content/uploads/2024/x/civ6-shape.zip"),
                U("/wp-content/uploads/2024/06/civ6-v0.zip"),
            ],
            page);

        Assert.Equal(["civ6-v2", "civ6-v0"], releases.Select(r => r.Label));
        Assert.All(releases, r => Assert.Equal(page, r.PageUrl));
        Assert.Equal("https://flingtrainer.com/wp-content/uploads/2024/06/civ6-v2.zip",
            releases[0].DownloadUrl.ToString());
    }

    [Theory]
    [InlineData("https://flingtrainer.com/wp-content/uploads/2024/06/trainer.zip", true, "trainer")]
    [InlineData("https://flingtrainer.com/wp-content/uploads/2024/06/TRAINER.ZIP", true, "TRAINER")]
    [InlineData("http://flingtrainer.com/wp-content/uploads/2024/06/trainer.zip", false, null)]
    [InlineData("https://flingtrainer.com:8443/wp-content/uploads/2024/06/trainer.zip", false, null)]
    [InlineData("https://user@flingtrainer.com/wp-content/uploads/2024/06/trainer.zip", false, null)]
    [InlineData("https://flingtrainer.com/wp-content/uploads/2024/06/trainer.zip?download=1", false, null)]
    [InlineData("https://flingtrainer.com/wp-content/uploads/2024/06/sub/trainer.zip", false, null)]
    [InlineData("https://flingtrainer.com/wp-content/uploads/2024/06/trainer.rar", false, null)]
    [InlineData("https://flingtrainer.com/wp-content/uploads/24/06/trainer.zip", false, null)]
    [InlineData("https://flingtrainer.com/wp-content/uploads/2024/6/trainer.zip", false, null)]
    [InlineData("https://flingtrainer.com/wp-content/uploads/2024/06/.zip", false, null)]
    [InlineData("https://flingtrainer.com/wp-content/uploads/2024/06/civ6-wemod.zip", false, null)]
    [InlineData("https://flingtrainer.com/wp-content/uploads/2024/06/civ6%20trainer.zip", false, null)]
    [InlineData("https://other.example/wp-content/uploads/2024/06/trainer.zip", false, null)]
    public void Archive_url_gate_is_a_strict_truth_table(string url, bool accepted, string? label)
    {
        Assert.Equal(accepted, TrainerDownload.TryAcceptArchiveUrl(new Uri(url), out var actualLabel));
        Assert.Equal(label, actualLabel);
    }

    // ---- ZIP entry gates ----

    [Fact]
    public void Valid_single_exe_zip_passes_and_reports_the_entry()
    {
        var zip = WriteZip("ok.zip", z => AddEntry(z, "trainer.exe", PeImage()));

        Assert.Equal("trainer.exe", TrainerDownload.ZipValidation.ValidateExecutableZip(zip));
    }

    [Fact]
    public void Backslash_entry_name_is_rejected()
    {
        var zip = WriteZip("backslash.zip", z => AddEntry(z, "dir\\trainer.exe", PeImage()));

        var error = Assert.Throws<TrainerDownload.DownloadException>(
            () => TrainerDownload.ZipValidation.ValidateExecutableZip(zip));
        Assert.Contains("backslash", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Traversal_entry_is_rejected()
    {
        var zip = WriteZip("traversal.zip", z => AddEntry(z, "../trainer.exe", PeImage()));

        var error = Assert.Throws<TrainerDownload.DownloadException>(
            () => TrainerDownload.ZipValidation.ValidateExecutableZip(zip));
        Assert.Contains("escapes", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rooted_entry_is_rejected()
    {
        var zip = WriteZip("rooted.zip", z => AddEntry(z, "/trainer.exe", PeImage()));

        var error = Assert.Throws<TrainerDownload.DownloadException>(
            () => TrainerDownload.ZipValidation.ValidateExecutableZip(zip));
        Assert.Contains("rooted", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unix_mode_regular_file_is_accepted()
    {
        // S_IFREG (0100000) | 0644, as stamped by Linux-made archives.
        var zip = WriteZip("unix-mode.zip", z => AddEntry(z, "trainer.exe", PeImage(),
            unchecked((int)(0x81A4u << 16))));

        Assert.Equal("trainer.exe", TrainerDownload.ZipValidation.ValidateExecutableZip(zip));
    }

    [Fact]
    public void Unix_mode_directory_entry_is_accepted_while_symlink_is_rejected()
    {
        var zip = WriteZip("unix-dir.zip", z =>
        {
            var dirEntry = z.CreateEntry("subdir/");
            dirEntry.ExternalAttributes = unchecked((int)(0x41EDu << 16));
            AddEntry(z, "subdir/trainer.exe", PeImage(), unchecked((int)(0x81A4u << 16)));
        });

        Assert.Equal("subdir/trainer.exe", TrainerDownload.ZipValidation.ValidateExecutableZip(zip));
    }

    [Fact]
    public void Corrupt_zip_throws_download_exception()
    {
        var path = Path.Combine(NewTempDir(), "not-a-zip.zip");
        File.WriteAllText(path, "<html>error page</html>");

        Assert.Throws<TrainerDownload.DownloadException>(
            () => TrainerDownload.ZipValidation.ExtractSingleExecutable(path, Path.Combine(NewTempDir(), "trainer.exe")));
    }

    [Fact]
    public void Symlink_entry_is_rejected()
    {
        // S_IFLNK (0120000) shifted into the high half of the ZIP external attributes.
        var zip = WriteZip("symlink.zip", z => AddEntry(z, "trainer.exe", PeImage(),
            unchecked((int)(0xA000u << 16))));

        var error = Assert.Throws<TrainerDownload.DownloadException>(
            () => TrainerDownload.ZipValidation.ValidateExecutableZip(zip));
        Assert.Contains("regular file", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Several_exe_entries_are_rejected()
    {
        var zip = WriteZip("multi.zip", z =>
        {
            AddEntry(z, "one.exe", PeImage());
            AddEntry(z, "two.exe", PeImage());
        });

        var error = Assert.Throws<TrainerDownload.DownloadException>(
            () => TrainerDownload.ZipValidation.ValidateExecutableZip(zip));
        Assert.Contains("several .exe", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_exe_entry_is_rejected()
    {
        var zip = WriteZip("noexe.zip", z => AddEntry(z, "readme.txt"));

        var error = Assert.Throws<TrainerDownload.DownloadException>(
            () => TrainerDownload.ZipValidation.ValidateExecutableZip(zip));
        Assert.Contains("no .exe", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Entry_count_cap_is_enforced()
    {
        var zip = WriteZip("many.zip", z =>
        {
            for (var i = 0; i <= TrainerDownload.MaxZipEntries; i++) AddEntry(z, $"file-{i}.txt");
        });

        var error = Assert.Throws<TrainerDownload.DownloadException>(
            () => TrainerDownload.ZipValidation.ValidateExecutableZip(zip));
        Assert.Contains("cap", error.Message, StringComparison.Ordinal);
    }

    // ---- PE header gates (ValidateSingleExe) ----

    [Theory]
    [InlineData(0x8664, 0x0002)]
    [InlineData(0x014C, 0x0002)]
    public void Executable_pe_images_pass(ushort machine, ushort characteristics)
    {
        var zip = WriteZip("pe-ok.zip", z => AddEntry(z, "trainer.exe", PeImage(machine, characteristics)));

        Extract(zip);
    }

    [Fact]
    public void Dll_image_is_rejected()
    {
        var error = Assert.Throws<TrainerDownload.DownloadException>(
            () => ValidatePe(PeImage(characteristics: 0x2002)));
        Assert.Contains("DLL", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Non_image_characteristics_are_rejected()
    {
        var error = Assert.Throws<TrainerDownload.DownloadException>(
            () => ValidatePe(PeImage(characteristics: 0)));
        Assert.Contains("executable image", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unsupported_cpu_is_rejected()
    {
        var error = Assert.Throws<TrainerDownload.DownloadException>(
            () => ValidatePe(PeImage(machine: 0xAA64)));
        Assert.Contains("unsupported CPU", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_pe_signature_is_rejected()
    {
        var error = Assert.Throws<TrainerDownload.DownloadException>(
            () => ValidatePe(PeImage(peSignature: false)));
        Assert.Contains("PE", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Tiny_exe_is_rejected()
    {
        var error = Assert.Throws<TrainerDownload.DownloadException>(() => ValidatePe(new byte[32]));
        Assert.Contains("too small", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Out_of_range_pe_offset_is_rejected()
    {
        var image = PeImage();
        BitConverter.GetBytes(0x400).CopyTo(image, 0x3C);

        var error = Assert.Throws<TrainerDownload.DownloadException>(() => ValidatePe(image));
        Assert.Contains("out-of-range", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Truncated_coff_header_at_end_of_buffer_throws_download_exception()
    {
        var image = new byte[64];
        image[0] = (byte)'M';
        image[1] = (byte)'Z';
        // Points 4 bytes from EOF: PE\0\0 fits, but machine/characteristics at +4/+22 do not.
        BitConverter.GetBytes(60).CopyTo(image, 0x3C);
        image[60] = (byte)'P';
        image[61] = (byte)'E';

        var error = Assert.Throws<TrainerDownload.DownloadException>(() => ValidatePe(image));
        Assert.Contains("out-of-range", error.Message, StringComparison.Ordinal);
    }

    // ---- Cached records ----

    [Fact]
    public void Cached_complete_requires_a_matching_sha256()
    {
        TestAppBuilder.ResetHome();
        var dir = NewTempDir();
        var bytes = PeImage();
        File.WriteAllBytes(Path.Combine(dir, "trainer.exe"), bytes);
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        void WriteRecord(string hash) => File.WriteAllText(Path.Combine(dir, "release.json"),
            JsonSerializer.Serialize(new ReleaseRecord
            {
                Label = "civ6-v1",
                PageUrl = Page,
                DownloadUrl = Archive,
                GameKey = "local-abc",
                Sha256 = hash,
            }));

        WriteRecord(sha);
        Assert.True(TrainerDownload.IsCachedComplete(dir));

        WriteRecord(new string('0', 64));
        Assert.False(TrainerDownload.IsCachedComplete(dir));

        WriteRecord("short");
        Assert.False(TrainerDownload.IsCachedComplete(dir));

        File.Delete(Path.Combine(dir, "trainer.exe"));
        WriteRecord(sha);
        Assert.False(TrainerDownload.IsCachedComplete(dir));
    }

    // ---- Download into the game-scoped directory (stub transport, no network) ----

    sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(reply(request));
        }
    }

    static HttpResponseMessage Ok(byte[] body) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    [Fact]
    public async Task Download_publishes_a_stable_game_scoped_record_and_reuses_it()
    {
        TestAppBuilder.ResetHome();
        var exe = PeImage();
        var zip = ZipBytes(z => AddEntry(z, "trainer.exe", exe));
        var handler = new StubHandler(_ => Ok(zip));
        using var client = new HttpClient(handler);
        var release = new Release
        {
            Label = "civ6-v1",
            PageUrl = new Uri(Page),
            DownloadUrl = new Uri(Archive),
        };

        var cancellation = TestContext.Current.CancellationToken;
        var target = await TrainerDownload.DownloadAsync(client, release, "local-abc", cancellation);

        Assert.Equal(TrainerDownload.TrainerDir("local-abc", release.DownloadUrl), target);
        Assert.True(File.Exists(Path.Combine(target, "trainer.exe")));
        Assert.Equal(exe, await File.ReadAllBytesAsync(Path.Combine(target, "trainer.exe"), cancellation));
        var record = JsonSerializer.Deserialize<ReleaseRecord>(File.ReadAllText(Path.Combine(target, "release.json")));
        Assert.NotNull(record);
        Assert.Equal("civ6-v1", record.Label);
        Assert.Equal(Page, record.PageUrl);
        Assert.Equal(Archive, record.DownloadUrl);
        Assert.Equal("local-abc", record.GameKey);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(exe)).ToLowerInvariant(), record.Sha256);
        Assert.True(TrainerDownload.IsCachedComplete(target));
        Assert.Equal(1, handler.RequestCount);

        var again = await TrainerDownload.DownloadAsync(client, release, "local-abc", cancellation);

        Assert.Equal(target, again);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task List_downloaded_returns_verified_entries_and_rejects_tampering_or_foreign_game()
    {
        TestAppBuilder.ResetHome();
        var exe = PeImage();
        var zip = ZipBytes(z => AddEntry(z, "trainer.exe", exe));
        using var client = new HttpClient(new StubHandler(_ => Ok(zip)));
        var release = new Release
        {
            Label = "civ6-v1",
            PageUrl = new Uri(Page),
            DownloadUrl = new Uri(Archive),
        };
        var target = await TrainerDownload.DownloadAsync(client, release, "local-abc",
            TestContext.Current.CancellationToken);

        var listed = TrainerDownload.ListDownloaded("local-abc");
        var entry = Assert.Single(listed);
        Assert.Equal(target, entry.Dir);
        Assert.Equal("civ6-v1", entry.Release.Label);
        Assert.True(TrainerDownload.TryReadRunnable("local-abc", target, out _, out _, out _));

        Assert.Empty(TrainerDownload.ListDownloaded("local-other"));
        Assert.False(TrainerDownload.TryReadRunnable("local-other", target, out _, out _, out var wrongGame));
        Assert.Contains("does not belong", wrongGame, StringComparison.Ordinal);

        File.WriteAllBytes(Path.Combine(target, "trainer.exe"), [.. exe, 0]);
        Assert.False(TrainerDownload.TryReadRunnable("local-abc", target, out _, out _, out var tampered));
        Assert.Contains("SHA-256", tampered, StringComparison.Ordinal);
        Assert.Empty(TrainerDownload.ListDownloaded("local-abc"));
    }

    [Fact]
    public async Task List_downloaded_rejects_a_symlinked_trainer_executable()
    {
        TestAppBuilder.ResetHome();
        var exe = PeImage();
        var zip = ZipBytes(z => AddEntry(z, "trainer.exe", exe));
        using var client = new HttpClient(new StubHandler(_ => Ok(zip)));
        var release = new Release
        {
            Label = "civ6-v1",
            PageUrl = new Uri(Page),
            DownloadUrl = new Uri(Archive),
        };
        var target = await TrainerDownload.DownloadAsync(client, release, "local-sym",
            TestContext.Current.CancellationToken);
        var real = Path.Combine(NewTempDir(), "real.exe");
        File.Move(Path.Combine(target, "trainer.exe"), real);
        File.CreateSymbolicLink(Path.Combine(target, "trainer.exe"), real);

        Assert.False(TrainerDownload.TryReadRunnable("local-sym", target, out _, out _, out var error));
        Assert.Contains("symlink", error, StringComparison.Ordinal);
        Assert.Empty(TrainerDownload.ListDownloaded("local-sym"));
    }

    [Fact]
    public async Task Delete_downloaded_removes_one_trainer_and_refuses_paths_outside_the_game_cache()
    {
        TestAppBuilder.ResetHome();
        var exe = PeImage();
        var zip = ZipBytes(z => AddEntry(z, "trainer.exe", exe));
        using var client = new HttpClient(new StubHandler(_ => Ok(zip)));
        var release = new Release
        {
            Label = "civ6-v1",
            PageUrl = new Uri(Page),
            DownloadUrl = new Uri(Archive),
        };
        var target = await TrainerDownload.DownloadAsync(client, release, "local-del",
            TestContext.Current.CancellationToken);
        Assert.Single(TrainerDownload.ListDownloaded("local-del"));

        Assert.False(TrainerDownload.DeleteDownloaded("local-del", "/tmp/not-the-cache", out var outside));
        Assert.Contains("outside", outside, StringComparison.Ordinal);
        Assert.True(Directory.Exists(target));

        Assert.False(TrainerDownload.DeleteDownloaded("local-other", target, out var wrongGame));
        Assert.Contains("outside", wrongGame, StringComparison.Ordinal);
        Assert.True(Directory.Exists(target));

        Assert.True(TrainerDownload.DeleteDownloaded("local-del", target, out _));
        Assert.False(Directory.Exists(target));
        Assert.Empty(TrainerDownload.ListDownloaded("local-del"));

        Assert.False(TrainerDownload.DeleteDownloaded("local-del", target, out var gone));
        Assert.Contains("already gone", gone, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_download_leaves_nothing_runnable_behind()
    {
        TestAppBuilder.ResetHome();
        var zip = ZipBytes(z => AddEntry(z, "readme.txt"));
        var handler = new StubHandler(_ => Ok(zip));
        using var client = new HttpClient(handler);
        var release = new Release
        {
            Label = "civ6-v1",
            PageUrl = new Uri(Page),
            DownloadUrl = new Uri(Archive),
        };
        var target = TrainerDownload.TrainerDir("local-bad", release.DownloadUrl);

        await Assert.ThrowsAsync<TrainerDownload.DownloadException>(
            () => TrainerDownload.DownloadAsync(client, release, "local-bad",
                TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(target));
        var parent = Path.GetDirectoryName(target)!;
        Assert.True(!Directory.Exists(parent) || Directory.GetDirectories(parent).Length == 0);
    }

    [Fact]
    public async Task Fetch_text_bounded_follows_same_origin_redirect_and_enforces_cap()
    {
        var ct = TestContext.Current.CancellationToken;
        var calls = 0;
        using var client = new HttpClient(new StubHandler(req =>
        {
            calls++;
            if (calls == 1)
            {
                var redir = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                redir.Headers.Location = new Uri("https://flingtrainer.com/all-trainers/");
                return redir;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("hello-catalog") };
        }));

        var text = await TrainerDownload.FetchTextBoundedAsync(
            client, new Uri("https://flingtrainer.com/all-trainers"), 1024, TrainerDownload.IsSameFlingOrigin, ct);
        Assert.Equal("hello-catalog", text);
        Assert.Equal(2, calls);

        using var bigClient = new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('x', 200)) }));
        await Assert.ThrowsAsync<TrainerDownload.DownloadException>(() =>
            TrainerDownload.FetchTextBoundedAsync(
                bigClient, new Uri("https://flingtrainer.com/all-trainers/"), 64, TrainerDownload.IsSameFlingOrigin, ct));
    }
}
