using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FlingLauncher.Services;

namespace FlingLauncher.Views;

public partial class MainWindow : Window
{
    public WorkbenchModel Model { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = Model;
        Loaded += async (_, _) => await RefreshLibraryAsync();
    }

    async Task RefreshLibraryAsync()
    {
        SetFooter("Reading library…");
        var store = Task.Run(() => Library.Load());
        var faugus = Task.Run(() => FaugusImport.ReadRows());
        var steamRoot = SteamDiscovery.DefaultSteamRoot();
        var steam = Task.Run(() => SteamDiscovery.Discover(steamRoot));
        await Task.WhenAll(store, faugus, steam);
        try
        {
            Model.ApplyLibrary(await store, await faugus, await steam);
        }
        catch (Library.LibraryReadException e)
        {
            SetFooter(e.Message, attention: true);
        }
        UpdateDetailPane();
        SetFooter($"{Model.Rows.Count} games loaded.");
    }

    void UpdateDetailPane()
    {
        var sel = Model.Selected;
        GameHeading.Text = sel?.Name ?? "Library";
        GameSubheading.Text = sel is null
            ? "Add a local game or import from Faugus."
            : $"{sel.Kind} entry — choose a release or launch below.";
        SignatureLine.Text = sel is null
            ? "Choose a game, search FLiNG, pick a release."
            : $"Release for {sel.Name}: none selected.";
        PrimaryActionButton.Content = "Search";
        PrimaryActionButton.IsEnabled = sel is not null;
        PrefixPath.Text = "—";
        ProtonPath.Text = "—";
        DotNetIndicator.Text = "—";
        VcIndicator.Text = "—";
        PrefixDiag.Text = "";
    }

    void SetFooter(string text, bool attention = false)
    {
        FooterStatus.Text = text;
        FooterStatus.Classes.Set("attention", attention);
    }

    private void OnRefreshLibrary(object sender, RoutedEventArgs e) => _ = RefreshLibraryAsync();
}
