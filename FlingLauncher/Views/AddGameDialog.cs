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

/// <summary>Adds a manual local game entry: EXE paths plus an existing or newly created runtime profile.
/// Collects fields into an <see cref="AddLocalGameRequest"/>; validation and persistence happen in
/// the Workbench (Core), whose error reopens this dialog with the typed values intact.</summary>
public sealed class AddGameDialog : Window
{
    readonly IReadOnlyList<PrefixProfile> _profiles;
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

    public AddGameDialog(IReadOnlyList<PrefixProfile> profiles,
        AddLocalGameRequest? initial = null, string? initialError = null,
        IReadOnlyList<(string Name, string Path)>? installedProtons = null)
    {
        _profiles = profiles;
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
        foreach (var profile in _profiles)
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
        save.Click += (_, _) => Close(new AddLocalGameRequest(
            _exe.Text ?? "", _name.Text ?? "", _runningExe.Text ?? "",
            _profile.SelectedIndex, _profileLabel.Text ?? "",
            _ownedMode.IsChecked == true, _prefixRoot.Text ?? "", _protonDir.Text ?? ""));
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

        if (initial is not null)
        {
            _exe.Text = initial.ExePath;
            _name.Text = initial.Name;
            _runningExe.Text = initial.RunningExe;
            _profileLabel.Text = initial.ProfileLabel;
            _prefixRoot.Text = initial.ExistingPrefix;
            if (initial.ProtonDir.Length > 0)
                SetProtonText(initial.ProtonDir);
            if (initial.ExistingProfileIndex > 0)
                _profile.SelectedIndex = Math.Min(initial.ExistingProfileIndex, _profiles.Count);
            _ownedMode.IsChecked = initial.OwnedMode;
            _existingMode.IsChecked = !initial.OwnedMode;
            if (initial.RunningExe.Length > 0)
            {
                _runningExeBody.IsVisible = true;
                _advancedChevronClosed.IsVisible = false;
                _advancedChevronOpen.IsVisible = true;
            }
        }
        if (!string.IsNullOrEmpty(initialError))
            Fail(initialError);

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
            _name.Text = LocalGameValidation.SuggestGameName(path);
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
        if (LocalGameValidation.TryNormalizeExistingPrefix(path, out var canonical, out _))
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

    // ---- Dynamic visibility ----

    void UpdateProfileFields()
    {
        var creating = _profile.SelectedIndex <= 0;
        _newProfilePanel.IsVisible = creating;
        _existingProfileSummary.IsVisible = !creating;
        if (!creating && _profile.SelectedIndex - 1 < _profiles.Count)
        {
            var selected = _profiles[_profile.SelectedIndex - 1];
            _existingPrefixText.Text = selected.PrefixRoot;
            _existingProtonText.Text = string.IsNullOrWhiteSpace(selected.ProtonDir)
                ? Localization.T("prefix.proton.not_set")
                : selected.ProtonDir;
        }
        var owned = _ownedMode.IsChecked == true;
        _ownedHintBox.IsVisible = creating && owned;
        _existingPrefixRow.IsVisible = creating && !owned;
    }

    // ---- Error display (validation itself lives in Workbench.AddLocalGameAsync) ----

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

}
