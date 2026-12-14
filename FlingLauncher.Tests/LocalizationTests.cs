using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using FlingLauncher.Services;
using FlingLauncher.Views;

namespace FlingLauncher.Tests;

public partial class LocalizationTests
{
    [GeneratedRegex(@"\{[a-zA-Z0-9_]+\}")]
    private static partial Regex PlaceholderRegex();

    [Fact]
    public void All_embedded_locales_match_english_keys_and_placeholders()
    {
        var catalogs = Localization.Current.Catalogs;
        Assert.True(catalogs.ContainsKey("en"), "Base English catalog (locales/en.json) must be embedded.");
        Assert.True(catalogs.ContainsKey("ru"), "Russian catalog (locales/ru.json) must be embedded.");

        var en = catalogs["en"];
        Assert.NotEmpty(en);

        foreach (var (lang, dict) in catalogs)
        {
            if (lang == "en") continue;

            var missing = en.Keys.Except(dict.Keys).ToList();
            var extra = dict.Keys.Except(en.Keys).ToList();
            Assert.True(missing.Count == 0, $"Locale '{lang}' is missing keys: {string.Join(", ", missing)}");
            Assert.True(extra.Count == 0, $"Locale '{lang}' has unknown keys: {string.Join(", ", extra)}");

            foreach (var (key, enValue) in en)
            {
                var translated = dict[key];
                Assert.False(string.IsNullOrWhiteSpace(translated), $"Locale '{lang}' has blank value for '{key}'.");

                var enPlaceholders = PlaceholderRegex().Matches(enValue).Select(m => m.Value).OrderBy(x => x).ToList();
                var trPlaceholders = PlaceholderRegex().Matches(translated).Select(m => m.Value).OrderBy(x => x).ToList();
                Assert.Equal(enPlaceholders, trPlaceholders);
            }
        }
    }

    [Fact]
    public void Format_replaces_placeholders_and_unknown_key_falls_back_cleanly()
    {
        Localization.Current.SetLanguage("en", save: false);
        Assert.Equal("3 releases for Stray.", Localization.F("status.releases_for", ("count", 3), ("game", "Stray")));
        Assert.Equal("missing.key.example", Localization.T("missing.key.example"));

        Localization.Current.SetLanguage("ru", save: false);
        Assert.Equal("Найдено релизов для Stray: 3.", Localization.F("status.releases_for", ("count", 3), ("game", "Stray")));
        Localization.Current.SetLanguage("en", save: false);
    }

    [Fact]
    public void Language_preference_persists_under_config_dir()
    {
        TestAppBuilder.ResetHome();
        Localization.Current.SetLanguage("ru", save: true);
        Assert.True(File.Exists(Localization.FilePath));
        Assert.Equal("ru", File.ReadAllText(Localization.FilePath).Trim());

        Localization.Current.SetLanguage("en", save: false);
        Localization.Current.ReloadPreference();
        Assert.Equal("ru", Localization.Current.Language);

        Localization.Current.SetLanguage("en", save: true);
    }

    [AvaloniaFact]
    public void Switching_language_live_updates_main_window_controls()
    {
        TestAppBuilder.ResetHome();
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var langBtn = window.FindControl<Button>("LanguageToggleButton")!;
            var addBtn = window.FindControl<Button>("AddGameButton")!;
            var refreshBtn = window.FindControl<Button>("RefreshLibraryButton")!;

            Assert.Equal("EN", langBtn.Content);
            Assert.Equal("Add game", addBtn.Content);
            Assert.Equal("Refresh library", refreshBtn.Content);

            Localization.Current.SetLanguage("ru", save: false);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("RU", langBtn.Content);
            Assert.Equal("Добавить игру", addBtn.Content);
            Assert.Equal("Обновить библиотеку", refreshBtn.Content);
        }
        finally
        {
            Localization.Current.SetLanguage("en", save: false);
            window.Close();
        }
    }
}
