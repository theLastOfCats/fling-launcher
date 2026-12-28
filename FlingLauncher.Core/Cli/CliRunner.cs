using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using FlingLauncher.Linux;
using FlingLauncher.Services;
using FlingLauncher.Windows;

namespace FlingLauncher.Cli;

// ---- Source-generated JSON DTOs (100% NativeAOT-safe) ----

public sealed record CliErrorResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("error")] string Error);

public sealed record CliVersionResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("version")] string Version);

public sealed record CliGameSummary(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("app_id")] uint? AppId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("has_trainer")] bool HasTrainer,
    [property: JsonPropertyName("prefix_ready")] bool PrefixReady,
    [property: JsonPropertyName("running")] bool Running);

public sealed record CliGamesResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("games")] List<CliGameSummary> Games,
    [property: JsonPropertyName("warnings")] List<string> Warnings);

public sealed record CliPrefixInfo(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("proton_dir")] string ProtonDir,
    [property: JsonPropertyName("ready")] bool Ready,
    [property: JsonPropertyName("unknown")] bool Unknown,
    [property: JsonPropertyName("dotnet_ready")] bool DotNetReady,
    [property: JsonPropertyName("vc_ready")] bool VcReady,
    [property: JsonPropertyName("missing")] List<string> Missing,
    [property: JsonPropertyName("unknown_reason")] string? UnknownReason);

public sealed record CliDownloadedItem(
    [property: JsonPropertyName("dir")] string Dir,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("page_url")] string PageUrl,
    [property: JsonPropertyName("download_url")] string DownloadUrl,
    [property: JsonPropertyName("sha256")] string Sha256);

public sealed record CliStatusResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("app_id")] uint AppId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("install_dir")] string InstallDir,
    [property: JsonPropertyName("running")] bool Running,
    [property: JsonPropertyName("wineserver_pid")] int? WineserverPid,
    [property: JsonPropertyName("prefix")] CliPrefixInfo Prefix,
    [property: JsonPropertyName("downloaded")] List<CliDownloadedItem> Downloaded);

public sealed record CliCatalogMatch(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("slug")] string Slug,
    [property: JsonPropertyName("page_url")] string PageUrl);

public sealed record CliSearchResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("query")] string Query,
    [property: JsonPropertyName("matches")] List<CliCatalogMatch> Matches);

public sealed record CliReleaseItem(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("page_url")] string PageUrl,
    [property: JsonPropertyName("download_url")] string DownloadUrl);

public sealed record CliReleasesResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("slug")] string Slug,
    [property: JsonPropertyName("releases")] List<CliReleaseItem> Releases);

public sealed record CliDownloadResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("dir")] string Dir,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("sha256")] string Sha256);

public sealed record CliRunResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("pid")] int Pid,
    [property: JsonPropertyName("trainer_exe")] string TrainerExe,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("prefix")] string Prefix);

public sealed record CliDeleteResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("deleted")] string Deleted);

/// <summary>Headless JSON CLI interface sharing all core services and safety gates with the desktop UI.
/// Designed for SteamOS / Decky Loader integration and scripting; never initializes Avalonia or X11.</summary>
public static class CliRunner
{
    public static string AppVersion { get; } = ResolveAppVersion();

    private static string ResolveAppVersion()
    {
        var raw = (Assembly.GetEntryAssembly() ?? typeof(CliRunner).Assembly)
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(raw))
            return "0.3.1";
        var plus = raw.IndexOf('+');
        return plus > 0 ? raw[..plus] : raw;
    }

    public static int Run(string[] args, TextWriter? stdout = null, HttpClient? httpClient = null) =>
        RunAsync(args, stdout ?? Console.Out, httpClient).GetAwaiter().GetResult();

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, HttpClient? httpClient = null)
    {
        if (args.Length == 0)
            return WriteError(stdout, "Missing CLI command. Supported: version, games, status, search, releases, download, run, delete.");

        var command = args[0].ToLowerInvariant();
        var options = ParseOptions(args.Skip(1).ToArray());

        try
        {
            return command switch
            {
                "version" => WriteOk(stdout, new CliVersionResponse(true, AppVersion), FlingJsonContext.Default.CliVersionResponse),
                "games" => HandleGames(stdout),
                "status" => HandleStatus(stdout, options),
                "search" => await HandleSearchAsync(stdout, options, httpClient).ConfigureAwait(false),
                "releases" => await HandleReleasesAsync(stdout, options, httpClient).ConfigureAwait(false),
                "download" => await HandleDownloadAsync(stdout, options, httpClient).ConfigureAwait(false),
                "run" => HandleRun(stdout, options),
                "delete" => HandleDelete(stdout, options),
                _ => WriteError(stdout, $"Unknown CLI command '{command}'. Supported: version, games, status, search, releases, download, run, delete."),
            };
        }
        catch (Exception e) when (e is TrainerDownload.DownloadException or FlingCatalog.CatalogFormatException
            or RunningTargetResolver.ResolutionException or Library.LibraryReadException
            or InvalidOperationException or IOException or ArgumentException)
        {
            return WriteError(stdout, e.Message);
        }
    }

    static int HandleGames(TextWriter stdout)
    {
        var steamRoot = SteamDiscovery.DefaultSteamRoot();
        var steam = SteamDiscovery.Discover(steamRoot);
        var faugus = FaugusImport.ReadRows();
        LibraryStore store;
        var warnings = new List<string>(steam.Warnings);
        if (faugus?.Warnings is { Count: > 0 } fw) warnings.AddRange(fw);
        try { store = Library.Load(); }
        catch (Library.LibraryReadException e)
        {
            warnings.Add(e.Message);
            store = new LibraryStore();
        }

        var list = new List<CliGameSummary>();
        foreach (var game in steam.Games.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.AppId))
        {
            var key = new GameId.Steam(game.AppId).DiskKey;
            var hasTrainer = TrainerDownload.ListDownloaded(key).Count > 0;
            var prefixReady = OperatingSystem.IsWindows()
                ? WindowsPlatform.ReadWindowsRuntimeStatus().Ready
                : ProtonRuntime.ReadRuntimeStatus(game.WinePrefix).Ready;
            var running = TryResolveSteam(game) is not null;
            list.Add(new CliGameSummary(key, "Steam", game.AppId, game.Name, hasTrainer, prefixReady, running));
        }
        foreach (var game in store.LocalGames.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Id))
        {
            var key = new GameId.Local(game.Id).DiskKey;
            var profile = store.Profiles.FirstOrDefault(p => p.Id == game.ProfileId);
            var hasTrainer = TrainerDownload.ListDownloaded(key).Count > 0;
            var prefixReady = OperatingSystem.IsWindows()
                ? WindowsPlatform.ReadWindowsRuntimeStatus().Ready
                : (profile is not null && ProtonRuntime.ReadRuntimeStatus(profile.PrefixRoot).Ready);
            var running = OperatingSystem.IsWindows()
                ? TryResolveWindowsLocal(game) is not null
                : (profile is not null && TryResolveLocal(game, profile) is not null);
            list.Add(new CliGameSummary(key, "Local", null, game.Name, hasTrainer, prefixReady, running));
        }

        return WriteOk(stdout, new CliGamesResponse(true, list, warnings), FlingJsonContext.Default.CliGamesResponse);
    }

    static int HandleStatus(TextWriter stdout, Dictionary<string, string> options)
    {
        if (!TryGetAppId(options, out var appId, out var err)) return WriteError(stdout, err);
        var game = FindSteamGame(appId);
        if (game is null) return WriteError(stdout, $"Steam AppID {appId} is not installed in discovered Steam libraries.");

        var key = new GameId.Steam(appId).DiskKey;
        var runtime = OperatingSystem.IsWindows()
            ? WindowsPlatform.ReadWindowsRuntimeStatus()
            : ProtonRuntime.ReadRuntimeStatus(game.WinePrefix);
        var protonDir = OperatingSystem.IsWindows()
            ? ""
            : (PrefixPreparer.ProtonDirFromConfigInfo(game.CompatData) ?? "");
        var target = TryResolveSteam(game);
        var downloaded = TrainerDownload.ListDownloaded(key)
            .Select(d => new CliDownloadedItem(d.Dir, d.Record.Label, d.Record.PageUrl, d.Record.DownloadUrl, d.Record.Sha256))
            .ToList();

        var response = new CliStatusResponse(
            Ok: true,
            Key: key,
            AppId: game.AppId,
            Name: game.Name,
            InstallDir: game.InstallDir,
            Running: target is not null,
            WineserverPid: target?.WineserverPid,
            Prefix: new CliPrefixInfo(
                Path: OperatingSystem.IsWindows() ? "Windows (native)" : game.WinePrefix,
                ProtonDir: protonDir,
                Ready: runtime.Ready,
                Unknown: runtime.Unknown,
                DotNetReady: runtime.DotNetReady,
                VcReady: runtime.VcReady,
                Missing: [.. runtime.Missing],
                UnknownReason: runtime.UnknownReason),
            Downloaded: downloaded);
        return WriteOk(stdout, response, FlingJsonContext.Default.CliStatusResponse);
    }

    static async Task<int> HandleSearchAsync(TextWriter stdout, Dictionary<string, string> options, HttpClient? injected)
    {
        options.TryGetValue("query", out var query);
        if (string.IsNullOrWhiteSpace(query) && TryGetAppId(options, out var appId, out _))
        {
            var game = FindSteamGame(appId);
            if (game is not null) query = game.Name;
        }
        if (string.IsNullOrWhiteSpace(query))
            return WriteError(stdout, "Provide --query <text> or --appid <steamAppId>.");

        var ownsClient = injected is null;
        var client = injected ?? TrainerDownload.CreateClient();
        try
        {
            var html = await TrainerDownload.FetchTextBoundedAsync(
                client,
                new Uri(FlingCatalog.AllTrainersUrl),
                FlingCatalog.MaxHtmlBytes,
                TrainerDownload.IsSameFlingOrigin).ConfigureAwait(false);
            var entries = FlingCatalog.ParseIndex(html);
            var matches = FlingCatalog.Search(entries, query)
                .Select(e => new CliCatalogMatch(e.Title, e.Slug, e.PageUrl.ToString()))
                .ToList();
            return WriteOk(stdout, new CliSearchResponse(true, query, matches), FlingJsonContext.Default.CliSearchResponse);
        }
        finally
        {
            if (ownsClient) client.Dispose();
        }
    }

    static async Task<int> HandleReleasesAsync(TextWriter stdout, Dictionary<string, string> options, HttpClient? injected)
    {
        if (!options.TryGetValue("slug", out var slug) || !FlingCatalog.IsValidSlug(slug))
            return WriteError(stdout, "Provide a valid FLiNG trainer --slug <slug>.");

        var pageUrl = new Uri($"https://{FlingCatalog.Host}/trainer/{slug}/");
        var listUrl = new Uri($"https://{FlingCatalog.Host}/wp-json/get_trainer_file_list/{slug}");

        var ownsClient = injected is null;
        var client = injected ?? TrainerDownload.CreateClient();
        try
        {
            var body = await TrainerDownload.FetchTextBoundedAsync(
                client,
                listUrl,
                TrainerDownload.MaxFileListBytes,
                TrainerDownload.IsSameFlingOrigin).ConfigureAwait(false);
            var releases = TrainerDownload.BuildReleases(TrainerDownload.ParseFileList(body), pageUrl)
                .Select(r => new CliReleaseItem(r.Label, r.PageUrl.ToString(), r.DownloadUrl.ToString()))
                .ToList();
            return WriteOk(stdout, new CliReleasesResponse(true, slug, releases), FlingJsonContext.Default.CliReleasesResponse);
        }
        finally
        {
            if (ownsClient) client.Dispose();
        }
    }

    static async Task<int> HandleDownloadAsync(TextWriter stdout, Dictionary<string, string> options, HttpClient? injected)
    {
        if (!TryGetAppId(options, out var appId, out var err)) return WriteError(stdout, err);
        if (!options.TryGetValue("url", out var rawUrl) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var downloadUrl)
            || !TrainerDownload.TryAcceptArchiveUrl(downloadUrl, out var defaultLabel))
            return WriteError(stdout, "Provide a valid FLiNG archive --url https://flingtrainer.com/wp-content/uploads/YYYY/MM/<file>.zip.");
        if (!options.TryGetValue("page", out var rawPage) || !FlingCatalog.TryAcceptTrainerUrl(rawPage, out var pageUrl, out _))
            return WriteError(stdout, "Provide a valid FLiNG page --page https://flingtrainer.com/trainer/<slug>/.");
        var label = options.TryGetValue("label", out var customLabel) && !string.IsNullOrWhiteSpace(customLabel)
            ? customLabel.Trim()
            : defaultLabel!;

        var gameKey = new GameId.Steam(appId).DiskKey;
        var release = new Release { Label = label, PageUrl = pageUrl!, DownloadUrl = downloadUrl };

        var ownsClient = injected is null;
        var client = injected ?? TrainerDownload.CreateClient();
        try
        {
            var dir = await TrainerDownload.DownloadAsync(client, release, gameKey).ConfigureAwait(false);
            if (!TrainerDownload.TryReadRunnable(gameKey, dir, out var record, out _, out var readErr))
                return WriteError(stdout, readErr);
            return WriteOk(stdout,
                new CliDownloadResponse(true, dir, record!.Label, record.Sha256),
                FlingJsonContext.Default.CliDownloadResponse);
        }
        finally
        {
            if (ownsClient) client.Dispose();
        }
    }

    static int HandleRun(TextWriter stdout, Dictionary<string, string> options)
    {
        if (!options.ContainsKey("confirm"))
            return WriteError(stdout, "Explicit user confirmation is required before running a trainer; pass --confirm after showing target details.");
        if (!TryGetAppId(options, out var appId, out var err)) return WriteError(stdout, err);
        var game = FindSteamGame(appId);
        if (game is null) return WriteError(stdout, $"Steam AppID {appId} is not installed in discovered Steam libraries.");

        var gameKey = new GameId.Steam(appId).DiskKey;
        string trainerDir;
        if (options.TryGetValue("dir", out var explicitDir) && !string.IsNullOrWhiteSpace(explicitDir))
        {
            trainerDir = explicitDir;
        }
        else
        {
            var downloaded = TrainerDownload.ListDownloaded(gameKey);
            if (downloaded.Count == 0)
                return WriteError(stdout, "No verified downloaded trainer found for this game.");
            trainerDir = downloaded[0].Dir;
        }

        RowTarget WrapResolve()
        {
            try
            {
                var target = OperatingSystem.IsWindows()
                    ? RunningTargetResolver.ResolveWindowsSteam(game)
                    : RunningTargetResolver.ResolveSteam(game);
                return new RowTarget(true, "", target, game, null, game.InstallDir);
            }
            catch (RunningTargetResolver.ResolutionException e)
            {
                return new RowTarget(false, e.Message, null, null, null, null);
            }
        }

        // Same gate chain as the shells (TrainerDispatch): the --confirm flag above is the
        // already-given confirmation, so Begin is followed straight by Commit.
        var (prepared, beginFailure) = TrainerDispatch.Begin(gameKey, trainerDir, WrapResolve);
        if (beginFailure is not null)
            return WriteDispatchError(stdout, beginFailure);

        var steamRoot = SteamDiscovery.DefaultSteamRoot() ?? game.SteamRoot;
        var outcome = TrainerDispatch.Commit(prepared!, WrapResolve,
            rechecked => OperatingSystem.IsWindows()
                ? GameLaunch.WindowsTrainerCommand(prepared!.TrainerExe,
                    rechecked.GameCwd ?? rechecked.Target!.PrefixCanonical)
                : GameLaunch.SteamTrainerCommand(prepared!.TrainerExe, game, rechecked.Target!, steamRoot),
            spec =>
            {
                using var process = Process.Start(spec.ToStartInfo())
                    ?? throw new InvalidOperationException($"Could not start '{spec.Executable}'.");
                return process.Id;
            });
        if (!outcome.Ok)
            return WriteDispatchError(stdout, outcome);

        return WriteOk(stdout,
            new CliRunResponse(true, outcome.ProcessId, prepared!.TrainerExe,
                outcome.Record!.Label, outcome.PrefixCanonical!),
            FlingJsonContext.Default.CliRunResponse);
    }

    static int WriteDispatchError(TextWriter stdout, DispatchOutcome failure) =>
        WriteError(stdout, failure.Kind switch
        {
            DispatchFailure.TrainerNotRunnable => failure.Detail ?? "Cached trainer is not runnable.",
            DispatchFailure.ResolveFailed => string.IsNullOrEmpty(failure.Detail)
                ? "No live Steam session found for this game; start the game first."
                : failure.Detail,
            DispatchFailure.RuntimeUnknown => failure.Detail ?? "Registry unreadable; cannot verify runtimes.",
            DispatchFailure.RuntimeMissing => OperatingSystem.IsWindows()
                ? $"System is missing {string.Join(", ", failure.Missing ?? [])}."
                : $"Prefix is missing {string.Join(", ", failure.Missing ?? [])}. Prepare the prefix first.",
            DispatchFailure.SessionChanged =>
                "The live session changed before dispatch; nothing was started.",
            _ => failure.Detail ?? "Dispatch failed.",
        });

    static int HandleDelete(TextWriter stdout, Dictionary<string, string> options)
    {
        if (!TryGetAppId(options, out var appId, out var err)) return WriteError(stdout, err);
        if (!options.TryGetValue("dir", out var dir) || string.IsNullOrWhiteSpace(dir))
            return WriteError(stdout, "Provide --dir <trainerDir> to delete.");
        var gameKey = new GameId.Steam(appId).DiskKey;
        if (!TrainerDownload.DeleteDownloaded(gameKey, dir, out var delErr))
            return WriteError(stdout, delErr);
        return WriteOk(stdout, new CliDeleteResponse(true, dir), FlingJsonContext.Default.CliDeleteResponse);
    }

    static SteamGame? FindSteamGame(uint appId)
    {
        var scan = SteamDiscovery.Discover(SteamDiscovery.DefaultSteamRoot());
        return scan.Games.FirstOrDefault(g => g.AppId == appId);
    }

    static RunningTarget? TryResolveSteam(SteamGame game)
    {
        try
        {
            return OperatingSystem.IsWindows()
                ? RunningTargetResolver.ResolveWindowsSteam(game)
                : RunningTargetResolver.ResolveSteam(game);
        }
        catch { return null; }
    }

    static RunningTarget? TryResolveWindowsLocal(LocalGame game)
    {
        try { return RunningTargetResolver.ResolveWindowsLocal(game); }
        catch { return null; }
    }

    static RunningTarget? TryResolveLocal(LocalGame game, PrefixProfile profile)
    {
        try { return RunningTargetResolver.ResolveLocal(game, profile); }
        catch { return null; }
    }

    static bool TryGetAppId(Dictionary<string, string> options, out uint appId, out string error)
    {
        appId = 0;
        error = "";
        if (!options.TryGetValue("appid", out var raw) || !uint.TryParse(raw, out appId) || appId == 0)
        {
            error = "Provide a valid numeric Steam --appid <id>.";
            return false;
        }
        return true;
    }

    static Dictionary<string, string> ParseOptions(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal)) continue;
            var key = arg[2..];
            var eq = key.IndexOf('=');
            if (eq > 0)
            {
                result[key[..eq]] = key[(eq + 1)..];
            }
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                result[key] = args[++i];
            }
            else
            {
                result[key] = "true";
            }
        }
        return result;
    }

    static int WriteOk<T>(TextWriter stdout, T payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        stdout.WriteLine(JsonSerializer.Serialize(payload, typeInfo));
        return 0;
    }

    static int WriteError(TextWriter stdout, string message)
    {
        stdout.WriteLine(JsonSerializer.Serialize(new CliErrorResponse(false, message), FlingJsonContext.Default.CliErrorResponse));
        return 1;
    }
}
