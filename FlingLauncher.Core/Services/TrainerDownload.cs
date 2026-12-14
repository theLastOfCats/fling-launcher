using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlingLauncher.Services;

/// <summary>One downloadable standalone ZIP from the file-list endpoint.</summary>
public sealed record Release
{
    public required string Label { get; init; }
    public required Uri PageUrl { get; init; }
    public required Uri DownloadUrl { get; init; }
}

/// <summary>Persisted release record (release.json) beside trainer.exe.</summary>
public sealed record ReleaseRecord
{
    [JsonPropertyName("label")] public required string Label { get; init; }
    [JsonPropertyName("page_url")] public required string PageUrl { get; init; }
    [JsonPropertyName("download_url")] public required string DownloadUrl { get; init; }
    [JsonPropertyName("game_key")] public required string GameKey { get; init; }
    [JsonPropertyName("sha256")] public required string Sha256 { get; init; }
}

/// <summary>Parses the file-list endpoint and downloads/validates the standalone ZIP.
/// Caps: HTML 4 MiB, file-list 256 KiB, payload 64 MiB, timeout 30 s, at most 5 redirects.</summary>
public static class TrainerDownload
{
    public const string Host = "flingtrainer.com";
    public const long MaxFileListBytes = 256 * 1024;
    public const long MaxPayloadBytes = 64 * 1024 * 1024;
    public const int MaxZipEntries = 128;
    public const int MaxRedirects = 5;
    public static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(30);
    public const string UserAgent = "FlingLauncher/0.1 (Linux; personal offline trainer organizer)";

    public sealed class DownloadException : Exception
    {
        /// <summary>FLiNG page to open for a manual download, or null for pure transport errors.</summary>
        public Uri? PageUrl { get; init; }
        public DownloadException(string message, Uri? pageUrl = null) : base(message) => PageUrl = pageUrl;
    }

    /// <summary>A strict HttpClient: no auto redirects (explicit policy), 30 s timeout.</summary>
    public static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = HttpTimeout,
        };
        return new HttpClient(handler) { Timeout = HttpTimeout };
    }

    // ---- File list ----

    /// <summary>Parses `get_trainer_file_list` output: newline-separated absolute URLs despite the
    /// JSON content type. Preserves publisher order; skips blanks and duplicates; no inference.</summary>
    public static List<Uri> ParseFileList(string body)
    {
        var urls = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.Trim('\r', ' ');
            if (line.Length == 0) continue;
            if (!Uri.TryCreate(line, UriKind.Absolute, out var uri)) continue;
            if (!seen.Add(uri.ToString())) continue;
            urls.Add(uri);
        }
        return urls;
    }

    /// <summary>Builds releases from a decoded file list, preserving publisher order. Accepts only
    /// exact-origin, queryless /wp-content/uploads/YYYY/MM/&lt;file&gt;.zip with a safe nonempty basename;
    /// ignores .rar and WeMod/Wand/Auto-Updating rows. First supported row is `Latest listed`.</summary>
    public static List<Release> BuildReleases(IEnumerable<Uri> urls, Uri pageUrl)
    {
        var releases = new List<Release>();
        foreach (var url in urls)
        {
            if (!TryAcceptArchiveUrl(url, out var label)) continue;
            releases.Add(new Release { Label = label!, PageUrl = pageUrl, DownloadUrl = url });
        }
        return releases;
    }

    /// <summary>Archive URL gate: exact https origin, no query/userinfo/port, path
    /// /wp-content/uploads/YYYY/MM/&lt;basename&gt;.zip, safe nonempty basename.</summary>
    public static bool TryAcceptArchiveUrl(Uri url, out string? label)
    {
        label = null;
        if (url.Scheme != "https" || !url.Host.Equals(Host, StringComparison.OrdinalIgnoreCase)) return false;
        if (url.Query.Length > 0 || url.UserInfo.Length > 0 || url.Port != 443) return false;
        var segments = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // /wp-content/uploads/YYYY/MM/<basename>.zip
        if (segments.Length != 5) return false;
        if (segments[0] != "wp-content" || segments[1] != "uploads") return false;
        var year = segments[2]; var month = segments[3]; var file = segments[4];
        if (year.Length != 4 || !year.All(char.IsAsciiDigit)) return false;
        if (month.Length != 2 || !month.All(char.IsAsciiDigit)) return false;
        if (!file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return false;
        var base0 = file[..^4];
        if (base0.Length == 0) return false;
        if (base0.Contains('/') || base0.Contains('\\') || base0 == "." || base0 == "..") return false;
        if (base0.IndexOfAny(['\u0000']) >= 0) return false;
        var decoded = Uri.UnescapeDataString(base0);
        if (decoded.Length == 0 || decoded != base0) return false;
        // Ignore unsupported trainer families by name.
        var lower = base0.ToLowerInvariant();
        if (lower.Contains("wemod") || lower.Contains("wand") || lower.Contains("auto-updating")) return false;
        label = decoded;
        return true;
    }

    // ---- Download + validate ----

    /// <summary>Download directory: $XDG_DATA_HOME/fling-launcher/trainers/&lt;gameKey&gt;/&lt;sha256(download_url)&gt;/.</summary>
    public static string TrainerDir(string gameKey, Uri downloadUrl)
    {
        var urlHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(downloadUrl.ToString()))).ToLowerInvariant();
        return Path.Combine(Library.DataDir, "trainers", gameKey, urlHash);
    }

    /// <summary>A completed cached download: directory, persisted record and its Release view.</summary>
    public sealed record DownloadedTrainer(string Dir, ReleaseRecord Record, Release Release);

    public static string TrainersRoot(string gameKey) => Path.Combine(Library.DataDir, "trainers", gameKey);

    /// <summary>Atomically removes one cached trainer directory for this game. Refuses paths outside
    /// the game's trainer root and symlinked directories.</summary>
    public static bool DeleteDownloaded(string gameKey, string trainerDir, out string error)
    {
        error = "";
        try
        {
            var root = Path.GetFullPath(TrainersRoot(gameKey)).TrimEnd(Path.DirectorySeparatorChar);
            var target = Path.GetFullPath(trainerDir).TrimEnd(Path.DirectorySeparatorChar);
            if (!string.Equals(Path.GetDirectoryName(target), root, StringComparison.Ordinal))
            {
                error = "Refusing to delete outside this game's trainer cache.";
                return false;
            }
            if (!Directory.Exists(target))
            {
                error = "Trainer directory is already gone.";
                return false;
            }
            if (new DirectoryInfo(target).LinkTarget is not null)
            {
                error = "Refusing to delete a symlinked trainer directory.";
                return false;
            }
            Directory.Delete(target, recursive: true);
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            return false;
        }
    }

    /// <summary>Lists this game's cached trainers whose record, game binding, directory key and
    /// executable hash all verify. Unreadable or incomplete records are skipped.</summary>
    public static IReadOnlyList<DownloadedTrainer> ListDownloaded(string gameKey)
    {
        var root = TrainersRoot(gameKey);
        if (!Directory.Exists(root)) return [];
        var result = new List<DownloadedTrainer>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            if (TryReadRunnable(gameKey, dir, out var record, out var release, out _))
                result.Add(new DownloadedTrainer(dir, record!, release!));
        }
        return result
            .OrderBy(d => d.Record.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Dir, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Rechecks a cached trainer for explicit launch: regular trainer.exe, matching SHA-256,
    /// release.json game key and directory key derived from the download URL.</summary>
    public static bool TryReadRunnable(string gameKey, string trainerDir, out ReleaseRecord? record,
        out Release? release, out string error)
    {
        record = null;
        release = null;
        error = "";
        try
        {
            var exe = Path.Combine(trainerDir, "trainer.exe");
            var json = Path.Combine(trainerDir, "release.json");
            if (!File.Exists(exe) || !File.Exists(json))
            {
                error = "Trainer files are missing; download the release again.";
                return false;
            }
            // Regular file only: never launch through a symlink planted in the cache.
            if (new FileInfo(exe).LinkTarget is not null)
            {
                error = "trainer.exe is a symlink; refusing to run it.";
                return false;
            }
            var parsed = JsonSerializer.Deserialize(File.ReadAllText(json), FlingJsonContext.Default.ReleaseRecord);
            if (parsed is null || parsed.GameKey != gameKey)
            {
                error = "Cached trainer record does not belong to this game.";
                return false;
            }
            if (!Uri.TryCreate(parsed.DownloadUrl, UriKind.Absolute, out var downloadUrl)
                || !TryAcceptArchiveUrl(downloadUrl, out _)
                || !FlingCatalog.TryAcceptTrainerUrl(parsed.PageUrl, out var pageUrl, out _))
            {
                error = "Cached trainer record has invalid URLs.";
                return false;
            }
            if (!Path.GetFullPath(trainerDir).Equals(Path.GetFullPath(TrainerDir(gameKey, downloadUrl)),
                    StringComparison.Ordinal))
            {
                error = "Cached trainer directory does not match its download URL.";
                return false;
            }
            if (parsed.Sha256 is not { Length: 64 })
            {
                error = "Cached trainer record has no valid SHA-256.";
                return false;
            }
            using var stream = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            if (hash != parsed.Sha256)
            {
                error = "trainer.exe does not match its stored SHA-256; refusing to run it.";
                return false;
            }
            record = parsed;
            release = new Release { Label = parsed.Label, PageUrl = pageUrl!, DownloadUrl = downloadUrl };
            return true;
        }
        catch (Exception e)
        {
            error = $"Could not verify cached trainer: {e.Message}";
            return false;
        }
    }

    /// <summary>A completed download: regular trainer.exe + release.json with matching hashes.</summary>
    public static bool IsCachedComplete(string trainerDir)
    {
        try
        {
            var exe = Path.Combine(trainerDir, "trainer.exe");
            var json = Path.Combine(trainerDir, "release.json");
            if (!File.Exists(exe) || !File.Exists(json)) return false;
            if (new FileInfo(exe).LinkTarget is not null) return false;
            var record = JsonSerializer.Deserialize(File.ReadAllText(json), FlingJsonContext.Default.ReleaseRecord);
            if (record?.Sha256 is not { Length: 64 }) return false;
            using var stream = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!stream.CanRead) return false;
            var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            return hash == record.Sha256;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Fetches a UTF-8 text endpoint (catalogue HTML or file-list) with the strict
    /// redirect policy and bounded streaming cap. Never buffers unbounded responses.</summary>
    public static async Task<string> FetchTextBoundedAsync(HttpClient client, Uri url, long maxBytes,
        Func<Uri, bool> allowRedirect, CancellationToken cancellation = default)
    {
        var current = url;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
                    .ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellation.IsCancellationRequested)
            {
                throw new DownloadException($"Request failed: {e.Message}");
            }
            using (response)
            {
                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    var location = response.Headers.Location
                        ?? throw new DownloadException($"Redirect {hop + 1} without a Location header.");
                    if (hop == MaxRedirects)
                        throw new DownloadException($"Too many redirects (more than {MaxRedirects}).");
                    current = ResolveRedirect(current, location);
                    if (!allowRedirect(current))
                        throw new DownloadException($"Redirected to an unexpected URL: {current}.");
                    continue;
                }
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    or HttpStatusCode.TooManyRequests)
                    throw new DownloadException($"Site refused the request: HTTP {(int)response.StatusCode} {response.StatusCode}.");
                if (!response.IsSuccessStatusCode)
                    throw new DownloadException($"Request failed: HTTP {(int)response.StatusCode} {response.StatusCode}.");
                var length = response.Content.Headers.ContentLength;
                if (length is > 0 && length.Value > maxBytes)
                    throw new DownloadException($"Response too large: {length.Value:N0} bytes (cap {maxBytes:N0}).");
                await using var content = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
                using var mem = new MemoryStream();
                await ZipValidation.StreamBoundedAsync(content, mem, maxBytes, cancellation).ConfigureAwait(false);
                return Encoding.UTF8.GetString(mem.GetBuffer(), 0, (int)mem.Length);
            }
        }
        throw new DownloadException("Unreachable redirect state.");
    }

    public static bool IsSameFlingOrigin(Uri uri) =>
        uri.Scheme == "https"
        && uri.Host.Equals(Host, StringComparison.OrdinalIgnoreCase)
        && uri.Port == 443
        && uri.UserInfo.Length == 0;

    /// <summary>Downloads, validates and publishes a trainer into its game-scoped directory. Stages in a
    /// private temp dir under the same parent and atomically renames after verification. Any failure
    /// publishes nothing. Returns the final trainer directory.</summary>
    public static async Task<string> DownloadAsync(HttpClient client, Release release, string gameKey,
        CancellationToken cancellation = default)
    {
        var target = TrainerDir(gameKey, release.DownloadUrl);
        if (IsCachedComplete(target)) return target;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var staging = target + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(staging);
            var exePath = await FetchAndValidateAsync(client, release.DownloadUrl, Path.Combine(staging, "trainer.exe"), cancellation)
                .ConfigureAwait(false);
            var bytes = await File.ReadAllBytesAsync(exePath, cancellation).ConfigureAwait(false);
            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var record = new ReleaseRecord
            {
                Label = release.Label,
                PageUrl = release.PageUrl.ToString(),
                DownloadUrl = release.DownloadUrl.ToString(),
                GameKey = gameKey,
                Sha256 = sha,
            };
            await File.WriteAllTextAsync(Path.Combine(staging, "release.json"),
                JsonSerializer.Serialize(record, FlingJsonContext.Default.ReleaseRecord), cancellation)
                .ConfigureAwait(false);
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(staging, target);
            return target;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    /// <summary>Fetches an archive through the redirect policy, validates the ZIP, streams the single
    /// .exe to `destPath`, and verifies its PE shape. Throws DownloadException on any gate failure.</summary>
    public static async Task<string> FetchAndValidateAsync(HttpClient client, Uri url, string destPath,
        CancellationToken cancellation = default)
    {
        var current = url;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
                    .ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellation.IsCancellationRequested)
            {
                throw new DownloadException($"Download failed: {e.Message}");
            }
            using (response)
            {
                // Redirects: keep the archive-path gate on every hop; reject other redirect statuses silently absent.
                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    var location = response.Headers.Location;
                    if (location == null)
                        throw new DownloadException($"Redirect {hop + 1} without a Location header.", pageUrl: null);
                    if (hop == MaxRedirects)
                        throw new DownloadException($"Too many redirects (more than {MaxRedirects}).");
                    current = ResolveRedirect(current, location);
                    if (!IsValidArchiveRedirect(current))
                        throw new DownloadException($"Redirected to a non-archive URL: {current}.");
                    continue;
                }
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    or HttpStatusCode.TooManyRequests)
                    throw new DownloadException($"Site refused the download: HTTP {(int)response.StatusCode} {response.StatusCode}. Open the FLiNG page to download manually.");
                if (!response.IsSuccessStatusCode)
                    throw new DownloadException($"Download failed: HTTP {(int)response.StatusCode} {response.StatusCode}.");
                var length = response.Content.Headers.ContentLength;
                if (length is > MaxPayloadBytes)
                    throw new DownloadException($"Payload too large: {length.Value:N0} bytes (cap {MaxPayloadBytes:N0}).");
                // Stream the archive to a staging file (bounded), validate it, then extract the
                // single .exe to destPath — reading the entry to EOF verifies its CRC.
                var stagingZip = destPath + ".zip";
                try
                {
                    await using (var content = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false))
                    {
                        await using var output = File.Create(stagingZip);
                        await ZipValidation.StreamBoundedAsync(content, output, MaxPayloadBytes, cancellation).ConfigureAwait(false);
                    }
                    ZipValidation.ExtractSingleExecutable(stagingZip, destPath);
                    return destPath;
                }
                finally
                {
                    try { if (File.Exists(stagingZip)) File.Delete(stagingZip); } catch { }
                }
            }
        }
        throw new DownloadException("Unreachable redirect state.");
    }

    static Uri ResolveRedirect(Uri current, Uri location)
    {
        // TLS downgrade / origin change are handled by the archive gate afterwards.
        return new Uri(current, location);
    }

    static bool IsValidArchiveRedirect(Uri candidate)
    {
        // The archive shape on redirects: still a standalone trainer ZIP URL. We accept the same
        // strict archive gate (wp-content uploads shape) because FLiNG re-hosts files there.
        return TryAcceptArchiveUrl(candidate, out _);
    }

    // ---- Validation of the ZIP and the PE inside it ----

    /// <summary>Formats/entry gates: ≤128 entries, no encryption, no unsafe names, no symlinks/specials,
    /// exactly one case-insensitive .exe, which is streamed and CRC-verified by reading it to EOF.</summary>
    public static class ZipValidation
    {
        /// <summary>Validates an already-downloaded archive file in place; throws on any violation.
        /// Returns the archive's single .exe entry name.</summary>
        public static string ValidateExecutableZip(string zipPath)
        {
            ZipArchive archive;
            try
            {
                archive = new ZipArchive(File.OpenRead(zipPath), ZipArchiveMode.Read);
            }
            catch (InvalidDataException e)
            {
                throw new DownloadException($"Downloaded file is not a valid ZIP archive: {e.Message}");
            }
            using (archive)
            {
                var entries = archive.Entries;
                if (entries.Count == 0) throw new DownloadException("ZIP holds no entries.");
                if (entries.Count > MaxZipEntries)
                    throw new DownloadException($"ZIP holds {entries.Count} entries (cap {MaxZipEntries}).");
                string? exeEntry = null;
                foreach (var entry in entries)
                {
                    var name = entry.FullName;
                    if (entry.IsEncrypted)
                        throw new DownloadException($"ZIP entry is encrypted: '{name}'.");
                    if (name.Contains('\\'))
                        throw new DownloadException($"ZIP entry uses backslash in name: '{name}'.");
                    if (name.Contains("..", StringComparison.Ordinal) && NameEscapes(name))
                        throw new DownloadException($"ZIP entry escapes the archive root: '{name}'.");
                    if (Path.IsPathRooted(name))
                        throw new DownloadException($"ZIP entry is rooted: '{name}'.");
                    // Unix mode bits live in the high 16 bits; mask S_IFMT (0xF000). Regular file is
                    // 0x8000, directory 0x4000, symlink 0xA000, and 0 means no mode was stored (accepted).
                    var fmt = (uint)(entry.ExternalAttributes >> 16) & 0xF000u;
                    var isEmptyDir = fmt == 0x4000u && name.EndsWith('/') && entry.Length == 0;
                    if (fmt != 0 && fmt != 0x8000u && !isEmptyDir)
                        throw new DownloadException($"ZIP entry is not a regular file: '{name}'.");
                    if (entry.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        if (exeEntry != null)
                            throw new DownloadException($"ZIP holds several .exe entries: '{exeEntry}' and '{name}'.");
                        exeEntry = entry.FullName;
                    }
                }
                if (exeEntry is null) throw new DownloadException("ZIP holds no .exe entry.");
                return exeEntry;
            }
        }

        static bool NameEscapes(string name)
        {
            foreach (var part in name.Split('/'))
                if (part == "..") return true;
            return false;
        }

        /// <summary>Validates the archive, streams its single .exe to destPath (reading to EOF
        /// verifies the entry's CRC), then validates the extracted PE header in place.</summary>
        public static void ExtractSingleExecutable(string zipPath, string destPath)
        {
            var exeEntryName = ValidateExecutableZip(zipPath);
            try
            {
                using var archive = new ZipArchive(File.OpenRead(zipPath), ZipArchiveMode.Read);
                var entry = archive.GetEntry(exeEntryName)
                    ?? throw new DownloadException("Trainer EXE vanished from the archive.");
                if (entry.Length > MaxPayloadBytes)
                    throw new DownloadException($"Trainer EXE too large: {entry.Length:N0} bytes.");
                using (var src = entry.Open())
                using (var dst = File.Create(destPath))
                {
                    // Copy to EOF: the ZipArchive deflate reader throws InvalidDataException on CRC mismatch.
                    var buffer = new byte[81920];
                    long total = 0;
                    int read;
                    while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        total += read;
                        if (total > MaxPayloadBytes)
                            throw new DownloadException($"Trainer EXE exceeds the {MaxPayloadBytes:N0}-byte cap.");
                        dst.Write(buffer, 0, read);
                    }
                }
            }
            catch (InvalidDataException e)
            {
                throw new DownloadException($"ZIP archive failed integrity check: {e.Message}");
            }
            ValidatePeFile(destPath);
        }

        /// <summary>PE gates on the extracted file: MZ, PE\0\0 at the DOS e_lfanew offset,
        /// executable image (not DLL), x86/x64 machine. Format identification, not malware trust.</summary>
        public static void ValidatePeFile(string path)
        {
            using var stream = File.OpenRead(path);
            var header = new byte[4096];
            int readTotal = 0, read;
            while (readTotal < header.Length && (read = stream.Read(header, readTotal, header.Length - readTotal)) > 0)
                readTotal += read;
            if (readTotal < 64) throw new DownloadException("Trainer EXE too small to be a Windows image.");
            if (header[0] != (byte)'M' || header[1] != (byte)'Z')
                throw new DownloadException("Trainer EXE lacks the MZ DOS signature.");
            var peOffset = MemoryMarshal.Read<int>(header.AsSpan(0x3C, 4));
            if (peOffset < 0 || peOffset > readTotal - 24) throw new DownloadException("Trainer EXE has an out-of-range PE offset.");
            if (header[peOffset] != (byte)'P' || header[peOffset + 1] != (byte)'E'
                || header[peOffset + 2] != 0 || header[peOffset + 3] != 0)
                throw new DownloadException("Trainer EXE lacks the PE\\0\\0 signature.");
            var machine = MemoryMarshal.Read<ushort>(header.AsSpan(peOffset + 4, 2));
            const ushort machineX64 = 0x8664, machineX86 = 0x014C;
            if (machine is not (machineX64 or machineX86))
                throw new DownloadException($"Trainer EXE targets an unsupported CPU: 0x{machine:X4}.");
            var characteristics = MemoryMarshal.Read<ushort>(header.AsSpan(peOffset + 22, 2));
            // 0x0002 = IMAGE_FILE_EXECUTABLE (0x0001 is RELOCS_STRIPPED); 0x2000 = IMAGE_FILE_DLL.
            const ushort fileImage = 0x0002, fileDll = 0x2000;
            if ((characteristics & fileImage) == 0)
                throw new DownloadException("Trainer EXE is not an executable image.");
            if ((characteristics & fileDll) != 0)
                throw new DownloadException("Trainer EXE is a DLL, not a standalone executable.");
        }

        public static async Task StreamBoundedAsync(Stream source, Stream destination, long cap, CancellationToken cancellation)
        {
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > cap) throw new DownloadException($"Payload exceeds the {cap:N0}-byte cap.");
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
            }
        }
    }
}
