using FlingLauncher.Linux;

namespace FlingLauncher.Services;

/// <summary>The four steps of the workbench flow, in order.</summary>
public enum FlowStep
{
    Trainer = 0,
    Prefix = 1,
    Game = 2,
    Launch = 3,
}

/// <summary>One library rail row: game plus its derived state for display. Shared by every front-end shell.</summary>
public sealed record GameRow(GameId Id, string Name, string Kind, string StatusText, bool Hidden = false)
{
    public string Key => Id.DiskKey;
    public bool NotHidden => !Hidden;
    public string HideTooltip => Hidden ? Localization.T("rail.tooltip.unhide") : Localization.T("rail.tooltip.hide");
    public string HiddenBadgeText => Localization.T("rail.badge.hidden");
}

/// <summary>Result of resolving a rail row to its live Wine/Steam session target.</summary>
public sealed record RowTarget(
    bool Ok,
    string Error,
    RunningTarget? Target,
    SteamGame? Steam,
    PrefixProfile? Profile,
    string? GameCwd);

/// <summary>One confirmation a shell must show before a gated action proceeds. The shell renders it
/// with its own modal mechanics and answers through the confirm delegate given to <see cref="Workbench"/>.</summary>
public sealed record ConfirmRequest(string Title, string Message, string ConfirmLabel, bool Danger);

/// <summary>Everything a shell needs to render step 2 (prefix diagnostics) for the selected game.</summary>
public sealed record PrefixViewState(
    string PrefixPath,
    string ProtonPath,
    string DotNetLabel,
    bool DotNetOk,
    bool DotNetWarn,
    string VcLabel,
    bool VcOk,
    bool VcWarn,
    string? BadgeLabel,
    bool BadgeOk,
    bool BadgeWarn,
    string Summary,
    string DiagText,
    bool Ready,
    bool NeedsFirstLaunch,
    bool CanPrepare)
{
    public static PrefixViewState Empty => new(
        PrefixPath: "—",
        ProtonPath: "—",
        DotNetLabel: "—",
        DotNetOk: false,
        DotNetWarn: false,
        VcLabel: "—",
        VcOk: false,
        VcWarn: false,
        BadgeLabel: null,
        BadgeOk: false,
        BadgeWarn: false,
        Summary: Localization.T("step.prefix.sub.check"),
        DiagText: "",
        Ready: false,
        NeedsFirstLaunch: false,
        CanPrepare: false);
}
