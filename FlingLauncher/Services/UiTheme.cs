namespace FlingLauncher.Services;

/// <summary>Persisted UI theme preference (light/dark) under the launcher config directory.</summary>
public static class UiTheme
{
    public static string FilePath => Path.Combine(Library.ConfigDir, "theme");

    public static string Load()
    {
        try
        {
            var value = File.ReadAllText(FilePath).Trim().ToLowerInvariant();
            return value is "light" or "dark" ? value : "dark";
        }
        catch
        {
            return "dark";
        }
    }

    public static void Save(string theme)
    {
        try
        {
            Directory.CreateDirectory(Library.ConfigDir);
            File.WriteAllText(FilePath, theme == "light" ? "light" : "dark");
        }
        catch
        {
            // Preference persistence is best-effort; the session theme still applies.
        }
    }
}
