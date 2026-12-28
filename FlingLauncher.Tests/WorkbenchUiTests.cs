using Avalonia;
using Avalonia.Controls;
using AvaloniaPath = Avalonia.Controls.Shapes.Path;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FlingLauncher.Services;
using FlingLauncher.Views;

namespace FlingLauncher.Tests;

/// <summary>Headless verification of the workbench UI contract: keyboard handling, error states,
/// selection retention. These drive the real MainWindow logic without a display.</summary>
public class WorkbenchUiTests
{
    MainWindow BuildWindow(LibraryStore? store = null)
    {
        TestAppBuilder.ResetHome();
        if (store is not null) Library.Save(store);
        var window = new MainWindow();
        window.Show();
        var expected = store?.LocalGames.Count ?? 0;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        do
        {
            Dispatcher.UIThread.RunJobs();
            if (expected == 0 || window.Model.Rows.Count >= expected) break;
            Thread.Sleep(15);
        } while (DateTime.UtcNow < deadline);
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    static LibraryStore OneLocalGame(string name, string prefixRoot)
    {
        var profileId = Guid.NewGuid();
        Directory.CreateDirectory(prefixRoot);
        return new LibraryStore
        {
            Profiles = [new PrefixProfile { Id = profileId, Label = "P", PrefixRoot = prefixRoot, ProtonDir = "" }],
            LocalGames = [new LocalGame { Id = Guid.NewGuid(), Name = name, GameExe = "/tmp/g.exe", ProfileId = profileId }],
        };
    }

    [AvaloniaFact]
    public void Window_shows_library_rows()
    {
        var window = BuildWindow(OneLocalGame("Alpha Game", "/tmp/flingtests-prefix1"));
        try
        {
            var rail = window.FindControl<ListBox>("GameRail");
            Assert.NotNull(rail);
            Assert.NotNull(rail.ItemsSource);
            Assert.Single((System.Collections.IEnumerable)rail.ItemsSource);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Enter_in_search_box_attempts_search_and_sets_status()
    {
        var window = BuildWindow(OneLocalGame("Beta Game", "/tmp/flingtests-prefix2"));
        try
        {
            var searchBox = window.FindControl<TextBox>("SearchBox");
            Assert.NotNull(searchBox);
            searchBox.Text = "No Such Game Exists";
            searchBox.RaiseEvent(new KeyEventArgs
            {
                Route = RoutingStrategies.Tunnel,
                Key = Key.Enter,
                Source = searchBox,
                RoutedEvent = InputElement.KeyDownEvent,
            });
            Dispatcher.UIThread.RunJobs();
            var footer = window.FindControl<TextBlock>("FooterStatus");
            Assert.NotNull(footer);
            Assert.NotEqual("", footer.Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Escape_keeps_the_game_selected()
    {
        var window = BuildWindow(OneLocalGame("Gamma Game", "/tmp/flingtests-prefix3"));
        try
        {
            var heading = window.FindControl<TextBlock>("GameHeading");
            Assert.NotNull(heading);
            var before = heading.Text;
            window.RaiseEvent(new KeyEventArgs
            {
                Route = RoutingStrategies.Tunnel,
                Key = Key.Escape,
                RoutedEvent = InputElement.KeyDownEvent,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(before, heading.Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void All_action_controls_are_attached_to_the_visual_tree()
    {
        var window = BuildWindow(OneLocalGame("Delta Game", "/tmp/flingtests-prefix4"));
        try
        {
            foreach (var name in new[] { "RefreshLibraryButton", "AddGameButton", "GameRail", "SearchBox",
                         "SearchButton", "RefreshCatalogButton", "PrimaryActionButton", "SecondaryActionButton",
                         "PrefixDetails" })
            {
                var control = window.FindControl<Control>(name);
                Assert.NotNull(control);
                Assert.True(control.GetVisualAncestors().OfType<Window>().Any(w => ReferenceEquals(w, window)),
                    $"{name} is not attached to the visual tree");
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Selecting_a_game_loads_its_downloaded_trainer_and_offers_run_trainer()
    {
        TestAppBuilder.ResetHome();
        var prefix = "/tmp/flingtests-prefix-cached";
        Directory.CreateDirectory(prefix);
        var profileId = Guid.NewGuid();
        var game = new LocalGame
        {
            Id = Guid.NewGuid(), Name = "Cached Game", GameExe = "/tmp/cached-game.exe", ProfileId = profileId,
        };
        Library.Save(new LibraryStore
        {
            Profiles = [new PrefixProfile { Id = profileId, Label = "P", PrefixRoot = prefix, ProtonDir = "" }],
            LocalGames = [game],
        });
        var key = new GameId.Local(game.Id).DiskKey;
        var release = new Release
        {
            Label = "cached-v1",
            PageUrl = new Uri("https://flingtrainer.com/trainer/cached-trainer/"),
            DownloadUrl = new Uri("https://flingtrainer.com/wp-content/uploads/2024/06/cached.zip"),
        };
        var dir = TrainerDownload.TrainerDir(key, release.DownloadUrl);
        Directory.CreateDirectory(dir);
        var bytes = new byte[] { 0x4D, 0x5A, 1, 2, 3 };
        File.WriteAllBytes(Path.Combine(dir, "trainer.exe"), bytes);
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        File.WriteAllText(Path.Combine(dir, "release.json"),
            System.Text.Json.JsonSerializer.Serialize(new ReleaseRecord
            {
                Label = release.Label, PageUrl = release.PageUrl.ToString(),
                DownloadUrl = release.DownloadUrl.ToString(), GameKey = key, Sha256 = sha,
            }));

        var window = new MainWindow();
        window.Show();
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline && window.Model.Rows.Count == 0)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(20);
            }
            Dispatcher.UIThread.RunJobs();
            var downloaded = window.FindControl<ListBox>("DownloadedList");
            Assert.NotNull(downloaded);
            Assert.Single(window.Model.Downloaded);
            var primary = window.FindControl<Button>("PrimaryActionButton");
            Assert.NotNull(primary);
            Assert.Equal("Run trainer", primary.Content);
            Assert.NotNull(window.FindControl<Button>("StartButton"));
            Assert.NotNull(window.FindControl<Button>("PreparePrefixButton"));
            var prefixPath = window.FindControl<TextBlock>("PrefixPath");
            var prefixDiag = window.FindControl<TextBlock>("PrefixDiag");
            Assert.NotNull(prefixPath);
            Assert.Equal(prefix, prefixPath.Text);
            Assert.DoesNotContain("No runtime profile assigned", prefixDiag?.Text ?? "", StringComparison.Ordinal);

            // Clicking Run trainer must go through target resolution, not the old stub message.
            primary!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var clickDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            var footer = window.FindControl<TextBlock>("FooterStatus");
            Assert.NotNull(footer);
            while (DateTime.UtcNow < clickDeadline
                   && (footer.Text ?? "").Contains("Start the selected game") == false)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(20);
            }
            Assert.Contains("Start the selected game", footer.Text ?? "", StringComparison.Ordinal);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Theme_toggle_switches_requested_variant_and_glyph()
    {
        var window = BuildWindow(OneLocalGame("Theta Game", "/tmp/flingtests-prefix-theme"));
        try
        {
            var toggle = window.FindControl<Button>("ThemeToggleButton");
            var sun = window.FindControl<AvaloniaPath>("SunIcon");
            var moon = window.FindControl<AvaloniaPath>("MoonIcon");
            Assert.NotNull(toggle);
            Assert.NotNull(sun);
            Assert.NotNull(moon);
            Assert.Equal(ThemeVariant.Dark, Application.Current!.RequestedThemeVariant);
            Assert.True(sun!.IsVisible);
            Assert.False(moon!.IsVisible);

            toggle!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(ThemeVariant.Light, Application.Current.RequestedThemeVariant);
            Assert.False(sun.IsVisible);
            Assert.True(moon.IsVisible);
        }
        finally
        {
            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Search_is_integrated_in_card_with_contextual_primary_emphasis()
    {
        var window = BuildWindow(OneLocalGame("Sigma Game", "/tmp/flingtests-prefix-search"));
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline && window.Model.Rows.Count == 0)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(20);
            }
            Dispatcher.UIThread.RunJobs();

            var panel = window.FindControl<Border>("SearchPanel");
            var searchBox = window.FindControl<TextBox>("SearchBox");
            var searchBtn = window.FindControl<Button>("SearchButton");
            Assert.NotNull(panel);
            Assert.NotNull(searchBox);
            Assert.NotNull(searchBtn);
            Assert.True(panel!.IsVisible);
            Assert.Contains("Sigma Game", searchBox!.PlaceholderText ?? "", StringComparison.Ordinal);
            Assert.Contains("primary", searchBtn!.Classes);

            window.RaiseEvent(new KeyEventArgs
            {
                Route = RoutingStrategies.Tunnel,
                Key = Key.F,
                KeyModifiers = KeyModifiers.Control,
                RoutedEvent = InputElement.KeyDownEvent,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.True(searchBox.IsFocused);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Rail_hide_button_persists_hidden_game_and_show_hidden_restores_it()
    {
        var window = BuildWindow(OneLocalGame("Hidden Game", "/tmp/flingtests-prefix-hide"));
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline && window.Model.Rows.Count == 0)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(20);
            }
            Dispatcher.UIThread.RunJobs();
            var localId = Assert.IsType<GameId.Local>(window.Model.Rows[0].Id).Id;
            var key = new GameId.Local(localId).DiskKey;

            var rail = window.FindControl<ListBox>("GameRail")!;
            Button FindRowHideButton() => rail.GetVisualDescendants()
                .OfType<Button>()
                .First(b => b.Classes.Contains("row-icon"));

            var hide = FindRowHideButton();
            Assert.Equal("Hide game", ToolTip.GetTip(hide));
            hide.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(window.Model.RailRows);
            Assert.Null(window.Model.Selected);
            Assert.Contains(key, Library.Load().HiddenGameKeys);

            var show = window.FindControl<CheckBox>("ShowHiddenToggle");
            Assert.NotNull(show);
            show!.IsChecked = true;
            show.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.Single(window.Model.RailRows);
            Assert.NotNull(window.Model.Selected);
            var unhide = FindRowHideButton();
            Assert.Equal("Unhide game", ToolTip.GetTip(unhide));
            unhide.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.False(window.Model.Rows[0].Hidden);
            Assert.DoesNotContain(key, Library.Load().HiddenGameKeys);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Empty_library_leaves_diagnostics_blank_without_crashing()
    {
        var window = BuildWindow();
        try
        {
            var diag = window.FindControl<TextBlock>("PrefixDiag");
            Assert.NotNull(diag);
            Assert.Equal("", diag.Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Malformed_library_surfaces_error_and_leaves_file_untouched()
    {
        const string badJson = "{ broken json";
        TestAppBuilder.ResetHome(badJson);
        var window = new MainWindow();
        window.Show();
        try
        {
            var footer = window.FindControl<TextBlock>("FooterStatus");
            Assert.NotNull(footer);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline && !(footer.Text ?? "").Contains("Malformed library file", StringComparison.Ordinal))
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(20);
            }
            Assert.Contains("Malformed library file", footer.Text ?? "", StringComparison.Ordinal);
            Assert.Equal(badJson, File.ReadAllText(Library.ConfigFile));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Running_game_shows_running_badge_and_disables_start_and_prepare()
    {
        TestAppBuilder.ResetHome();
        var root = Path.Combine(Path.GetTempPath(), "flingtests", "ui-running-" + Guid.NewGuid().ToString("N"));
        var prefix = Path.Combine(root, "pfx");
        var proton = Path.Combine(root, "proton");
        var gameExe = Path.Combine(root, "game", "play.exe");
        Directory.CreateDirectory(prefix);
        Directory.CreateDirectory(Path.Combine(proton, "files", "bin"));
        Directory.CreateDirectory(Path.GetDirectoryName(gameExe)!);
        File.WriteAllText(Path.Combine(proton, "files", "bin", "wineserver"), "x");
        File.WriteAllText(gameExe, "x");

        var profileId = Guid.NewGuid();
        Library.Save(new LibraryStore
        {
            Profiles = [new PrefixProfile { Id = profileId, Label = "P", PrefixRoot = prefix, ProtonDir = proton }],
            LocalGames = [new LocalGame { Id = Guid.NewGuid(), Name = "Running Game", GameExe = gameExe, ProfileId = profileId }],
        });

        Linux.LinuxProcess.FakeProtonRoot = proton;
        Linux.LinuxProcess.FakeProcesses =
        [
            new Linux.FakeProcEntry(501, "wineserver", prefix, "", "", []),
            new Linux.FakeProcEntry(502, "play.exe", prefix, "", "", [gameExe]),
        ];

        var window = new MainWindow();
        window.Show();
        try
        {
            var startBtn = window.FindControl<Button>("StartButton")!;
            var prepareBtn = window.FindControl<Button>("PreparePrefixButton")!;
            var badge = window.FindControl<Border>("RunningBadge")!;

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline && !badge.IsVisible)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(20);
            }

            Assert.True(badge.IsVisible);
            Assert.Equal("Game running", startBtn.Content);
            Assert.False(startBtn.IsEnabled);
            Assert.False(prepareBtn.IsEnabled);
        }
        finally
        {
            Linux.LinuxProcess.FakeProcesses = null;
            Linux.LinuxProcess.FakeProtonRoot = "";
            window.Close();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [AvaloniaFact]
    public void Flow_step_buttons_switch_active_panel_cleanly()
    {
        var window = BuildWindow(OneLocalGame("Flow Game", "/tmp/flingtests-prefix-flow"));
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline && window.Model.Rows.Count == 0)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(20);
            }
            Dispatcher.UIThread.RunJobs();

            var trainerPanel = window.FindControl<Border>("StepTrainerPanel")!;
            var prefixPanel = window.FindControl<Border>("PrefixDetails")!;
            var gamePanel = window.FindControl<Border>("StepGamePanel")!;
            var launchPanel = window.FindControl<Border>("StepLaunchPanel")!;

            // No trainer yet -> starts on Step 1 (Trainer).
            Assert.True(trainerPanel.IsVisible);
            Assert.False(prefixPanel.IsVisible);

            window.FindControl<Button>("StepPrefixButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(prefixPanel.IsVisible);
            Assert.False(trainerPanel.IsVisible);

            window.FindControl<Button>("StepGameButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(gamePanel.IsVisible);
            Assert.False(prefixPanel.IsVisible);

            window.FindControl<Button>("StepLaunchButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(launchPanel.IsVisible);
            Assert.False(gamePanel.IsVisible);

            window.FindControl<Button>("StepTrainerButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(trainerPanel.IsVisible);
            Assert.False(launchPanel.IsVisible);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void Add_game_prefix_validation_accepts_wine_umu_and_compatdata_layouts()
    {
        var root = Path.Combine(Path.GetTempPath(), "flingtests", "addgame-pfx-" + Guid.NewGuid().ToString("N"));
        try
        {
            // 1. Standard Wine/Lutris prefix (no inner pfx symlink)
            var winePfx = Path.Combine(root, "wine-pfx");
            Directory.CreateDirectory(Path.Combine(winePfx, "drive_c"));
            File.WriteAllText(Path.Combine(winePfx, "system.reg"), "WINE REGISTRY Version 2\n");
            Assert.True(LocalGameValidation.TryNormalizeExistingPrefix(winePfx + "/", out var wineNorm, out _));
            Assert.Equal(winePfx, wineNorm);

            // 2. UMU prefix (inner pfx -> .)
            var umuPfx = Path.Combine(root, "umu-pfx");
            Directory.CreateDirectory(Path.Combine(umuPfx, "drive_c"));
            File.WriteAllText(Path.Combine(umuPfx, "system.reg"), "WINE REGISTRY Version 2\n");
            Directory.CreateSymbolicLink(Path.Combine(umuPfx, "pfx"), ".");
            Assert.True(LocalGameValidation.TryNormalizeExistingPrefix(umuPfx, out var umuNorm, out _));
            Assert.Equal(umuPfx, umuNorm);

            // 3. Compatdata wrapper -> normalized to inner pfx
            var compat = Path.Combine(root, "compatdata");
            var innerPfx = Path.Combine(compat, "pfx");
            Directory.CreateDirectory(Path.Combine(innerPfx, "drive_c"));
            File.WriteAllText(Path.Combine(innerPfx, "system.reg"), "WINE REGISTRY Version 2\n");
            Assert.True(LocalGameValidation.TryNormalizeExistingPrefix(compat, out var compatNorm, out _));
            Assert.Equal(innerPfx, compatNorm);

            // 4. Empty folder rejected
            var empty = Path.Combine(root, "empty");
            Directory.CreateDirectory(empty);
            Assert.False(LocalGameValidation.TryNormalizeExistingPrefix(empty, out _, out var err));
            Assert.Contains("drive_c", err, StringComparison.Ordinal);

            // 5. Non-exe file rejected
            var txt = Path.Combine(root, "readme.txt");
            File.WriteAllText(txt, "hi");
            Assert.False(LocalGameValidation.TryAbsoluteExe(txt, out _, out var exeErr));
            Assert.Contains(".exe", exeErr, StringComparison.Ordinal);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [AvaloniaFact]
    public void Add_game_dialog_toggles_profile_sections_and_picks_installed_proton()
    {
        TestAppBuilder.ResetHome();
        var existingProfile = new PrefixProfile
        {
            Id = Guid.NewGuid(),
            Label = "Shared",
            PrefixRoot = "/tmp/shared-pfx",
            ProtonDir = "/opt/GE-Proton10-25",
        };
        var store = new LibraryStore { Profiles = [existingProfile] };
        var protons = new[] { ("GE-Proton10-25", "/opt/GE-Proton10-25") };
        var dialog = new AddGameDialog(store.Profiles, null, null, protons);
        dialog.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            T Find<T>(string name) where T : Control =>
                dialog.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

            var profilePicker = Find<ComboBox>("ProfilePicker");
            var newPanel = Find<StackPanel>("NewProfilePanel");
            var existingRow = Find<StackPanel>("ExistingPrefixRow");
            var existingRadio = Find<RadioButton>("ExistingPrefixRadio");
            var protonPicker = Find<ComboBox>("ProtonPicker");
            var protonBox = Find<TextBox>("ProtonDirBox");

            Assert.True(newPanel.IsVisible);
            Assert.False(existingRow.IsVisible);

            existingRadio.IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(existingRow.IsVisible);

            protonPicker.SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("/opt/GE-Proton10-25", protonBox.Text);

            profilePicker.SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            Assert.False(newPanel.IsVisible);
        }
        finally { dialog.Close(); }
    }
}
