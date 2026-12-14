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
            Assert.Equal(1, ((System.Collections.ICollection)rail.ItemsSource).Count);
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
    public void Search_glyph_opens_and_closes_the_search_panel()
    {
        var window = BuildWindow(OneLocalGame("Sigma Game", "/tmp/flingtests-prefix-search"));
        try
        {
            var panel = window.FindControl<Border>("SearchPanel");
            var toggle = window.FindControl<Button>("SearchToggleButton");
            Assert.NotNull(panel);
            Assert.NotNull(toggle);
            Assert.False(panel!.IsVisible);

            toggle!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.True(panel.IsVisible);
            Assert.True(toggle.Classes.Contains("active"));

            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.False(panel.IsVisible);
            Assert.False(toggle.Classes.Contains("active"));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Hide_button_persists_hidden_game_and_show_hidden_restores_it()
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

            var hide = window.FindControl<Button>("ToggleHideButton");
            Assert.NotNull(hide);
            Assert.Equal("Hide game", hide!.Content);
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
            var unhide = window.FindControl<Button>("ToggleHideButton");
            Assert.Equal("Unhide game", unhide!.Content);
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
}
