using System.ComponentModel;
using System.Globalization;
using System.Text.Json;

namespace FlingLauncher.Services;

/// <summary>NativeAOT-friendly localization service backed by embedded JSON dictionaries under locales/*.json.
/// Shared format with the Decky Loader plugin and translation platforms (Weblate / Crowdin).</summary>
public sealed class Localization : INotifyPropertyChanged
{
    const string ResourcePrefix = "FlingLauncher.Locales.";
    const string ResourceSuffix = ".json";

    static readonly Dictionary<string, string> NativeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "English",
        ["ru"] = "Русский",
        ["de"] = "Deutsch",
        ["es"] = "Español",
        ["fr"] = "Français",
        ["it"] = "Italiano",
        ["ja"] = "日本語",
        ["ko"] = "한국어",
        ["pl"] = "Polski",
        ["pt-br"] = "Português (Brasil)",
        ["uk"] = "Українська",
        ["zh-cn"] = "简体中文",
        ["zh-tw"] = "繁體中文",
    };

    readonly Dictionary<string, IReadOnlyDictionary<string, string>> _catalogs;
    readonly IReadOnlyList<LanguageOption> _supported;
    string _language;

    public sealed record LanguageOption(string Code, string NativeName, string ShortBadge);

    public static Localization Current { get; } = new();

    public static string FilePath => Path.Combine(Library.ConfigDir, "language");

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string>? LanguageChanged;

    Localization()
    {
        _catalogs = LoadEmbeddedCatalogs();
        _supported = _catalogs.Keys
            .OrderBy(k => k == "en" ? "" : k, StringComparer.OrdinalIgnoreCase)
            .Select(code => new LanguageOption(
                code,
                NativeNames.TryGetValue(code, out var name) ? name : code.ToUpperInvariant(),
                code.Split('-')[0].ToUpperInvariant()))
            .ToList();
        _language = ResolveInitialLanguage();
    }

    public IReadOnlyList<LanguageOption> SupportedLanguages => _supported;

    public string Language => _language;

    public string ShortBadge => _supported.FirstOrDefault(l => l.Code == _language)?.ShortBadge
        ?? _language.ToUpperInvariant();

    public LanguageOption NextLanguage
    {
        get
        {
            if (_supported.Count <= 1)
                return _supported.FirstOrDefault() ?? new LanguageOption("en", "English", "EN");
            var idx = -1;
            for (var i = 0; i < _supported.Count; i++)
            {
                if (_supported[i].Code == _language) { idx = i; break; }
            }
            return _supported[(idx + 1) % _supported.Count];
        }
    }

    public string this[string key] => Get(key);

    public static string T(string key) => Current.Get(key);

    public static string F(string key, params (string Name, object? Value)[] args) =>
        Current.Format(key, args);

    public string Get(string key)
    {
        if (_catalogs.TryGetValue(_language, out var active) && active.TryGetValue(key, out var text))
            return text;
        if (_catalogs.TryGetValue("en", out var fallback) && fallback.TryGetValue(key, out var enText))
            return enText;
        return key;
    }

    public string Format(string key, params (string Name, object? Value)[] args)
    {
        var template = Get(key);
        foreach (var (name, value) in args)
            template = template.Replace($"{{{name}}}", value?.ToString() ?? "", StringComparison.Ordinal);
        return template;
    }

    public bool IsSupported(string? code) =>
        !string.IsNullOrWhiteSpace(code) && _catalogs.ContainsKey(NormalizeCode(code));

    public void SetLanguage(string code, bool save = true)
    {
        var normalized = NormalizeCode(code);
        if (!_catalogs.ContainsKey(normalized))
        {
            var twoLetter = normalized.Split('-')[0];
            normalized = _catalogs.ContainsKey(twoLetter) ? twoLetter : "en";
        }

        if (save) SavePreference(normalized);

        if (string.Equals(_language, normalized, StringComparison.Ordinal))
            return;

        _language = normalized;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShortBadge)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        LanguageChanged?.Invoke(_language);
    }

    public void CycleLanguage(bool save = true) => SetLanguage(NextLanguage.Code, save);

    public void ReloadPreference() => SetLanguage(ResolveInitialLanguage(), save: false);

    internal IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Catalogs => _catalogs;

    string ResolveInitialLanguage()
    {
        var saved = LoadPreference();
        if (saved is not null && _catalogs.ContainsKey(saved))
            return saved;

        var ui = CultureInfo.CurrentUICulture;
        var full = NormalizeCode(ui.Name);
        if (_catalogs.ContainsKey(full)) return full;
        var shortCode = NormalizeCode(ui.TwoLetterISOLanguageName);
        if (_catalogs.ContainsKey(shortCode)) return shortCode;
        return "en";
    }

    static string? LoadPreference()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var value = NormalizeCode(File.ReadAllText(FilePath));
            return value.Length > 0 ? value : null;
        }
        catch
        {
            return null;
        }
    }

    static void SavePreference(string code)
    {
        try
        {
            Directory.CreateDirectory(Library.ConfigDir);
            File.WriteAllText(FilePath, code);
        }
        catch
        {
            // Preference persistence is best-effort; the session language still applies.
        }
    }

    static string NormalizeCode(string raw) =>
        raw.Trim().Replace('_', '-').ToLowerInvariant();

    static Dictionary<string, IReadOnlyDictionary<string, string>> LoadEmbeddedCatalogs()
    {
        var asm = typeof(Localization).Assembly;
        var result = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in asm.GetManifestResourceNames())
        {
            if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal)
                || !name.EndsWith(ResourceSuffix, StringComparison.Ordinal))
                continue;
            var code = NormalizeCode(name[ResourcePrefix.Length..^ResourceSuffix.Length]);
            using var stream = asm.GetManifestResourceStream(name);
            if (stream is null) continue;
            var dict = JsonSerializer.Deserialize(stream, FlingJsonContext.Default.DictionaryStringString);
            if (dict is not null)
                result[code] = dict;
        }
        return result;
    }
}
