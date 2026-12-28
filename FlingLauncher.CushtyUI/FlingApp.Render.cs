using FlingLauncher.Services;

namespace FlingLauncher.CushtyUI;

/// <summary>Window description for the CushtyUI shell. Render mirrors the Avalonia/AwAUI workbench:
/// top bar, game rail, detail pane with the 4-step flow, footer status, then open dialogs last.</summary>
public sealed partial class FlingApp
{
    string? _hostLanguage;

    /// <summary>Headless scripts can switch the host language (`lang ru`); mirror that into Core once, without
    /// overriding the saved Core preference with the OS locale the host started with.</summary>
    void SyncLanguage()
    {
        var lang = Language;
        if (_hostLanguage is null)
        {
            _hostLanguage = lang;
            return;
        }
        if (string.Equals(lang, _hostLanguage, StringComparison.Ordinal)) return;
        _hostLanguage = lang;
        if (string.IsNullOrEmpty(lang)) return;
        var code = lang.ToLowerInvariant().Replace('_', '-');
        if (!Localization.Current.IsSupported(code))
            code = code.Split('-')[0];
        if (Localization.Current.IsSupported(code) && Localization.Current.Language != code)
            Localization.Current.SetLanguage(code, save: false);
    }

    protected override void Render()
    {
        SyncLanguage();
        if (Model.Selected is not null && !_demoMode)
            At(_nextProbeAt, ProbeCommand);
        Shortcut(Keys.F, KeyModifiers.Ctrl, FocusSearchCommand);
        Shortcut(Keys.Escape, EscapeCommand);

        using (Content(T("app.name")).Gap(0))
        {
            TopBar();
            using (Row().Grow().PadX(20).PadY(16).Gap(16))
            {
                Rail();
                Detail();
            }
            Footer();
        }

        if (_confirm is { } prompt)
        {
            Confirm(
                prompt.Title,
                prompt.Message,
                prompt.ConfirmLabel,
                ConfirmYesCommand,
                ConfirmNoCommand,
                prompt.Danger ? ButtonKind.Destructive : ButtonKind.Primary);
        }

        if (_addGameOpen)
            AddGameDialog();
    }

    Container<Command> Surface() =>
        Column().Fill(Colors.Surface).Border(1, Colors.Border).Radius(10).Pad(18);

    void Pill(string text)
    {
        using (Row().Radius(8).Border(1, Colors.Border).PadX(8).PadY(2))
            Text(text).Small().Muted();
    }

    void PillOk(string text)
    {
        using (Row().Radius(8).Fill(Colors.SuccessFill).PadX(8).PadY(2))
            Text(text).Small().TextColor(Colors.Success);
    }

    void PillWarn(string text)
    {
        using (Row().Radius(8).Fill(Colors.Tint(Colors.Warning, 0.15f)).PadX(8).PadY(2))
            Text(text).Small().TextColor(Colors.Warning);
    }

    void TopBar()
    {
        using (Row().PadX(20).PadY(12).Gap(10).ItemsCenter().BorderBottom(1, Colors.Border))
        {
            using (Row().Size(30).Radius(7).Fill(Colors.Selection).Border(1, Colors.Border).Pad(4))
                Text("FL").Small().Bold();
            using (Column().Gap(1))
            {
                Text(T("app.name")).Title().Bold();
                Text(T(OperatingSystem.IsWindows() ? "app.subtitle.windows" : "app.subtitle.linux")).Muted().Small();
            }
            Box().Grow();

            var langTip = F("topbar.language.tooltip", ("next", Localization.Current.NextLanguage.NativeName));
            Button(Localization.Current.ShortBadge, ToggleLanguageCommand, ButtonKind.Ghost, label: langTip)
                .Tooltip(langTip)
                .Disabled(Model.Busy);

            var themeTip = T(_dark ? "topbar.theme.tooltip_light" : "topbar.theme.tooltip_dark");
            Button(_dark ? "☀" : "☾", ToggleThemeCommand, ButtonKind.Ghost, label: themeTip)
                .Tooltip(themeTip);

            Box().Width(1).Height(20).Fill(Colors.Border);
            Button(T("topbar.refresh_library"), RefreshLibraryCommand).Disabled(Model.Busy);
            Button(T("topbar.add_game"), OpenAddGameCommand).Disabled(Model.Busy);
        }
    }

    void Rail()
    {
        using (Column().Width(268).Fill(Colors.Surface).Border(1, Colors.Border).Radius(10).Pad(10).Gap(10))
        {
            using (Row().ItemsCenter().Gap(8))
            {
                Text(T("rail.games")).Bold().Grow();
                Pill(Model.RailRows.Count.ToString());
            }
            Checkbox(
                Model.ShowHidden ? F("rail.show_hidden_count", ("count", Model.HiddenCount())) : T("rail.show_hidden"),
                Model.ShowHidden,
                ToggleShowHiddenCommand);

            var visible = Model.RailRows;
            if (visible.Count == 0)
            {
                Text(T("status.add_game_to_begin")).Muted().Wrap();
            }
            else
            {
                using (ListBox(label: T("rail.games")).Grow().ScrollY())
                {
                    foreach (var g in visible)
                    {
                        using (ListItem(Model.Selected?.Key == g.Key, SelectGameCommand(g.Key), id: g.Key))
                        {
                            using (Column().Gap(2).PadX(6).PadY(6))
                            {
                                using (Row().Gap(8).ItemsCenter())
                                {
                                    Text(g.Name).Ellipsis().Grow();
                                    var tip = T(g.Hidden ? "rail.tooltip.unhide" : "rail.tooltip.hide");
                                    Button(tip, ToggleHideCommand(g.Key), ButtonKind.Ghost, label: tip, id: "hide")
                                        .Tooltip(tip)
                                        .Disabled(Model.Busy);
                                }
                                using (Row().Gap(6))
                                {
                                    Pill(g.Kind);
                                    if (g.Hidden)
                                        PillWarn(T("rail.badge.hidden"));
                                    if (Model.Selected?.Key == g.Key && Model.SelectedRunning)
                                        PillOk(T("game.running_badge"));
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    void Detail()
    {
        using (Column().Grow().Gap(14).PadEnd(8).ScrollY())
        {
            if (Model.Warnings.Count > 0 && !Model.WarningsDismissed)
            {
                var text = string.Join("\n", Model.Warnings.Take(6))
                    + (Model.Warnings.Count > 6 ? "\n" + F("warnings.more", ("count", Model.Warnings.Count - 6)) : "");
                using (Row().Radius(10).Border(1, Colors.Border).Fill(Colors.Tint(Colors.Warning, 0.15f)).Pad(12).Gap(10))
                {
                    using (Column().Grow().Gap(3))
                    {
                        Text(T("warnings.title")).Bold().TextColor(Colors.Warning);
                        Text(text).Wrap().TextColor(Colors.Warning);
                    }
                    Button(T("warnings.dismiss"), DismissWarningsCommand, ButtonKind.Ghost);
                }
            }

            using (Row().Gap(10))
            {
                using (Column().Grow().Gap(4))
                {
                    using (Row().Gap(8).ItemsCenter())
                    {
                        Text(Model.Selected?.Name ?? T("header.library")).Title().Bold();
                        if (Model.Selected is { } selHdr)
                            Pill(selHdr.Kind);
                    }
                    Text(Model.Selected is { } s
                            ? F(s.Hidden ? "header.entry_subtitle_hidden" : "header.entry_subtitle", ("kind", s.Kind))
                            : T("header.empty_subtitle"))
                        .Muted()
                        .Wrap();
                }
                var flingTip = T("header.fling_page.tooltip");
                Button(T("header.fling_page"), OpenFlingPageCommand, ButtonKind.Ghost, label: flingTip)
                    .Tooltip(flingTip)
                    .Disabled(Model.Selected is null);
            }

            Stepper();

            if (Model.Working)
                Spinner();

            switch (Model.Step)
            {
                case FlowStep.Trainer: StepTrainer(); break;
                case FlowStep.Prefix: StepPrefix(); break;
                case FlowStep.Game: StepGame(); break;
                case FlowStep.Launch: StepLaunch(); break;
            }
        }
    }

    void Stepper()
    {
        using (Row().Gap(8))
        {
            StepTab("step-trainer", 0, T("step.trainer.title"), TrainerStepSub(), Model.HasVerifiedTrainer(), false);
            Text(">").Muted();
            StepTab("step-prefix", 1,
                T(OperatingSystem.IsWindows() ? "step.prefix.title_windows" : "step.prefix.title"),
                Model.Selected is null ? T("step.prefix.sub.check") : Model.Prefix.Summary,
                Model.Prefix.Ready,
                Model.Selected is not null && !Model.Prefix.Ready);
            Text(">").Muted();
            StepTab("step-game", 2, T("step.game.title"), GameStepSub(), Model.SelectedRunning, false);
            Text(">").Muted();
            StepTab("step-launch", 3, T("step.launch.title"), LaunchStepSub(), Model.IsAllReady(), false);
        }
    }

    void StepTab(string id, int idx, string title, string sub, bool ok, bool warn)
    {
        var current = Model.Step == (FlowStep)idx;
        using (Column(id: id).Grow().Gap(3).Pad(10).Radius(10)
            .Fill(current ? Colors.Selection : Colors.Surface)
            .Border(1, current ? Colors.Accent : Colors.Border)
            .OnClick(SelectStepCommand(idx)))
        {
            using (Row().Gap(7).ItemsCenter())
            {
                if (ok)
                {
                    Text("✓")
                        .Small()
                        .Bold()
                        .Fill(Colors.SuccessFill)
                        .Radius(11)
                        .Border(1, Colors.Border)
                        .PadX(7)
                        .PadY(2);
                }
                else
                {
                    Text($"{idx + 1}")
                        .Small()
                        .Bold()
                        .Fill(warn ? Colors.Tint(Colors.Warning, 0.15f) : Colors.RaisedSurface)
                        .Radius(11)
                        .Border(1, Colors.Border)
                        .PadX(7)
                        .PadY(2);
                }
                Text(title).Bold();
            }
            Text(sub).Muted().Small().Ellipsis();
        }
    }

    void StepTrainer()
    {
        using (Surface().Gap(12))
        {
            using (Row().ItemsCenter().Gap(8))
            {
                Text(T("trainer.heading")).Bold().Grow();
                if (Model.Releases.Count > 0)
                    Pill(Model.Releases.Count.ToString());
                Button(T("trainer.refresh_catalog"), RefreshCatalogCommand, ButtonKind.Ghost, label: T("trainer.refresh_catalog"))
                    .Disabled(Model.Selected is null || Model.Busy);
            }

            if (_search.Value != Model.SearchText)
                _search.Value = Model.SearchText;
            using (Row().Gap(8))
            {
                SearchField(
                        _search,
                        Model.Selected is { } sg ? F("trainer.search.placeholder_game", ("game", sg.Name)) : T("trainer.search.placeholder_empty"),
                        id: "search")
                    .Grow()
                    .OnChange(SearchChangedCommand)
                    .Disabled(Model.Selected is null || Model.Busy);
                var searchAccent = Model.Selected is not null && !Model.HasVerifiedTrainer() && Model.SelectedRelease is null;
                Button(T("trainer.search.button"), SearchCommand,
                        searchAccent ? ButtonKind.Primary : ButtonKind.Standard)
                    .Disabled(Model.Selected is null || Model.Busy);
            }

            if (Model.CatalogMatches.Count > 1)
            {
                Text(T("trainer.matched_page")).Muted().Small();
                using (Row().Gap(6).Wrap())
                {
                    for (int i = 0; i < Model.CatalogMatches.Count; i++)
                    {
                        var entry = Model.CatalogMatches[i];
                        Button(entry.Title, SelectCatalogMatchCommand(i),
                                i == Model.SelectedMatchIndex ? ButtonKind.Primary : ButtonKind.Standard,
                                id: entry.Slug);
                    }
                }
            }

            if (Model.Releases.Count == 0)
            {
                Text(T("trainer.releases.empty")).Muted();
            }
            else
            {
                using (ListBox(label: T("trainer.heading")).MaxHeight(180))
                {
                    for (int i = 0; i < Model.Releases.Count; i++)
                    {
                        var rel = Model.Releases[i];
                        using (ListItem(Model.SelectedRelease?.DownloadUrl == rel.DownloadUrl, SelectReleaseCommand(i), id: i))
                            Text(rel.Label).Wrap().PadX(6).PadY(4);
                    }
                }
            }

            if (Model.Selected is not null && Model.SelectedRelease is { } dlRel && !Model.HasVerifiedTrainer())
            {
                using (Row().Gap(10).ItemsCenter().BorderTop(1, Colors.Border).PadTop(10))
                {
                    using (Column().Grow().Gap(2))
                    {
                        Text(T("trainer.selected_release")).Muted().Small();
                        Text(dlRel.Label).Bold().Wrap();
                    }
                    Button(T("trainer.download_button"), DownloadCommand, ButtonKind.Primary).Disabled(Model.Busy);
                }
            }

            Box().Height(1).Fill(Colors.Border);

            using (Row().ItemsCenter().Gap(8))
            {
                Text(T("trainer.downloaded.heading")).Bold().Grow();
                if (Model.Downloaded.Count > 0)
                    Button(T("trainer.downloaded.delete_all"), DeleteAllDownloadedCommand, ButtonKind.Link, label: T("trainer.downloaded.delete_all"))
                        .TextColor(Colors.Error)
                        .Disabled(Model.Busy);
            }

            if (Model.Downloaded.Count == 0)
            {
                Text(T("trainer.downloaded.empty")).Muted();
            }
            else
            {
                using (ListBox(label: T("trainer.downloaded.heading")).MaxHeight(160))
                {
                    for (int i = 0; i < Model.Downloaded.Count; i++)
                    {
                        var dl = Model.Downloaded[i];
                        using (ListItem(Model.DownloadedTrainerDir == dl.Dir, SelectDownloadedCommand(i), id: dl.Dir))
                        {
                            using (Row().Gap(8).ItemsCenter().PadX(6).PadY(4))
                            {
                                Text(dl.Record.Label).Wrap().Grow();
                                var tip = T("confirm.delete.button");
                                Button(Icons.Close, DeleteDownloadedCommand(i), label: tip, id: "del")
                                    .Tooltip(tip)
                                    .Disabled(Model.Busy);
                            }
                        }
                    }
                }
            }
        }
    }

    void StepPrefix()
    {
        using (Surface().Gap(12))
        {
            using (Row().ItemsCenter().Gap(8))
            {
                Text(T(OperatingSystem.IsWindows() ? "prefix.heading_windows" : "prefix.heading")).Bold().Grow();
                if (Model.Prefix.BadgeLabel is { } badge)
                {
                    if (Model.Prefix.BadgeOk) PillOk(badge);
                    else if (Model.Prefix.BadgeWarn) PillWarn(badge);
                    else Pill(badge);
                }
            }

            KvRow(T(OperatingSystem.IsWindows() ? "prefix.label.game_folder" : "prefix.label.prefix"), Model.Prefix.PrefixPath);
            if (!OperatingSystem.IsWindows())
                KvRow(T("prefix.label.proton"), Model.Prefix.ProtonPath);
            KvIndicator(".NET 4.8", Model.Prefix.DotNetLabel, Model.Prefix.DotNetOk, Model.Prefix.DotNetWarn);
            KvIndicator("VC++ 2022", Model.Prefix.VcLabel, Model.Prefix.VcOk, Model.Prefix.VcWarn);

            if (Model.Prefix.DiagText.Length > 0)
                Text(Model.Prefix.DiagText).Muted().Wrap();

            Box().Height(1).Fill(Colors.Border);

            using (Row().Gap(8))
            {
                if (!OperatingSystem.IsWindows())
                {
                    var accent = Model.Selected is not null && !Model.Prefix.Ready && Model.Prefix.CanPrepare && !Model.SelectedRunning;
                    var tip = Model.SelectedRunning
                        ? T("prefix.tooltip.close_game")
                        : Model.Prefix.Ready ? T("prefix.tooltip.already_ready") : null;
                    Button(Model.Busy ? T("prefix.preparing_button") : T("prefix.prepare_button"),
                            PreparePrefixCommand,
                            accent ? ButtonKind.Primary : ButtonKind.Standard)
                        .Tooltip(tip)
                        .Disabled(Model.Selected is null || Model.Busy || Model.SelectedRunning || Model.Prefix.Ready);
                }
                if (Model.Selected is not null && Model.Prefix.Ready)
                    Button(T("prefix.continue_to_game"), SelectStepCommand(2), ButtonKind.Ghost);
            }
        }
    }

    void KvRow(string key, string value)
    {
        using (Row().Gap(10).ItemsCenter())
        {
            Text(key).Muted().Width(140);
            Text(value).Wrap().Grow().Font(FontId.Monospace);
        }
    }

    void KvIndicator(string key, string label, bool ok, bool warn)
    {
        using (Row().Gap(10).ItemsCenter())
        {
            Text(key).Muted().Width(140);
            if (ok) PillOk(label);
            else if (warn) PillWarn(label);
            else Pill(label);
        }
    }

    void StepGame()
    {
        using (Surface().Gap(12))
        {
            using (Row().ItemsCenter().Gap(8))
            {
                Text(T("game.heading")).Bold().Grow();
                if (Model.SelectedRunning)
                    PillOk(T("game.running_badge"));
            }
            Text(GameStepDescription()).Muted().Wrap();
            using (Row().Gap(8))
            {
                var accent = Model.Selected is not null && !Model.SelectedRunning
                    && ((Model.HasVerifiedTrainer() && Model.Prefix.Ready) || Model.Prefix.NeedsFirstLaunch);
                Button(StartButtonLabel(), StartGameCommand,
                        accent ? ButtonKind.Primary : ButtonKind.Standard)
                    .Disabled(Model.Selected is null || Model.Busy || Model.SelectedRunning);
                if (Model.WaitingForGame)
                    Button(T("game.cancel_wait"), CancelWaitCommand, ButtonKind.Ghost);
                if (Model.Selected is not null && Model.SelectedRunning && Model.HasVerifiedTrainer() && Model.Prefix.Ready)
                    Button(T("game.continue_to_launch"), SelectStepCommand(3), ButtonKind.Ghost);
            }
        }
    }

    void StepLaunch()
    {
        using (Surface().Gap(12).Fill(Colors.RaisedSurface))
        {
            Text(T("launch.heading")).Bold();
            if (Model.Selected is null)
            {
                Text(T("launch.signature.empty")).Wrap().Bold();
            }
            else if (Model.SelectedRelease is { } sr)
            {
                Text($"{Model.Selected.Name} — {sr.Label}").Wrap().Bold();
            }
            else
            {
                Text(F("launch.signature.none", ("game", Model.Selected.Name))).Wrap().Bold();
            }

            // Trainer check
            var trainerOk = Model.HasVerifiedTrainer();
            var trainerText = trainerOk
                ? F("launch.check.trainer_ready", ("label", Model.SelectedRelease?.Label))
                : Model.SelectedRelease is { } r
                    ? F("launch.check.trainer_not_downloaded", ("label", r.Label))
                    : T("launch.check.trainer_none");
            using (Row().Gap(10).ItemsCenter())
            {
                Text(trainerText).Grow().Wrap().TextColor(trainerOk ? Colors.Success : Colors.MutedText);
                if (Model.Selected is not null && !trainerOk)
                    Button(T("launch.fix.trainer"), SelectStepCommand(0), ButtonKind.Ghost);
            }

            // Prefix check
            var prefixText = Model.Prefix.Ready
                ? T(OperatingSystem.IsWindows() ? "launch.check.prefix_ready_windows" : "launch.check.prefix_ready")
                : F("launch.check.prefix_not_ready", ("summary", Model.Prefix.Summary));
            using (Row().Gap(10).ItemsCenter())
            {
                Text(prefixText).Grow().Wrap().TextColor(
                    Model.Prefix.Ready ? Colors.Success : Model.Selected is not null ? Colors.Warning : Colors.MutedText);
                if (Model.Selected is not null && !Model.Prefix.Ready)
                    Button(T(OperatingSystem.IsWindows() ? "launch.fix.prefix_windows" : "launch.fix.prefix"),
                        SelectStepCommand(1), ButtonKind.Ghost);
            }

            // Game check
            var gameText = Model.SelectedRunning
                ? F(OperatingSystem.IsWindows() ? "launch.check.game_running_windows" : "launch.check.game_running", ("game", Model.Selected?.Name ?? T("step.game.title")))
                : Model.WaitingForGame
                    ? F("launch.check.game_waiting", ("game", Model.Selected?.Name ?? T("step.game.title")))
                    : T(OperatingSystem.IsWindows() ? "launch.check.game_not_running_windows" : "launch.check.game_not_running");
            using (Row().Gap(10).ItemsCenter())
            {
                Text(gameText).Grow().Wrap().TextColor(Model.SelectedRunning ? Colors.Success : Colors.MutedText);
                if (Model.Selected is not null && !Model.SelectedRunning)
                    Button(T("launch.fix.game"), SelectStepCommand(2), ButtonKind.Ghost);
            }

            if (Model.Selected is not null && Model.SelectedRelease is not null)
            {
                using (Row().Gap(8))
                {
                    Button(Model.HasVerifiedTrainer() ? T("launch.action.run") : T("launch.action.download"),
                            PrimaryLaunchCommand, ButtonKind.Primary)
                        .Disabled(Model.Busy);
                }
            }
        }
    }

    void Footer()
    {
        using (Row().PadX(20).PadY(9).Gap(10).ItemsCenter().BorderTop(1, Colors.Border))
        {
            Text("●").TextColor(Model.StatusAttention ? Colors.Warning : Colors.MutedText);
            Text(Model.StatusLine).Grow().Ellipsis().TextColor(Model.StatusAttention ? Colors.Warning : Colors.Text);
            Text(T("footer.shortcuts")).Muted().Small();
        }
    }

    void FieldLabel(string id, string text) => Text(text, id: id).Small().Muted().Bold();

    void AddGameDialog()
    {
        using (Dialog().OnDismiss(CloseAddGameCommand).Width(560))
        {
            DialogTitle(T("add_game.title"));
            Text(T(OperatingSystem.IsWindows() ? "add_game.subtitle.windows" : "add_game.subtitle.linux")).Muted();

            using (Column().Gap(12))
            {
                using (Column().Gap(10).Fill(Colors.Surface).Border(1, Colors.Border).Radius(10).Pad(14))
                {
                    Text(T("add_game.section.game")).Bold();
                    FieldLabel("ag-exe-label", T("add_game.field.exe"));
                    using (Row().Gap(8))
                    {
                        TextField(_agExe, T("add_game.field.exe_placeholder")).Grow().OnChange(AddGameEditedCommand);
                        Button(T("add_game.browse"), BrowseGameExeCommand);
                    }
                    FieldLabel("ag-name-label", T("add_game.field.name"));
                    TextField(_agName, T("add_game.field.name_placeholder")).OnChange(AddGameEditedCommand);

                    Button(T("add_game.advanced.toggle"), ToggleAdvancedCommand, ButtonKind.Ghost);
                    if (_agAdvancedOpen)
                    {
                        Text(T("add_game.advanced.hint"), id: "ag-advanced-hint").Muted().Small();
                        using (Row().Gap(8))
                        {
                            TextField(_agRunningExe, T("add_game.advanced.placeholder")).Grow().OnChange(AddGameEditedCommand);
                            Button(T("add_game.browse"), BrowseRunningExeCommand);
                        }
                    }
                }

                if (!OperatingSystem.IsWindows())
                {
                    using (Column().Gap(10).Fill(Colors.Surface).Border(1, Colors.Border).Radius(10).Pad(14))
                    {
                        Text(T("add_game.section.prefix")).Bold();
                        FieldLabel("ag-profile-label", T("add_game.field.profile"));
                        using (Row().Gap(6).Wrap())
                        {
                            Button(T("add_game.profile.new"), SelectProfileCommand(0),
                                    _agProfileIndex == 0 ? ButtonKind.Primary : ButtonKind.Standard,
                                    id: "ag-profile-new");
                            for (int i = 0; i < Model.Profiles.Count; i++)
                            {
                                var prof = Model.Profiles[i];
                                Button(prof.Label, SelectProfileCommand(i + 1),
                                        _agProfileIndex == i + 1 ? ButtonKind.Primary : ButtonKind.Standard,
                                        id: prof.Id);
                            }
                        }

                        if (SelectedExistingProfile() is { } existing)
                        {
                            KvRow(T("prefix.label.prefix"), existing.PrefixRoot);
                            KvRow(T("prefix.label.proton"),
                                string.IsNullOrWhiteSpace(existing.ProtonDir) ? T("prefix.proton.not_set") : existing.ProtonDir);
                        }
                        else
                        {
                            FieldLabel("ag-profile-label-field", T("add_game.field.profile_label"));
                            TextField(_agProfileLabel, T("add_game.field.profile_label_placeholder")).OnChange(AddGameEditedCommand);

                            using (Row().Gap(14))
                            {
                                Radio(T("add_game.mode.owned"), _agOwnedMode, SetOwnedCommand(true));
                                Radio(T("add_game.mode.existing"), !_agOwnedMode, SetOwnedCommand(false));
                            }

                            if (_agOwnedMode)
                            {
                                Text(T("add_game.owned_hint")).Muted().Small().Wrap();
                            }
                            else
                            {
                                FieldLabel("ag-existing-prefix-label", T("add_game.field.existing_prefix"));
                                using (Row().Gap(8))
                                {
                                    TextField(_agPrefixRoot, T("add_game.field.existing_prefix_placeholder")).Grow().OnChange(AddGameEditedCommand);
                                    Button(T("add_game.browse"), BrowsePrefixFolderCommand);
                                }
                                Text(T("add_game.existing_prefix_hint")).Muted().Small();
                            }

                            FieldLabel("ag-proton-label", T("add_game.field.proton_dir"));
                            if (_agInstalledProtons.Count > 0)
                            {
                                using (Row().Gap(6).Wrap())
                                {
                                    foreach (var p in _agInstalledProtons)
                                    {
                                        Button(p.Name, PickProtonCommand(p.Path),
                                                _agProtonDir.Value == p.Path ? ButtonKind.Primary : ButtonKind.Standard,
                                                id: p.Path);
                                    }
                                }
                            }
                            using (Row().Gap(8))
                            {
                                TextField(_agProtonDir, T("add_game.field.proton_dir_placeholder")).Grow().OnChange(AddGameEditedCommand);
                                Button(T("add_game.browse"), BrowseProtonFolderCommand);
                            }
                        }
                    }
                }

                if (_agError.Length > 0)
                {
                    using (Row().Fill(Colors.Tint(Colors.Warning, 0.15f)).Border(1, Colors.Border).Radius(10).Pad(12))
                        Text(_agError).Wrap().TextColor(Colors.Warning);
                }

                using (Row().Gap(8).JustifyEnd())
                {
                    Button(T("confirm.cancel"), CloseAddGameCommand);
                    Button(T("add_game.save"), SaveAddGameCommand, ButtonKind.Primary).Default();
                }
            }
        }
    }
}
