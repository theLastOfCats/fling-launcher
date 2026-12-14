using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlingLauncher.Services;

/// <summary>Row read from faugus-launcher's games.json.</summary>
public sealed record FaugusRow
{
    [JsonPropertyName("gameid")] public string? GameId { get; init; }
    [JsonPropertyName("title")] public string? Title { get; init; }
    [JsonPropertyName("path")] public string? Path { get; init; }
    [JsonPropertyName("prefix")] public string? Prefix { get; init; }
    [JsonPropertyName("runner")] public string? Runner { get; init; }
    [JsonPropertyName("disable_umu")] public JsonElement? DisableUmuRaw { get; init; }

    /// <summary>Faugus writes false, "false", "" or omits it; only an affirmative value disables UMU.</summary>
    [JsonIgnore]
    public bool DisableUmu => DisableUmuRaw is null
        ? false
        : DisableUmuRaw.Value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False or JsonValueKind.Null => false,
            JsonValueKind.String => DisableUmuRaw.Value.GetString() is { Length: > 0 } s
                && !string.Equals(s, "false", StringComparison.OrdinalIgnoreCase),
            JsonValueKind.Number => DisableUmuRaw.Value.TryGetInt64(out var n) && n != 0,
            _ => false,
        };

    /// <summary>A row is importable when it has a safe gameid, names a game, points at a Windows EXE and doesn't disable UMU.</summary>
    [JsonIgnore]
    public bool Importable =>
        !string.IsNullOrWhiteSpace(GameId)
        && FaugusImport.IsValidGameId(GameId!)
        && !string.IsNullOrWhiteSpace(Title)
        && !string.IsNullOrWhiteSpace(Path)
        && Path!.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        && !DisableUmu;
}

/// <summary>Import result: valid rows regardless of per-row validity; invalid rows yield warnings.</summary>
public sealed record FaugusScan
{
    public List<FaugusRow> Rows { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
}

/// <summary>Reads $XDG_DATA_HOME/faugus-launcher/games.json. Never writes Faugus config; never executes
/// config command strings; presents importable rows for explicit selection and confirmation.</summary>
public static class FaugusImport
{
    /// <summary>The games.json path: $XDG_DATA_HOME/faugus-launcher/games.json (default ~/.local/share).</summary>
    public static string GamesJsonFile()
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var dataHome = !string.IsNullOrWhiteSpace(xdg)
            ? xdg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return Path.Combine(dataHome, "faugus-launcher", "games.json");
    }

    /// <summary>Reads and validates rows. Invalid rows don't discard others; unreadable config explains
    /// that manual Add game still works. Returns null when the file is missing entirely.</summary>
    public static FaugusScan? ReadRows()
    {
        var file = GamesJsonFile();
        if (!File.Exists(file)) return null;
        string text;
        try { text = File.ReadAllText(file); }
        catch (Exception e)
        {
            return new FaugusScan { Warnings = [$"Could not read {file}: {e.Message}"] };
        }
        List<FaugusRow>? rows;
        try
        {
            rows = JsonSerializer.Deserialize(text, FlingJsonContext.Default.ListFaugusRow);
        }
        catch (JsonException e)
        {
            return new FaugusScan { Warnings = [$"Could not parse {file}: {e.Message}"] };
        }
        if (rows is null) return new FaugusScan { Warnings = [$"{file} holds no game array."] };
        var deduped = new List<FaugusRow>(rows.Count);
        var scan = new FaugusScan { Rows = deduped };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.GameId))
            {
                deduped.Add(row);
                continue;
            }
            if (!seen.Add(row.GameId))
            {
                scan.Warnings.Add($"Duplicate Faugus gameid '{row.GameId}'; later rows ignored.");
                continue;
            }
            deduped.Add(row);
        }
        return scan;
    }

    /// <summary>Faugus game IDs may hold ASCII alphanumerics, '_' and '-' (first byte alphanumeric).</summary>
    public static bool IsValidGameId(string id)
    {
        if (id.Length == 0) return false;
        if (!char.IsAsciiLetterOrDigit(id[0])) return false;
        return id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    }
}
