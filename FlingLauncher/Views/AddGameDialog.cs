using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using FlingLauncher.Linux;
using FlingLauncher.Services;
using IOPath = System.IO.Path;

namespace FlingLauncher.Views;

/// <summary>Adds a manual local game entry: EXE paths plus an existing or newly created runtime profile.</summary>
public sealed class AddGameDialog : Window
{
    readonly LibraryStore _store;
    readonly IReadOnlyList<(string Name, string Path)> _installedProtons;

    readonly TextBox _exe = new() { Name = "GameExeBox", PlaceholderText = Localization.T("add_game.field.exe_placeholder") };
    readonly TextBox _name = new() { Name = "GameNameBox", PlaceholderText = Localization.T("add_game.field.name_placeholder") };
    readonly TextBox _runningExe = new() { Name = "RunningExeBox", PlaceholderText = Localization.T("add_game.advanced.placeholder") };
    readonly StackPanel _runningExeBody = new() { Spacing = 6, IsVisible = false };
    readonly Avalonia.Controls.Shapes.Path _advancedChevronClosed;
    readonly Avalonia.Controls.Shapes.Path _advancedChevronOpen;

    readonly ComboBox _profile = new() { Name = "ProfilePicker", HorizontalAlignment = HorizontalAlignment.Stretch };
    readonly Border _existingProfileSummary = new() { IsVisible = false, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(12, 10) };
    readonly SelectableTextBlock _existingPrefixText = new() { Classes = { "mono" }, TextWrapping = TextWrapping.Wrap };
    readonly SelectableTextBlock _existingProtonText = new() { Classes = { "mono" }, TextWrapping = TextWrapping.Wrap };

    readonly StackPanel _newProfilePanel = new() { Name = "NewProfilePanel", Spacing = 10 };
    readonly TextBox _profileLabel = new() { Name = "ProfileLabelBox", PlaceholderText = Localization.T("add_game.field.profile_label_placeholder") };
    readonly RadioButton _ownedMode = new() { Name = "OwnedPrefixRadio", Content = Localization.T("add_game.mode.owned"), GroupName = "PrefixMode", IsChecked = true };
    readonly RadioButton _existingMode = new() { Name = "ExistingPrefixRadio", Content = Localization.T("add_game.mode.existing"), GroupName = "PrefixMode" };
    readonly Border _ownedHintBox = new() { CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1), Padding = new Thickness(10, 8) };
    readonly StackPanel _existingPrefixRow = new() { Name = "ExistingPrefixRow", Spacing = 4, IsVisible = false };
    readonly TextBox _prefixRoot = new() { Name = "PrefixRootBox", PlaceholderText = Localization.T("add_game.field.existing_prefix_placeholder") };

    readonly ComboBox _protonPicker = new() { Name = "ProtonPicker", HorizontalAlignment = HorizontalAlignment.Stretch };
    readonly TextBox _protonDir = new() { Name = "ProtonDirBox", PlaceholderText = Localization.T("add_game.field.proton_dir_placeholder") };

    readonly Border _errorBanner = new() { Name = "ErrorBanner", IsVisible = false, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(12, 9) };
    readonly TextBlock _error = new() { Name = "ErrorText", TextWrapping = TextWrapping.Wrap, Classes = { "attention" }, FontSize = 12.5 };

    bool _syncingProtonPicker;

    public AddGameDialog(LibraryStore store, IReadOnlyList<(string Name, string Path)>? installedProtons = null)
    {
        _store = store;
        _installedProtons = installedProtons
            ?? (OperatingSystem.IsWindows() ? [] : PrefixPreparer.DiscoverInstalledProtons());

        Title = Localization.T("add_game.title");
        Width = 610;
        Height = OperatingSystem.IsWindows() ? 390 : 740;
        MinWidth = 480;
        MinHeight = OperatingSystem.IsWindows() ? 350 : 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _advancedChevronClosed = MakeChevron("M 4,2 L 8.5,6 L 4,10", visible: true);
        _advancedChevronOpen = MakeChevron("M 2,4 L 6,8.5 L 10,4", visible: false);

        // Bind semantic theme brushes dynamically so Light and Dark both match MainWindow.
        BindResource(_existingProfileSummary, Border.BackgroundProperty, "ThemeCardBrush");
        BindResource(_existingProfileSummary, Border.BorderBrushProperty, "ThemeBorderBrush");
        BindResource(_ownedHintBox, Border.BackgroundProperty, "ThemeCardBrush");
        BindResource(_ownedHintBox, Border.BorderBrushProperty, "ThemeBorderBrush");
        BindResource(_errorBanner, Border.BackgroundProperty, "ThemeAttentionSurfaceBrush");
        BindResource(_errorBanner, Border.BorderBrushProperty, "ThemeAttentionBorderBrush");

        // Populate profile selector
        _profile.Items.Add(Localization.T("add_game.profile.new"));
        foreach (var profile in store.Profiles)
            _profile.Items.Add($"{profile.Label} — {profile.PrefixRoot}");
        _profile.SelectedIndex = 0;
        _profile.SelectionChanged += (_, _) => UpdateProfileFields();

        _ownedMode.IsCheckedChanged += (_, _) => UpdateProfileFields();
        _existingMode.IsCheckedChanged += (_, _) => UpdateProfileFields();

        // Populate installed Proton picker (never auto-selects a build)
        _protonPicker.Items.Add(Localization.T("add_game.proton.pick_installed"));
        foreach (var (name, _) in _installedProtons)
            _protonPicker.Items.Add(name);
        _protonPicker.SelectedIndex = 0;
        _protonPicker.SelectionChanged += (_, _) =>
        {
            if (_syncingProtonPicker) return;
            if (_protonPicker.SelectedIndex > 0)
                _protonDir.Text = _installedProtons[_protonPicker.SelectedIndex - 1].Path;
        };

        // ---- Header ----
        var header = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(20, 15) };
        BindResource(header, Border.BackgroundProperty, "ThemeTopBarBrush");
        BindResource(header, Border.BorderBrushProperty, "ThemeBorderBrush");
        var headerStack = new StackPanel { Spacing = 3 };
        headerStack.Children.Add(new TextBlock { Text = Localization.T("add_game.title"), FontSize = 17, FontWeight = FontWeight.SemiBold });
        headerStack.Children.Add(new TextBlock
        {
            Text = OperatingSystem.IsWindows()
                ? Localization.T("add_game.subtitle.windows")
                : Localization.T("add_game.subtitle.linux"),
            Classes = { "muted" },
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
        });
        header.Child = headerStack;

        // ---- Card 1: Game ----
        var browseText = Localization.T("add_game.browse");
        var gameStack = new StackPanel { Spacing = 10 };
        gameStack.Children.Add(new TextBlock { Text = Localization.T("add_game.section.game"), Classes = { "section" } });
        gameStack.Children.Add(FieldRow(Localization.T("add_game.field.exe"), InputWithBrowse(_exe, browseText, BrowseGameExeAsync)));
        gameStack.Children.Add(FieldRow(Localization.T("add_game.field.name"), _name));

        // Optional Running EXE disclosure
        var advancedToggle = new Button
        {
            Classes = { "ghost" },
            Padding = new Thickness(4, 4),
            MinHeight = 26,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var advHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var chevronHost = new Grid { Width = 12, Height = 12 };
        chevronHost.Children.Add(_advancedChevronClosed);
        chevronHost.Children.Add(_advancedChevronOpen);
        advHeader.Children.Add(chevronHost);
        advHeader.Children.Add(new TextBlock { Text = Localization.T("add_game.advanced.toggle"), Classes = { "muted" }, FontSize = 12 });
        advancedToggle.Content = advHeader;
        advancedToggle.Click += (_, _) =>
        {
            var open = !_runningExeBody.IsVisible;
            _runningExeBody.IsVisible = open;
            _advancedChevronClosed.IsVisible = !open;
            _advancedChevronOpen.IsVisible = open;
        };
        _runningExeBody.Children.Add(new TextBlock
        {
            Text = Localization.T("add_game.advanced.hint"),
            Classes = { "muted" },
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
        });
        _runningExeBody.Children.Add(InputWithBrowse(_runningExe, browseText, BrowseRunningExeAsync));
        gameStack.Children.Add(advancedToggle);
        gameStack.Children.Add(_runningExeBody);
        var gameCard = Card(gameStack);

        // ---- Card 2: Runtime prefix ----
        var prefixStack = new StackPanel { Spacing = 12 };
        prefixStack.Children.Add(new TextBlock { Text = Localization.T("add_game.section.prefix"), Classes = { "section" } });
        prefixStack.Children.Add(FieldRow(Localization.T("add_game.field.profile"), _profile));

        // Existing profile summary (visible when an existing profile is selected)
        var summaryGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("70,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
        };
        var pLbl = new TextBlock { Text = Localization.T("prefix.label.prefix"), Classes = { "muted" }, FontSize = 12, Margin = new Thickness(0, 0, 8, 6) };
        Grid.SetRow(pLbl, 0); Grid.SetColumn(pLbl, 0);
        _existingPrefixText.Margin = new Thickness(0, 0, 0, 6);
        Grid.SetRow(_existingPrefixText, 0); Grid.SetColumn(_existingPrefixText, 1);
        var rLbl = new TextBlock { Text = Localization.T("prefix.label.proton"), Classes = { "muted" }, FontSize = 12, Margin = new Thickness(0, 0, 8, 0) };
        Grid.SetRow(rLbl, 1); Grid.SetColumn(rLbl, 0);
        Grid.SetRow(_existingProtonText, 1); Grid.SetColumn(_existingProtonText, 1);
        summaryGrid.Children.Add(pLbl);
        summaryGrid.Children.Add(_existingPrefixText);
        summaryGrid.Children.Add(rLbl);
        summaryGrid.Children.Add(_existingProtonText);
        _existingProfileSummary.Child = summaryGrid;
        prefixStack.Children.Add(_existingProfileSummary);

        // New profile controls (visible only when "New profile…" is selected)
        _newProfilePanel.Children.Add(FieldRow(Localization.T("add_game.field.profile_label"), _profileLabel));

        var modeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18 };
        modeRow.Children.Add(_ownedMode);
        modeRow.Children.Add(_existingMode);
        _newProfilePanel.Children.Add(modeRow);

        var ownedHintStack = new StackPanel { Spacing = 2 };
        ownedHintStack.Children.Add(new TextBlock
        {
            Text = Localization.T("add_game.owned_hint"),
            Classes = { "muted" },
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
        });
        _ownedHintBox.Child = ownedHintStack;
        _newProfilePanel.Children.Add(_ownedHintBox);

        _existingPrefixRow.Children.Add(new TextBlock { Text = Localization.T("add_game.field.existing_prefix"), Classes = { "muted" }, FontSize = 12 });
        _existingPrefixRow.Children.Add(InputWithBrowse(_prefixRoot, browseText, BrowsePrefixFolderAsync));
        _existingPrefixRow.Children.Add(new TextBlock
        {
            Text = Localization.T("add_game.existing_prefix_hint"),
            Classes = { "muted" },
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
        });
        _newProfilePanel.Children.Add(_existingPrefixRow);

        var protonStack = new StackPanel { Spacing = 6 };
        protonStack.Children.Add(new TextBlock { Text = Localization.T("add_game.field.proton_dir"), Classes = { "muted" }, FontSize = 12 });
        if (_installedProtons.Count > 0)
            protonStack.Children.Add(_protonPicker);
        protonStack.Children.Add(InputWithBrowse(_protonDir, browseText, BrowseProtonFolderAsync));
        _newProfilePanel.Children.Add(protonStack);

        prefixStack.Children.Add(_newProfilePanel);
        var prefixCard = Card(prefixStack);
        prefixCard.IsVisible = !OperatingSystem.IsWindows();

        // Error banner (hidden when empty)
        _errorBanner.Child = _error;

        var bodyStack = new StackPanel { Spacing = 12, Margin = new Thickness(20, 14) };
        bodyStack.Children.Add(gameCard);
        bodyStack.Children.Add(prefixCard);
        bodyStack.Children.Add(_errorBanner);
        var scroll = new ScrollViewer { Content = bodyStack };

        // ---- Pinned Footer ----
        var footer = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(20, 12) };
        BindResource(footer, Border.BackgroundProperty, "ThemeTopBarBrush");
        BindResource(footer, Border.BorderBrushProperty, "ThemeBorderBrush");
        var cancel = new Button { Name = "CancelButton", Content = Localization.T("confirm.cancel"), IsCancel = true };
        var save = new Button { Name = "SaveButton", Content = Localization.T("add_game.save"), IsDefault = true, Classes = { "primary" } };
        cancel.Click += (_, _) => Close(null);
        save.Click += (_, _) => Save();
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        footer.Child = buttons;

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Grid.SetRow(header, 0);
        Grid.SetRow(scroll, 1);
        Grid.SetRow(footer, 2);
        root.Children.Add(header);
        root.Children.Add(scroll);
        root.Children.Add(footer);
        Content = root;

        UpdateProfileFields();
    }

    Border Card(Control content)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(15, 13),
            Child = content,
        };
        BindResource(border, Border.BackgroundProperty, "ThemeSurfaceBrush");
        BindResource(border, Border.BorderBrushProperty, "ThemeBorderBrush");
        return border;
    }

    static StackPanel FieldRow(string label, Control control)
    {
        var group = new StackPanel { Spacing = 4 };
        group.Children.Add(new TextBlock { Text = label, Classes = { "muted" }, FontSize = 12 });
        group.Children.Add(control);
        return group;
    }

    static Grid InputWithBrowse(TextBox box, string buttonText, Func<Task> onBrowse)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(box, 0);
        var btn = new Button
        {
            Content = buttonText,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        btn.Click += async (_, _) => await onBrowse();
        Grid.SetColumn(btn, 1);
        grid.Children.Add(box);
        grid.Children.Add(btn);
        return grid;
    }

    Avalonia.Controls.Shapes.Path MakeChevron(string data, bool visible)
    {
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(data),
            Width = 12,
            Height = 12,
            Stretch = Stretch.Uniform,
            Fill = Brushes.Transparent,
            StrokeThickness = 1.6,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            IsVisible = visible,
        };
        BindResource(path, Shape.StrokeProperty, "ThemeMutedBrush");
        return path;
    }

    void BindResource(AvaloniaObject target, AvaloniaProperty property, string key) =>
        target.Bind(property, this.GetResourceObservable(key));

    // ---- File & Folder Pickers ----

    async Task BrowseGameExeAsync()
    {
        var path = await PickExeAsync(Localization.T("add_game.picker.game_exe"));
        if (path is null) return;
        _exe.Text = path;
        if (string.IsNullOrWhiteSpace(_name.Text))
            _name.Text = SuggestGameName(path);
        if (string.IsNullOrWhiteSpace(_profileLabel.Text) && !string.IsNullOrWhiteSpace(_name.Text))
            _profileLabel.Text = _name.Text.Trim();
        ClearError();
    }

    async Task BrowseRunningExeAsync()
    {
        var path = await PickExeAsync(Localization.T("add_game.picker.running_exe"));
        if (path is null) return;
        _runningExe.Text = path;
        ClearError();
    }

    async Task BrowsePrefixFolderAsync()
    {
        var path = await PickFolderAsync(Localization.T("add_game.picker.prefix"));
        if (path is null) return;
        if (TryNormalizeExistingPrefix(path, out var canonical, out _))
        {
            _prefixRoot.Text = canonical;
            // Auto-fill Proton directory when config_info is present in the prefix or its compatdata parent.
            if (string.IsNullOrWhiteSpace(_protonDir.Text))
            {
                var detectedProton = PrefixPreparer.ProtonDirFromConfigInfo(canonical)
                    ?? PrefixPreparer.ProtonDirFromConfigInfo(IOPath.GetDirectoryName(canonical) ?? "");
                if (detectedProton is not null)
                    SetProtonText(detectedProton);
            }
        }
        else
        {
            _prefixRoot.Text = path;
        }
        ClearError();
    }

    async Task BrowseProtonFolderAsync()
    {
        var path = await PickFolderAsync(Localization.T("add_game.picker.proton"));
        if (path is null) return;
        SetProtonText(path);
        ClearError();
    }

    void SetProtonText(string path)
    {
        _protonDir.Text = path;
        _syncingProtonPicker = true;
        var canonical = LinuxProcess.Canonical(path) ?? path.TrimEnd('/');
        var matchIdx = -1;
        for (var i = 0; i < _installedProtons.Count; i++)
        {
            if (string.Equals(_installedProtons[i].Path, canonical, StringComparison.Ordinal))
            {
                matchIdx = i + 1;
                break;
            }
        }
        _protonPicker.SelectedIndex = matchIdx > 0 ? matchIdx : 0;
        _syncingProtonPicker = false;
    }

    async Task<string?> PickExeAsync(string title)
    {
        if (StorageProvider is not { CanOpen: true } sp) return null;
        var files = await sp.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(Localization.T("add_game.picker.filter_exe")) { Patterns = ["*.exe", "*.EXE"] },
                FilePickerFileTypes.All,
            ],
        });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    async Task<string?> PickFolderAsync(string title)
    {
        if (StorageProvider is not { CanPickFolder: true } sp) return null;
        var folders = await sp.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
        });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    internal static string SuggestGameName(string exePath)
    {
        var stem = IOPath.GetFileNameWithoutExtension(exePath)?.Trim() ?? "";
        var generic = stem.Equals("game", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("launcher", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("start", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("play", StringComparison.OrdinalIgnoreCase);
        if (generic || stem.Length == 0)
        {
            var parent = IOPath.GetFileName(IOPath.GetDirectoryName(exePath) ?? "");
            if (!string.IsNullOrWhiteSpace(parent)) return parent;
        }
        return stem.Replace('_', ' ');
    }

    // ---- Dynamic visibility ----

    void UpdateProfileFields()
    {
        var creating = _profile.SelectedIndex <= 0;
        _newProfilePanel.IsVisible = creating;
        _existingProfileSummary.IsVisible = !creating;
        if (!creating && _profile.SelectedIndex - 1 < _store.Profiles.Count)
        {
            var selected = _store.Profiles[_profile.SelectedIndex - 1];
            _existingPrefixText.Text = selected.PrefixRoot;
            _existingProtonText.Text = string.IsNullOrWhiteSpace(selected.ProtonDir)
                ? Localization.T("prefix.proton.not_set")
                : selected.ProtonDir;
        }
        var owned = _ownedMode.IsChecked == true;
        _ownedHintBox.IsVisible = creating && owned;
        _existingPrefixRow.IsVisible = creating && !owned;
    }

    // ---- Validation & Save ----

    void Save()
    {
        try
        {
            ClearError();
            var name = _name.Text?.Trim() ?? "";
            if (!TryAbsoluteExe(_exe.Text, out var exe, out var exeError))
            {
                Fail(Localization.F("add_game.err.game_exe", ("error", exeError)));
                return;
            }
            if (name.Length == 0)
            {
                Fail(Localization.T("add_game.err.name_required"));
                return;
            }
            var running = "";
            if (!string.IsNullOrWhiteSpace(_runningExe.Text))
            {
                if (!TryAbsoluteExe(_runningExe.Text, out running, out var runError))
                {
                    Fail(Localization.F("add_game.err.running_exe", ("error", runError)));
                    return;
                }
            }

            if (OperatingSystem.IsWindows())
            {
                _store.LocalGames.Add(new LocalGame
                {
                    Id = Guid.NewGuid(),
                    Name = name,
                    GameExe = exe,
                    RunningExe = running,
                    ProfileId = Guid.Empty,
                });
                Close(_store);
                return;
            }

            PrefixProfile profile;
            if (_profile.SelectedIndex > 0)
            {
                profile = _store.Profiles[_profile.SelectedIndex - 1];
            }
            else
            {
                var label = _profileLabel.Text?.Trim() ?? "";
                if (label.Length == 0) label = name;
                var proton = _protonDir.Text?.Trim() ?? "";
                if (proton.Length == 0 || !IOPath.IsPathRooted(proton) || !Directory.Exists(proton)
                    || !File.Exists(IOPath.Combine(proton, "proton")))
                {
                    Fail(Localization.T("status.choose_proton_dir"));
                    return;
                }
                proton = LinuxProcess.Canonical(proton) ?? IOPath.GetFullPath(proton).TrimEnd('/');
                var owned = _ownedMode.IsChecked == true;
                var id = Guid.NewGuid();
                string prefix;
                if (owned)
                {
                    prefix = Library.OwnedPrefixRoot(id);
                }
                else
                {
                    var rawPrefix = _prefixRoot.Text?.Trim() ?? "";
                    if (!TryNormalizeExistingPrefix(rawPrefix, out prefix, out var prefixError))
                    {
                        Fail(prefixError);
                        return;
                    }
                }

                // Reuse an existing profile for the same canonical prefix; never register a conflicting Proton.
                var identity = Library.CanonicalPrefixIdentity(prefix);
                PrefixProfile? same = identity is null
                    ? null
                    : _store.Profiles.FirstOrDefault(p => Library.CanonicalPrefixIdentity(p.PrefixRoot) == identity);
                if (same is not null)
                {
                    var sameProton = string.IsNullOrWhiteSpace(same.ProtonDir)
                        ? ""
                        : (LinuxProcess.Canonical(same.ProtonDir) ?? IOPath.GetFullPath(same.ProtonDir).TrimEnd('/'));
                    if (sameProton == proton)
                    {
                        profile = same;
                    }
                    else if (sameProton.Length == 0)
                    {
                        var updated = same with { ProtonDir = proton };
                        var idx = _store.Profiles.FindIndex(p => p.Id == same.Id);
                        if (idx >= 0) _store.Profiles[idx] = updated;
                        profile = updated;
                    }
                    else
                    {
                        Fail(Localization.F("add_game.err.proton_conflict", ("proton", same.ProtonDir)));
                        return;
                    }
                }
                else
                {
                    profile = new PrefixProfile
                    {
                        Id = id, Label = label, PrefixRoot = prefix, ProtonDir = proton, Owned = owned,
                    };
                    _store.Profiles.Add(profile);
                }
            }

            _store.LocalGames.Add(new LocalGame
            {
                Id = Guid.NewGuid(),
                Name = name,
                GameExe = exe,
                RunningExe = running,
                ProfileId = profile.Id,
            });
            Close(_store);
        }
        catch (Exception e)
        {
            Fail(e.Message);
        }
    }

    void Fail(string message)
    {
        _error.Text = message;
        _errorBanner.IsVisible = true;
    }

    void ClearError()
    {
        _error.Text = "";
        _errorBanner.IsVisible = false;
    }

    internal static bool TryAbsoluteExe(string? raw, out string path, out string error)
    {
        path = raw?.Trim() ?? "";
        error = "";
        if (path.Length == 0 || !IOPath.IsPathRooted(path) || !File.Exists(path))
        {
            error = Localization.T("add_game.err.exe_abs");
            return false;
        }
        if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            error = Localization.T("add_game.err.exe_ext");
            return false;
        }
        path = IOPath.GetFullPath(path);
        return true;
    }

    internal static bool IsValidExistingPrefix(string prefix) =>
        TryNormalizeExistingPrefix(prefix, out _, out _);

    /// <summary>Validates an existing prefix directory and normalizes compatdata wrappers to their inner pfx.
    /// Accepts standard Wine/Proton prefixes (drive_c + system.reg, with or without an inner pfx -> . symlink)
    /// as well as Steam/UMU compatdata folders holding pfx/drive_c + pfx/system.reg.</summary>
    internal static bool TryNormalizeExistingPrefix(string prefix, out string canonical, out string error)
    {
        canonical = "";
        error = "";
        if (string.IsNullOrWhiteSpace(prefix) || !IOPath.IsPathRooted(prefix) || !Directory.Exists(prefix))
        {
            error = Localization.T("add_game.err.prefix_abs");
            return false;
        }
        var rootFull = LinuxProcess.Canonical(prefix);
        if (rootFull is null)
        {
            error = Localization.T("add_game.err.prefix_resolve");
            return false;
        }

        // Case 1: direct Wine/Proton prefix (drive_c + system.reg)
        if (Directory.Exists(IOPath.Combine(rootFull, "drive_c"))
            && File.Exists(IOPath.Combine(rootFull, "system.reg")))
        {
            var innerPfx = IOPath.Combine(rootFull, "pfx");
            if (File.Exists(innerPfx) || Directory.Exists(innerPfx))
            {
                var info = Directory.Exists(innerPfx) ? (FileSystemInfo)new DirectoryInfo(innerPfx) : new FileInfo(innerPfx);
                var target = info.LinkTarget is not null
                    ? info.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                    : innerPfx;
                var resolved = target is null ? null : LinuxProcess.Canonical(target);
                if (!string.Equals(resolved, rootFull, StringComparison.Ordinal))
                {
                    error = Localization.T("add_game.err.prefix_inner_pfx");
                    return false;
                }
            }
            canonical = rootFull;
            return true;
        }

        // Case 2: compatdata wrapper containing pfx/{drive_c, system.reg}
        var nestedPfx = IOPath.Combine(rootFull, "pfx");
        var nestedCanonical = LinuxProcess.Canonical(nestedPfx);
        if (nestedCanonical is not null
            && Directory.Exists(IOPath.Combine(nestedCanonical, "drive_c"))
            && File.Exists(IOPath.Combine(nestedCanonical, "system.reg")))
        {
            canonical = nestedCanonical;
            return true;
        }

        error = Localization.T("add_game.err.prefix_missing_files");
        return false;
    }
}
