using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using FlingLauncher.Linux;
using FlingLauncher.Services;

namespace FlingLauncher.Views;

/// <summary>Adds a manual local game entry: EXE paths plus an existing or newly created runtime profile.</summary>
public sealed class AddGameDialog : Window
{
    static readonly string NewProfileItem = "New profile…";

    readonly LibraryStore _store;
    readonly TextBox _name = new() { PlaceholderText = "Game name" };
    readonly TextBox _exe = new() { PlaceholderText = "/absolute/path/game.exe" };
    readonly TextBox _runningExe = new() { PlaceholderText = "Optional launcher stub EXE" };
    readonly ComboBox _profile = new();
    readonly TextBox _profileLabel = new() { PlaceholderText = "Profile label" };
    readonly TextBox _prefixRoot = new() { PlaceholderText = "/absolute/prefix (drive_c, system.reg, pfx)" };
    readonly TextBox _protonDir = new() { PlaceholderText = "/absolute/Proton directory (contains proton)" };
    readonly CheckBox _owned = new() { Content = "Create dedicated app-owned prefix (runs Prepare prefix)" };
    readonly TextBlock _error = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };

    public AddGameDialog(LibraryStore store)
    {
        _store = store;
        Title = "Add game";
        Width = 560;
        Height = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _profile.Items.Add(NewProfileItem);
        foreach (var profile in store.Profiles)
            _profile.Items.Add($"{profile.Label} — {profile.PrefixRoot}");
        _profile.SelectedIndex = 0;
        _profile.SelectionChanged += (_, _) => UpdateProfileFields();

        var fields = new StackPanel { Spacing = 8, Margin = new Thickness(16) };
        void Row(string label, Control control)
        {
            fields.Children.Add(new TextBlock { Text = label });
            fields.Children.Add(control);
        }
        Row("Name", _name);
        Row("Game EXE (absolute)", _exe);
        Row("Running EXE (optional)", _runningExe);
        Row("Runtime profile", _profile);
        Row("New profile label", _profileLabel);
        Row("New profile prefix root", _prefixRoot);
        Row("New profile Proton directory", _protonDir);
        fields.Children.Add(_owned);
        fields.Children.Add(_error);

        var save = new Button { Content = "Save" };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        save.Click += (_, _) => Save();
        cancel.Click += (_, _) => Close(null);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        fields.Children.Add(buttons);
        Content = new ScrollViewer { Content = fields };
        UpdateProfileFields();
    }

    void UpdateProfileFields()
    {
        var creating = _profile.SelectedIndex <= 0;
        _profileLabel.IsEnabled = creating;
        _prefixRoot.IsEnabled = creating && _owned.IsChecked != true;
        _protonDir.IsEnabled = creating;
        _owned.IsEnabled = creating;
    }

    void Save()
    {
        try
        {
            var name = _name.Text?.Trim() ?? "";
            if (name.Length == 0) { Fail("Enter a game name."); return; }
            if (!TryAbsoluteFile(_exe.Text, out var exe)) { Fail("Game EXE must be an existing absolute path."); return; }
            var running = "";
            if (!string.IsNullOrWhiteSpace(_runningExe.Text))
            {
                if (!TryAbsoluteFile(_runningExe.Text, out running)) { Fail("Running EXE must be an existing absolute path."); return; }
            }

            PrefixProfile? profile;
            if (_profile.SelectedIndex > 0)
            {
                profile = _store.Profiles[_profile.SelectedIndex - 1];
            }
            else
            {
                var label = _profileLabel.Text?.Trim() ?? "";
                if (label.Length == 0) { Fail("Enter a label for the new profile."); return; }
                var proton = _protonDir.Text?.Trim() ?? "";
                if (proton.Length == 0 || !Path.IsPathRooted(proton) || !Directory.Exists(proton)
                    || !File.Exists(Path.Combine(proton, "proton")))
                {
                    Fail("Proton directory must be an absolute installed Proton directory containing an executable `proton`.");
                    return;
                }
                var owned = _owned.IsChecked == true;
                var id = Guid.NewGuid();
                string prefix;
                if (owned)
                {
                    prefix = Library.OwnedPrefixRoot(id);
                }
                else
                {
                    prefix = _prefixRoot.Text?.Trim() ?? "";
                    if (!IsValidExistingPrefix(prefix))
                    {
                        Fail("Existing prefix must be absolute with drive_c, system.reg, and pfx resolving to itself or an inner prefix.");
                        return;
                    }
                }
                // Reuse an existing profile for the same canonical prefix; never register a second Proton.
                var identity = Library.CanonicalPrefixIdentity(prefix);
                if (identity is not null)
                {
                    var same = _store.Profiles.FirstOrDefault(p =>
                        Library.CanonicalPrefixIdentity(p.PrefixRoot) == identity);
                    if (same is not null)
                    {
                        if (Path.GetFullPath(same.ProtonDir) == Path.GetFullPath(proton))
                        {
                            profile = same;
                        }
                        else
                        {
                            Fail($"A profile for this prefix already uses a different Proton ({same.ProtonDir}); select it or choose another prefix.");
                            return;
                        }
                    }
                    else
                    {
                        profile = new PrefixProfile
                        {
                            Id = id, Label = label, PrefixRoot = prefix, ProtonDir = proton, Owned = owned,
                        };
                    }
                }
                else
                {
                    profile = new PrefixProfile
                    {
                        Id = id, Label = label, PrefixRoot = prefix, ProtonDir = proton, Owned = owned,
                    };
                }
                if (!_store.Profiles.Any(p => p.Id == profile.Id)) _store.Profiles.Add(profile);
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

    void Fail(string message) => _error.Text = message;

    static bool TryAbsoluteFile(string? raw, out string path)
    {
        path = raw?.Trim() ?? "";
        if (path.Length == 0 || !Path.IsPathRooted(path) || !File.Exists(path)) return false;
        path = Path.GetFullPath(path);
        return true;
    }

    static bool IsValidExistingPrefix(string prefix)
    {
        if (prefix.Length == 0 || !Path.IsPathRooted(prefix) || !Directory.Exists(prefix)) return false;
        if (!Directory.Exists(Path.Combine(prefix, "drive_c"))) return false;
        if (!File.Exists(Path.Combine(prefix, "system.reg"))) return false;
        var pfx = Path.Combine(prefix, "pfx");
        if (!File.Exists(pfx) && !Directory.Exists(pfx)) return false;
        var rootFull = LinuxProcess.Canonical(prefix);
        if (rootFull is null) return false;
        string? resolved = null;
        try
        {
            FileSystemInfo info = Directory.Exists(pfx) ? new DirectoryInfo(pfx) : new FileInfo(pfx);
            if (info.LinkTarget is not null)
                resolved = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
            else
                resolved = pfx;
        }
        catch { }
        if (resolved is null) return false;
        resolved = Path.GetFullPath(resolved).TrimEnd('/');
        return resolved == rootFull || resolved.StartsWith(rootFull + "/", StringComparison.Ordinal);
    }
}
