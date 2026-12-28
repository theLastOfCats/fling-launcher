using System.Diagnostics;
using AwAUI.Platform;
using AwAUI.Themes.Fluent;
using AwAUI.UI;
using FlingLauncher.Linux;
using FlingLauncher.Services;
using FlingLauncher.Windows;
using IOPath = System.IO.Path;

namespace FlingLauncher.AwAUI;

/// <summary>AwAUI adapter over the Core <see cref="Workbench"/>: markup renders workbench state,
/// handlers forward to it. Shell-owned concerns stay here: theme variant, the confirm overlay
/// (Workbench confirm intents answered through a TaskCompletionSource), and the add-game form
/// fields (validation/persistence live in Workbench.AddLocalGameAsync).</summary>
public partial class App
{
    readonly HttpClient _http = TrainerDownload.CreateClient();
    readonly bool _demoMode;

    public Workbench Model { get; }

    // Shell-only UI state
    readonly State<bool> _dark;
    readonly State<int> _langTick = new(0);
    readonly State<ConfirmState?> _confirm = new((ConfirmState?)null);
    readonly State<bool> _addGameOpen = new(false);
    readonly State<string> _searchQuery = new("");
    readonly State<bool> _agAdvancedOpen = new(false);
    readonly State<int> _agProfileIndex = new(0); // 0 = New profile, 1..N = existing Model.Profiles
    readonly State<string> _agExe = new("");
    readonly State<string> _agName = new("");
    readonly State<string> _agRunningExe = new("");
    readonly State<string> _agProfileLabel = new("");
    readonly State<bool> _agOwnedMode = new(true);
    readonly State<string> _agPrefixRoot = new("");
    readonly State<string> _agProtonDir = new("");
    readonly State<List<(string Name, string Path)>> _agInstalledProtons = new([]);
    readonly State<string> _agError = new("");

    Timer? _runningTimer;
    bool _disposed;

    public App() : this(initialDark: UiTheme.Load() != "light", seedDemo: false, initialStep: FlowStep.Trainer, initialModal: null)
    {
    }

    public App(bool initialDark, bool seedDemo, FlowStep initialStep, string? initialModal = null)
    {
        _demoMode = seedDemo;
        _dark = new State<bool>(initialDark);
        Model = new Workbench(
            _http,
            new ProcessHost(),
            req =>
            {
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                RunOnUi(() => _confirm.Value = new ConfirmState(req.Title, req.Message, req.ConfirmLabel, req.Danger, tcs));
                return tcs.Task;
            },
            postedStatus: (text, attention) => RunOnUi(() => ApplyPostedStatus(text, attention)));
        Model.Changed += OnModelChanged;

        if (seedDemo)
        {
            Model.SeedDemoData(initialStep);
            if (string.Equals(initialModal, "addgame", StringComparison.OrdinalIgnoreCase))
                OpenAddGameModal();
            else if (string.Equals(initialModal, "confirm", StringComparison.OrdinalIgnoreCase))
            {
                var sel = Model.Selected!;
                var rel = Model.SelectedRelease!;
                RunOnUi(() => _confirm.Value = new ConfirmState(
                    T("confirm.run.title"),
                    F("confirm.run.body",
                        ("game", sel.Name),
                        ("trainer", $"{Model.DownloadedTrainerDir}/trainer.exe"),
                        ("source", rel.DownloadUrl),
                        ("targetLabel", T("prefix.label.prefix")),
                        ("target", Model.Prefix.PrefixPath),
                        ("sandboxNote", T("confirm.run.sandbox_linux"))),
                    T("confirm.run.button"),
                    false,
                    new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)));
            }
        }
    }

    void ApplyPostedStatus(string text, bool attention) => Model.ApplyPostedStatus(text, attention);

    void OnModelChanged()
    {
        if (_searchQuery.Value != Model.SearchText)
            _searchQuery.Value = Model.SearchText;
        _langTick.Value++;
    }

    protected override void OnMount()
    {
        base.OnMount();
        if (Root is { } root)
            FluentTheme.SetVariant(root, _dark.Value ? FluentThemeVariant.Dark : FluentThemeVariant.Light);

        if (!_demoMode)
        {
            _ = Model.RefreshLibraryAsync();
            _runningTimer = new Timer(_ =>
            {
                if (_disposed) return;
                _ = Model.ProbeTickAsync();
            }, null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
        }
    }

    protected override void OnUnmount()
    {
        _disposed = true;
        _runningTimer?.Dispose();
        _runningTimer = null;
        Model.Changed -= OnModelChanged;
        Model.Dispose();
        _http.Dispose();
        base.OnUnmount();
    }

    void RunOnUi(Action action)
    {
        if (_disposed) return;
        if (Root?.Host?.Dispatcher is { } dispatcher)
            dispatcher.Post(action);
        else
            action();
    }

    // ---- Localization & styling helpers ----

    string T(string key)
    {
        _ = _langTick.Value;
        return Localization.T(key);
    }

    string F(string key, params (string Name, object? Value)[] args)
    {
        _ = _langTick.Value;
        return Localization.F(key, args);
    }

    string LangBadge() => Localization.Current.ShortBadge;

    string RootClass() => _dark.Value ? "app theme-dark" : "app theme-light";

    string RailItemClass(GameRow g) =>
        Model.Selected?.Key == g.Key ? "rail-item is-selected" : "rail-item";

    string StepTabClass(FlowStep step) =>
        Model.Step == step ? "step-tab is-active" : "step-tab";

    static string StepDotClass(bool ok, bool warn, bool current) =>
        ok ? "step-dot dot-ok" : warn ? "step-dot dot-warn" : current ? "step-dot dot-cur" : "step-dot";

    string ReleaseRowClass(Release rel) =>
        Model.SelectedRelease?.DownloadUrl == rel.DownloadUrl ? "list-row is-selected" : "list-row";

    string DownloadedRowClass(TrainerDownload.DownloadedTrainer dl) =>
        Model.DownloadedTrainerDir == dl.Dir ? "list-row is-selected" : "list-row";

    string StartButtonLabel()
    {
        if (Model.SelectedRunning) return T("game.start.running");
        return Model.Selected?.Id switch
        {
            GameId.Steam => T("game.start.steam"),
            GameId.Faugus => T("game.start.faugus"),
            _ => T("game.start.local"),
        };
    }

    string TrainerStepSub()
    {
        if (Model.Selected is null) return T("step.trainer.sub.select_game");
        if (Model.HasVerifiedTrainer()) return Model.SelectedRelease?.Label ?? T("step.trainer.sub.ready");
        if (Model.SelectedRelease is not null) return T("step.trainer.sub.ready_to_download");
        return T("step.trainer.sub.find_download");
    }

    string GameStepSub()
    {
        if (Model.Selected is null) return T("step.game.sub.not_running");
        if (Model.SelectedRunning) return T("step.game.sub.running");
        if (Model.WaitingForGame) return T("step.game.sub.waiting");
        return T("step.game.sub.not_running");
    }

    string LaunchStepSub()
    {
        if (Model.Selected is null) return T("step.launch.sub.attach");
        if (Model.IsAllReady()) return T("step.launch.sub.ready");
        if (!Model.HasVerifiedTrainer()) return T("step.launch.sub.download");
        if (Model.Prefix.NeedsFirstLaunch) return T("step.launch.sub.launch_once");
        if (!Model.Prefix.Ready) return T("step.launch.sub.prepare");
        return T("step.launch.sub.start_first");
    }

    string GameStepDescription()
    {
        if (Model.Selected is not { } sel) return T("game.desc.select");
        if (Model.SelectedRunning) return F("game.desc.running", ("game", sel.Name));
        if (Model.WaitingForGame) return F("game.desc.waiting", ("game", sel.Name));
        if (Model.Prefix.NeedsFirstLaunch) return F("game.desc.first_launch", ("game", sel.Name));
        return F(OperatingSystem.IsWindows() ? "game.desc.start_windows" : "game.desc.start", ("game", sel.Name));
    }

    // ---- Topbar actions & keyboard shortcuts ----

    void ToggleTheme()
    {
        _dark.Value = !_dark.Value;
        var theme = _dark.Value ? "dark" : "light";
        if (Root is { } root)
            FluentTheme.SetVariant(root, _dark.Value ? FluentThemeVariant.Dark : FluentThemeVariant.Light);
        if (!_demoMode) UiTheme.Save(theme);
    }

    void ToggleLanguage()
    {
        Localization.Current.CycleLanguage(save: !_demoMode);
        _langTick.Value++;
        if (!_demoMode) Model.RefreshPrefixState();
    }

    void OnRootKeyDown(KeyEvent e)
    {
        if (e.Key is "Escape")
        {
            if (_confirm.Value is not null)
            {
                ResolveConfirm(false);
                e.PreventDefault();
                return;
            }
            if (_addGameOpen.Value)
            {
                CloseAddGameModal();
                e.PreventDefault();
                return;
            }
            if (!string.IsNullOrEmpty(_searchQuery.Value))
            {
                _searchQuery.Value = "";
                Model.ClearSearch();
                e.PreventDefault();
                return;
            }
            Model.ClearSelection();
            e.PreventDefault();
        }
        else if ((e.Modifiers & KeyModifiers.Control) != 0 && (e.Key is "f" or "F"))
        {
            if (_confirm.Value is null && !_addGameOpen.Value)
            {
                Model.Step = FlowStep.Trainer;
                e.PreventDefault();
            }
        }
    }

    // ---- Library & rail forwards ----

    void OnRefreshLibraryClick() => _ = Model.RefreshLibraryAsync();

    void ToggleShowHidden() => Model.SetShowHidden(!Model.ShowHidden);

    void ToggleHideRow(GameRow row, PointerEvent e)
    {
        e.StopPropagation();
        Model.SetHidden(row, !row.Hidden);
    }

    void SelectGame(GameRow row)
    {
        if (Model.Selected?.Key == row.Key) return;
        Model.Select(row, announceSelection: true);
    }

    // ---- Step 1 forwards ----

    void OnSearchClick()
    {
        Model.SearchText = _searchQuery.Value;
        _ = Model.SearchAsync(refreshCatalog: false);
    }

    void OnRefreshCatalogClick()
    {
        Model.SearchText = _searchQuery.Value;
        _ = Model.SearchAsync(refreshCatalog: true);
    }

    void SelectCatalogMatch(int idx) => Model.SelectCatalogMatch(idx);

    void SelectRelease(Release release) => Model.SelectRelease(release);

    void SelectDownloaded(TrainerDownload.DownloadedTrainer download) => Model.SelectDownloaded(download);

    void OnDownloadClick() => _ = Model.DownloadAsync();

    void OnDeleteDownloadedClick(TrainerDownload.DownloadedTrainer download, PointerEvent e)
    {
        e.StopPropagation();
        _ = Model.DeleteDownloadedAsync(download);
    }

    void OnDeleteAllDownloadedClick() => _ = Model.DeleteAllDownloadedAsync();

    // ---- Step 2/3/4 forwards ----

    void OnPreparePrefixClick() => _ = Model.PreparePrefixAsync();

    void OnStartGameClick() => _ = Model.StartGameAsync();

    void CancelGameWait() => Model.CancelGameWait();

    void OnPrimaryLaunchClick() => _ = Model.PrimaryLaunchAsync();

    void OpenFlingPage() => Model.OpenFlingPage();

    // ---- Confirm overlay (shell transport for Workbench confirm intents) ----

    void ResolveConfirm(bool accepted)
    {
        var prompt = _confirm.Value;
        _confirm.Value = null;
        prompt?.Result.TrySetResult(accepted);
    }

    // ---- Add Local Game Modal (form fields shell-side; save via Workbench) ----

    void OpenAddGameModal()
    {
        if (Model.Busy) return;
        if (!_demoMode && !Model.ReloadStore()) return;
        _agExe.Value = "";
        _agName.Value = "";
        _agRunningExe.Value = "";
        _agAdvancedOpen.Value = false;
        _agProfileIndex.Value = 0;
        _agProfileLabel.Value = "";
        _agOwnedMode.Value = true;
        _agPrefixRoot.Value = "";
        _agProtonDir.Value = "";
        _agError.Value = "";
        _agInstalledProtons.Value = OperatingSystem.IsWindows() || _demoMode
            ? [
                ("Proton - Experimental", "/home/deck/.steam/steam/steamapps/common/Proton - Experimental"),
                ("GE-Proton9-25", "/home/deck/.steam/compatibilitytools.d/GE-Proton9-25"),
              ]
            : PrefixPreparer.DiscoverInstalledProtons().ToList();
        _addGameOpen.Value = true;
    }

    void CloseAddGameModal() => _addGameOpen.Value = false;

    PrefixProfile? SelectedExistingProfile()
    {
        var idx = _agProfileIndex.Value - 1;
        return idx >= 0 && idx < Model.Profiles.Count ? Model.Profiles[idx] : null;
    }

    async void BrowseGameExe()
    {
        var path = await PickExeAsync(T("add_game.picker.game_exe"));
        if (path is null) return;
        RunOnUi(() =>
        {
            _agExe.Value = path;
            if (string.IsNullOrWhiteSpace(_agName.Value))
                _agName.Value = LocalGameValidation.SuggestGameName(path);
            if (string.IsNullOrWhiteSpace(_agProfileLabel.Value) && !string.IsNullOrWhiteSpace(_agName.Value))
                _agProfileLabel.Value = _agName.Value.Trim();
            _agError.Value = "";
        });
    }

    async void BrowseRunningExe()
    {
        var path = await PickExeAsync(T("add_game.picker.running_exe"));
        if (path is null) return;
        RunOnUi(() => { _agRunningExe.Value = path; _agError.Value = ""; });
    }

    async void BrowsePrefixFolder()
    {
        var path = await PickFolderAsync(T("add_game.picker.prefix"));
        if (path is null) return;
        RunOnUi(() =>
        {
            if (LocalGameValidation.TryNormalizeExistingPrefix(path, out var canonical, out _))
            {
                _agPrefixRoot.Value = canonical;
                if (string.IsNullOrWhiteSpace(_agProtonDir.Value))
                {
                    var detected = PrefixPreparer.ProtonDirFromConfigInfo(canonical)
                        ?? PrefixPreparer.ProtonDirFromConfigInfo(IOPath.GetDirectoryName(canonical) ?? "");
                    if (detected is not null) _agProtonDir.Value = detected;
                }
            }
            else
            {
                _agPrefixRoot.Value = path;
            }
            _agError.Value = "";
        });
    }

    async void BrowseProtonFolder()
    {
        var path = await PickFolderAsync(T("add_game.picker.proton"));
        if (path is null) return;
        RunOnUi(() => { _agProtonDir.Value = path; _agError.Value = ""; });
    }

    async Task<string?> PickExeAsync(string title)
    {
        var filter = new FilePickerFileType(T("add_game.picker.filter_exe"));
        filter.Patterns.Add("*.exe");
        filter.Patterns.Add("*.EXE");
        var options = new FilePickerOptions { Title = title, AllowMultiple = false };
        options.FileTypes.Add(filter);
        var file = await Platform.Files.OpenFileAsync(options);
        return string.IsNullOrWhiteSpace(file?.Path) ? null : file.Path;
    }

    async Task<string?> PickFolderAsync(string title)
    {
        var folder = await Platform.Files.OpenFolderAsync(new FilePickerOptions { Title = title });
        return string.IsNullOrWhiteSpace(folder?.Path) ? null : folder.Path;
    }

    async void SaveAddGame()
    {
        var request = new AddLocalGameRequest(
            _agExe.Value, _agName.Value, _agRunningExe.Value,
            _agProfileIndex.Value, _agProfileLabel.Value,
            _agOwnedMode.Value, _agPrefixRoot.Value, _agProtonDir.Value);
        var result = await Model.AddLocalGameAsync(request);
        if (result.Ok)
            _addGameOpen.Value = false;
        else
            _agError.Value = result.Error ?? "";
    }
}
