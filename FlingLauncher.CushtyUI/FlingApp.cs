using FlingLauncher.Linux;
using FlingLauncher.Services;
using IOPath = System.IO.Path;

namespace FlingLauncher.CushtyUI;

/// <summary>CushtyUI adapter over the Core <see cref="Workbench"/>: <c>Render()</c> (FlingApp.Render.cs)
/// describes workbench state, `[Command]`s forward to it. Shell-owned concerns stay here: theme,
/// the search/add-game editors, confirm transport (Workbench confirm intents become a rendered
/// Confirm whose answer completes a TaskCompletionSource), and the 3 s probe timer request.</summary>
public sealed partial class FlingApp : App
{
    readonly HttpClient _http = TrainerDownload.CreateClient();
    readonly bool _demoMode;

    public Workbench Model { get; }

    // CushtyUI text-field state objects (two-way field state; commands read .Value)
    readonly TextEditor _search = new("");
    readonly TextEditor _agExe = new("");
    readonly TextEditor _agName = new("");
    readonly TextEditor _agRunningExe = new("");
    readonly TextEditor _agProfileLabel = new("");
    readonly TextEditor _agPrefixRoot = new("");
    readonly TextEditor _agProtonDir = new("");

    bool _dark;

    // Confirm overlay state (rendered last in Render, like the Gallery pattern)
    ConfirmState? _confirm;

    // Add-game form state
    bool _addGameOpen;
    bool _agAdvancedOpen;
    int _agProfileIndex; // 0 = New profile, 1..N = existing Model.Profiles
    bool _agOwnedMode = true;
    List<(string Name, string Path)> _agInstalledProtons = [];
    string _agError = "";

    double _nextProbeAt = double.PositiveInfinity;

    public FlingApp()
        : this(initialDark: UiTheme.Load() != "light", seedDemo: false, initialStep: FlowStep.Trainer, initialModal: null)
    {
    }

    public FlingApp(bool initialDark, bool seedDemo, FlowStep initialStep, string? initialModal = null)
    {
        _demoMode = seedDemo;
        _dark = initialDark;
        Theme = initialDark ? Theme.Dark : Theme.Light;
        Model = new Workbench(
            _http,
            new ProcessHost(),
            req =>
            {
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _confirm = new ConfirmState(req.Title, req.Message, req.ConfirmLabel, req.Danger, tcs);
                return tcs.Task;
            },
            postedStatus: (text, attention) => Post(ShowStatusCommand(text, attention)));

        if (seedDemo)
        {
            Model.SeedDemoData(initialStep);
            if (string.Equals(initialModal, "addgame", StringComparison.OrdinalIgnoreCase))
                OpenAddGame();
            else if (string.Equals(initialModal, "confirm", StringComparison.OrdinalIgnoreCase))
            {
                _confirm = new ConfirmState(
                    T("confirm.run.title"),
                    F("confirm.run.body",
                        ("game", Model.Selected!.Name),
                        ("trainer", $"{Model.DownloadedTrainerDir}/trainer.exe"),
                        ("source", Model.SelectedRelease!.DownloadUrl),
                        ("targetLabel", T("prefix.label.prefix")),
                        ("target", Model.Prefix.PrefixPath),
                        ("sandboxNote", T("confirm.run.sandbox_linux"))),
                    T("confirm.run.button"),
                    false,
                    new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            }
        }
    }

    protected override async void Started(UiContext ui)
    {
        _nextProbeAt = Now + 3;
        if (!_demoMode)
            await Model.RefreshLibraryAsync();
    }

    public override void OnClosed(UiContext ui)
    {
        Model.Dispose();
        _http.Dispose();
        base.OnClosed(ui);
    }

    [Command]
    void ShowStatus(string text, bool attention) => Model.ApplyPostedStatus(text, attention);

    // ---- Localization & derived presentation strings ----

    static string T(string key) => Localization.T(key);

    static string F(string key, params (string Name, object? Value)[] args) =>
        Localization.F(key, args);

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

    [Command]
    void ToggleTheme()
    {
        _dark = !_dark;
        Theme = _dark ? Theme.Dark : Theme.Light;
        if (!_demoMode) UiTheme.Save(_dark ? "dark" : "light");
    }

    [Command]
    void ToggleLanguage()
    {
        Localization.Current.CycleLanguage(save: !_demoMode);
        if (!_demoMode) Model.RefreshPrefixState();
    }

    [Command]
    void FocusSearch()
    {
        if (_confirm is not null || _addGameOpen) return;
        Model.Step = FlowStep.Trainer;
        Focus("search");
    }

    [Command]
    void Escape()
    {
        if (_confirm is not null)
        {
            ResolveConfirm(false);
            return;
        }
        if (_addGameOpen)
        {
            _addGameOpen = false;
            return;
        }
        if (Model.SearchText.Length > 0)
        {
            Model.ClearSearch();
            return;
        }
        Model.ClearSelection();
    }

    [Command]
    void SearchChanged() => Model.SearchText = _search.Value;

    // ---- Library & rail forwards ----

    [Command]
    async void RefreshLibrary() => await Model.RefreshLibraryAsync();

    [Command]
    void ToggleShowHidden() => Model.SetShowHidden(!Model.ShowHidden);

    [Command]
    void ToggleHide(string key)
    {
        var row = Model.Rows.FirstOrDefault(g => g.Key == key);
        if (row is not null)
            Model.SetHidden(row, !row.Hidden);
    }

    [Command]
    void SelectGame(string key)
    {
        var row = Model.RailRows.FirstOrDefault(g => g.Key == key);
        if (row is not null && Model.Selected?.Key != row.Key)
            Model.Select(row, announceSelection: true);
    }

    [Command]
    void SelectStep(int step) => Model.Step = (FlowStep)Math.Clamp(step, 0, 3);

    [Command]
    void DismissWarnings() => Model.DismissWarnings();

    // ---- Step 1 forwards ----

    [Command]
    async void Search()
    {
        Model.SearchText = _search.Value;
        await Model.SearchAsync(refreshCatalog: false);
    }

    [Command]
    async void RefreshCatalog()
    {
        Model.SearchText = _search.Value;
        await Model.SearchAsync(refreshCatalog: true);
    }

    [Command]
    void SelectCatalogMatch(int idx) => Model.SelectCatalogMatch(idx);

    [Command]
    void SelectRelease(int idx)
    {
        if (idx >= 0 && idx < Model.Releases.Count)
            Model.SelectRelease(Model.Releases[idx]);
    }

    [Command]
    void SelectDownloaded(int idx)
    {
        if (idx >= 0 && idx < Model.Downloaded.Count)
            Model.SelectDownloaded(Model.Downloaded[idx]);
    }

    [Command]
    async void Download() => await Model.DownloadAsync();

    [Command]
    async void DeleteDownloaded(int idx)
    {
        if (idx >= 0 && idx < Model.Downloaded.Count)
            await Model.DeleteDownloadedAsync(Model.Downloaded[idx]);
    }

    [Command]
    async void DeleteAllDownloaded() => await Model.DeleteAllDownloadedAsync();

    // ---- Step 2/3/4 forwards ----

    [Command]
    async void PreparePrefix() => await Model.PreparePrefixAsync();

    [Command]
    async void Probe()
    {
        _nextProbeAt = Now + 3;
        await Model.ProbeTickAsync();
    }

    [Command]
    void CancelWait() => Model.CancelGameWait();

    [Command]
    async void StartGame() => await Model.StartGameAsync();

    [Command]
    async void PrimaryLaunch() => await Model.PrimaryLaunchAsync();

    [Command]
    void OpenFlingPage() => Model.OpenFlingPage();

    // ---- Confirm answers ----

    [Command]
    void ConfirmYes() => ResolveConfirm(true);

    [Command]
    void ConfirmNo() => ResolveConfirm(false);

    void ResolveConfirm(bool accepted)
    {
        var prompt = _confirm;
        _confirm = null;
        prompt?.Result.TrySetResult(accepted);
    }

    // ---- Add local game dialog (form fields shell-side; save via Workbench) ----

    [Command]
    void OpenAddGame()
    {
        if (Model.Busy) return;
        if (!_demoMode && !Model.ReloadStore()) return;
        _agExe.Value = "";
        _agName.Value = "";
        _agRunningExe.Value = "";
        _agAdvancedOpen = false;
        _agProfileIndex = 0;
        _agProfileLabel.Value = "";
        _agOwnedMode = true;
        _agPrefixRoot.Value = "";
        _agProtonDir.Value = "";
        _agError = "";
        _agInstalledProtons = OperatingSystem.IsWindows() || _demoMode
            ? [
                ("Proton - Experimental", "/home/deck/.steam/steam/steamapps/common/Proton - Experimental"),
                ("GE-Proton9-25", "/home/deck/.steam/compatibilitytools.d/GE-Proton9-25"),
              ]
            : PrefixPreparer.DiscoverInstalledProtons().ToList();
        _addGameOpen = true;
    }

    [Command]
    void CloseAddGame() => _addGameOpen = false;

    [Command]
    void AddGameEdited() => _agError = "";

    PrefixProfile? SelectedExistingProfile()
    {
        var idx = _agProfileIndex - 1;
        return idx >= 0 && idx < Model.Profiles.Count ? Model.Profiles[idx] : null;
    }

    [Command]
    void SelectProfile(int idx) => _agProfileIndex = idx;

    [Command]
    void SetOwned(bool owned) => _agOwnedMode = owned;

    [Command]
    void PickProton(string path) => _agProtonDir.Value = path;

    [Command]
    void ToggleAdvanced() => _agAdvancedOpen = !_agAdvancedOpen;

    [Command]
    async void BrowseGameExe()
    {
        var path = await PickExeAsync(T("add_game.picker.game_exe"));
        if (path is null) return;
        _agExe.Value = path;
        if (string.IsNullOrWhiteSpace(_agName.Value))
            _agName.Value = LocalGameValidation.SuggestGameName(path);
        if (string.IsNullOrWhiteSpace(_agProfileLabel.Value) && !string.IsNullOrWhiteSpace(_agName.Value))
            _agProfileLabel.Value = _agName.Value.Trim();
        _agError = "";
    }

    [Command]
    async void BrowseRunningExe()
    {
        var path = await PickExeAsync(T("add_game.picker.running_exe"));
        if (path is null) return;
        _agRunningExe.Value = path;
        _agError = "";
    }

    [Command]
    async void BrowsePrefixFolder()
    {
        var path = await PickFolderAsync(T("add_game.picker.prefix"));
        if (path is null) return;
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
        _agError = "";
    }

    [Command]
    async void BrowseProtonFolder()
    {
        var path = await PickFolderAsync(T("add_game.picker.proton"));
        if (path is null) return;
        _agProtonDir.Value = path;
        _agError = "";
    }

    async Task<string?> PickExeAsync(string title)
    {
        var answer = await ShowFileDialog(new FileDialog
        {
            Kind = FileDialogKind.Open,
            Title = title,
            Filters = [new FileFilter(T("add_game.picker.filter_exe"), "exe;EXE")],
        });
        return answer.Path;
    }

    async Task<string?> PickFolderAsync(string title)
    {
        var answer = await ShowFileDialog(new FileDialog
        {
            Kind = FileDialogKind.Folder,
            Title = title,
        });
        return answer.Path;
    }

    [Command]
    async void SaveAddGame()
    {
        var request = new AddLocalGameRequest(
            _agExe.Value, _agName.Value, _agRunningExe.Value,
            _agProfileIndex, _agProfileLabel.Value,
            _agOwnedMode, _agPrefixRoot.Value, _agProtonDir.Value);
        var result = await Model.AddLocalGameAsync(request);
        if (result.Ok)
            _addGameOpen = false;
        else
            _agError = result.Error ?? "";
    }
}
