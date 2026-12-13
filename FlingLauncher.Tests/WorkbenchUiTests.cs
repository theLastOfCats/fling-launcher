using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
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
