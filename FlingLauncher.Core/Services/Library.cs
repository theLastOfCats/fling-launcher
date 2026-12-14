using System.Text.Json;

namespace FlingLauncher.Services;

/// <summary>Which library row a feature addresses. Disk keys: steam-&lt;appid&gt;, local-&lt;guid&gt;, faugus-&lt;gameid&gt;.</summary>
public abstract record GameId
{
    public record Steam(uint AppId) : GameId;
    public record Local(Guid Id) : GameId;
    public record Faugus(string GameId, string Title, string Path, string Prefix, bool DisableUmu) : GameId;

    public string DiskKey => this switch
    {
        Steam s => $"steam-{s.AppId}",
        Local l => $"local-{l.Id}",
        Faugus f => $"faugus-{f.GameId}",
        _ => throw new InvalidOperationException(),
    };

}

/// <summary>One named prefix + Proton pairing that local games can share.</summary>
public sealed record PrefixProfile
{
    public required Guid Id { get; init; }
    public required string Label { get; init; }
    /// <summary>Absolute Wine prefix directory (the one holding drive_c/system.reg/pfx).</summary>
    public required string PrefixRoot { get; init; }
    /// <summary>Absolute installed Proton directory (holding the executable `proton`), "" until chosen.</summary>
    public required string ProtonDir { get; init; }
    /// <summary>True when the app owns the prefix path ($XDG_DATA_HOME/fling-launcher/prefixes/&lt;id&gt;).</summary>
    public bool Owned { get; init; }
}

/// <summary>A manually registered game (native exe path), optionally with a different running exe for launcher stubs.</summary>
public sealed record LocalGame
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string GameExe { get; init; }
    /// <summary>Launcher stub that ends up running the game; defaults to GameExe when empty.</summary>
    public string RunningExe { get; init; } = "";
    public required Guid ProfileId { get; init; }
}

/// <summary>A Steam entry resolved from an appmanifest. Compatdata is the game's standard prefix.</summary>
public sealed record SteamGame
{
    public required uint AppId { get; init; }
    public required string Name { get; init; }
    /// <summary>Absolute install directory (steamapps/common/&lt;installdir&gt;).</summary>
    public required string InstallDir { get; init; }
    /// <summary>Absolute Steam client root used to discover this entry.</summary>
    public required string SteamRoot { get; init; }
    /// <summary>Absolute expected compatdata prefix; never substituted.</summary>
    public required string CompatData { get; init; }

    /// <summary>The Wine prefix inside compatdata: the directory with system.reg/pfx semantics.</summary>
    public string WinePrefix => Path.Combine(CompatData, "pfx");
}

/// <summary>The on-disk library: profiles and manually registered local games. Steam/Faugus entries are derived.</summary>
public sealed class LibraryStore
{
    public int Version { get; init; } = 1;
    public List<PrefixProfile> Profiles { get; init; } = [];
    public List<LocalGame> LocalGames { get; init; } = [];
    /// <summary>Disk keys of library rows hidden from the rail (can be shown and unhidden).</summary>
    public List<string> HiddenGameKeys { get; init; } = [];
}

/// <summary>Loads and saves library.json under $XDG_CONFIG_HOME/fling-launcher. Malformed or unsupported
/// versions surface as a visible error; the file is never silently replaced.</summary>
public static class Library
{
    public sealed class LibraryReadException : Exception
    {
        public LibraryReadException(string message, Exception? inner = null) : base(message, inner) { }
    }

    public static string ConfigDir
    {
        get
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (!string.IsNullOrWhiteSpace(xdg))
                return Path.Combine(xdg, "fling-launcher");
            return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) is string c && c != ""
                ? Path.Combine(c, "fling-launcher")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "fling-launcher");
        }
    }

    public static string ConfigFile => Path.Combine(ConfigDir, "library.json");

    public static string DataDir
    {
        get
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (!string.IsNullOrWhiteSpace(xdg))
                return Path.Combine(xdg, "fling-launcher");
            return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is string d && d != ""
                ? Path.Combine(d, "fling-launcher")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "fling-launcher");
        }
    }

    /// <summary>Exact app-owned prefix root for a profile; never a user-selected outside path.</summary>
    public static string OwnedPrefixRoot(Guid profileId) =>
        Path.Combine(DataDir, "prefixes", profileId.ToString());

    /// <summary>The canonical identity used to dedup profiles: a real prefix directory resolves to itself.</summary>
    public static string? CanonicalPrefixIdentity(string prefixRoot) =>
        FlingLauncher.Linux.LinuxProcess.Canonical(prefixRoot);

    /// <summary>Loads the persisted library. Missing file = empty library; malformed/unsupported = error.</summary>
    public static LibraryStore Load()
    {
        var path = ConfigFile;
        if (!File.Exists(path)) return new LibraryStore();
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception e)
        {
            throw new LibraryReadException($"Cannot read {path}: {e.Message}", e);
        }
        LibraryStore? store;
        try
        {
            store = JsonSerializer.Deserialize(text, FlingJsonContext.Default.LibraryStore);
        }
        catch (JsonException e)
        {
            throw new LibraryReadException($"Malformed library file {path}: {e.Message} — fix or remove it; it was not modified.", e);
        }
        if (store == null)
            throw new LibraryReadException($"Malformed library file {path}: empty JSON document — fix or remove it; it was not modified.");
        if (store.Version is < 1 or > 1)
            throw new LibraryReadException($"Unsupported library version {store.Version} in {path} — fix or remove it; it was not modified.");
        return store;
    }

    /// <summary>Atomic save: write .tmp beside the target, then File.Move(overwrite).</summary>
    public static void Save(LibraryStore store)
    {
        Directory.CreateDirectory(ConfigDir);
        var path = ConfigFile;
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(store, FlingJsonContext.Default.LibraryStore));
        File.Move(tmp, path, overwrite: true);
    }
}
