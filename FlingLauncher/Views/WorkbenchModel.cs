using System.Collections.ObjectModel;
using FlingLauncher.Services;

namespace FlingLauncher.Views;

/// <summary>One library rail row: game plus its derived state for display.</summary>
public sealed record GameRow(GameId Id, string Name, string Kind, string StatusText, bool Hidden = false)
{
    public string Key => Id.DiskKey;
    public bool NotHidden => !Hidden;
    public string HideTooltip => Hidden ? Localization.T("rail.tooltip.unhide") : Localization.T("rail.tooltip.hide");
    public string HiddenBadgeText => Localization.T("rail.badge.hidden");
}

/// <summary>Workbench state shared between views and tests: library rows, selection, search and
/// releases. Disk/network work runs off the UI thread and posts back via Dispatcher.UIThread.Post,
/// scoped by GameId and request generation.</summary>
public sealed class WorkbenchModel
{
    public ObservableCollection<GameRow> Rows { get; } = [];
    public ObservableCollection<GameRow> RailRows { get; } = [];
    public ObservableCollection<CatalogEntry> CatalogMatches { get; } = [];
    public ObservableCollection<Release> Releases { get; } = [];
    public ObservableCollection<TrainerDownload.DownloadedTrainer> Downloaded { get; } = [];

    public GameRow? Selected { get; private set; }
    public bool ShowHidden { get; private set; }
    public string SearchText { get; set; } = "";
    public string StatusLine { get; set; } = Localization.T("status.select_game");
    /// <summary>Attention-class status (errors, warnings): rendered with semantic attention styling, never color alone.</summary>
    public bool StatusAttention { get; set; }

    public IReadOnlyList<PrefixProfile> Profiles { get; private set; } = [];

    int _requestGeneration;

    /// <summary>Rebuilds rail rows from local games, Faugus imports and the Steam scan.
    /// Each section sorted case-insensitively by name then ID. Keeps selection by GameId;
    /// when it vanished selects the first remaining row.</summary>
    public void ApplyLibrary(LibraryStore store, FaugusScan? faugus, SteamScan steam)
    {
        var hidden = (store.HiddenGameKeys ?? []).ToHashSet(StringComparer.Ordinal);
        var rows = new List<GameRow>();
        foreach (var game in store.LocalGames.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Id))
        {
            var id = new GameId.Local(game.Id);
            rows.Add(new GameRow(id, game.Name, "Local", "", hidden.Contains(id.DiskKey)));
        }
        if (faugus is not null)
        {
            foreach (var row in faugus.Rows.Where(r => r.Importable)
                         .OrderBy(r => r.Title, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.GameId))
            {
                var id = new GameId.Faugus(row.GameId!, row.Title!, row.Path!, row.Prefix ?? "", row.DisableUmu);
                rows.Add(new GameRow(id, row.Title!, "Faugus", "", hidden.Contains(id.DiskKey)));
            }
        }
        foreach (var game in steam.Games.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.AppId))
        {
            var id = new GameId.Steam(game.AppId);
            rows.Add(new GameRow(id, game.Name, "Steam", "", hidden.Contains(id.DiskKey)));
        }
        Rows.Clear();
        foreach (var row in rows) Rows.Add(row);
        Profiles = store.Profiles;
        RebuildRailRows();
        var kept = Selected is null ? null : RailRows.FirstOrDefault(r => r.Key == Selected.Key);
        Selected = kept ?? RailRows.FirstOrDefault();
        StatusLine = Selected is null
            ? (Rows.Count > 0 && !ShowHidden ? Localization.T("status.all_hidden") : Localization.T("status.add_game_to_begin"))
            : Localization.F("status.selected_game", ("game", Selected.Name));
    }

    /// <summary>Rebuilds the rail collection from visibility state.</summary>
    void RebuildRailRows()
    {
        RailRows.Clear();
        foreach (var row in Rows)
            if (ShowHidden || !row.Hidden) RailRows.Add(row);
    }

    /// <summary>Toggles whether hidden rows appear in the rail; falls back to the first visible row if selected vanished.</summary>
    public void SetShowHidden(bool show)
    {
        ShowHidden = show;
        RebuildRailRows();
        var kept = Selected is null ? null : RailRows.FirstOrDefault(r => r.Key == Selected.Key);
        Selected = kept ?? RailRows.FirstOrDefault();
    }

    public void Select(GameRow? row)
    {
        Selected = row;
        if (row is not null)
        {
            // Stale results from another game must not survive a selection change scoped by GameId.
            _requestGeneration++;
            SearchText = "";
            CatalogMatches.Clear();
            Releases.Clear();
            Downloaded.Clear();
            StatusLine = Localization.F("status.selected_game", ("game", row.Name));
            StatusAttention = false;
        }
    }

    /// <summary>Applies the selected game's cached trainers; results for another game are dropped.</summary>
    public void ApplyDownloaded(GameRow forRow, IReadOnlyList<TrainerDownload.DownloadedTrainer> downloads)
    {
        if (Selected?.Key != forRow.Key) return;
        Downloaded.Clear();
        foreach (var download in downloads) Downloaded.Add(download);
    }

    /// <summary>Applies matched FLiNG catalogue pages for the current search generation.</summary>
    public void ApplyCatalogMatches(GameRow forRow, int generation, IReadOnlyList<CatalogEntry> matches)
    {
        if (Selected?.Key != forRow.Key || generation != _requestGeneration) return;
        CatalogMatches.Clear();
        foreach (var match in matches) CatalogMatches.Add(match);
    }

    /// <summary>Applies search matches; a stale response (older generation) is dropped.</summary>
    public void ApplyReleases(GameRow forRow, int generation, IReadOnlyList<Release>? found, string error)
    {
        if (Selected?.Key != forRow.Key || generation != _requestGeneration) return;
        Releases.Clear();
        if (error.Length > 0)
        {
            StatusLine = error;
            StatusAttention = true;
        }
        else
        {
            foreach (var release in found ?? []) Releases.Add(release);
            StatusLine = found is { Count: > 0 }
                ? Localization.F("status.releases_for", ("count", found.Count), ("game", forRow.Name))
                : Localization.T("status.no_standalone_zip");
            StatusAttention = false;
        }
    }

    public int NextGeneration() => ++_requestGeneration;

    /// <summary>Explicit library refresh keeps selection by GameId; gone selects the first remaining.</summary>
    public void SelectionAfterRefresh(GameId diskKey)
    {
        var kept = RailRows.FirstOrDefault(r => r.Key == diskKey.DiskKey) ?? RailRows.FirstOrDefault();
        Selected = kept;
    }
}
