using FlingLauncher.Linux;
using FlingLauncher.Services;

namespace FlingLauncher.CushtyUI;

public enum FlowStep
{
    Trainer = 0,
    Prefix = 1,
    Game = 2,
    Launch = 3,
}

public sealed record GameEntry(
    GameId Id,
    string Name,
    string Kind,
    bool Hidden = false)
{
    public string Key => Id.DiskKey;
}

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

public sealed record RowTarget(
    bool Ok,
    string Error,
    RunningTarget? Target,
    SteamGame? Steam,
    PrefixProfile? Profile,
    string? GameCwd);

/// <summary>Pending confirmation shown in the CushtyUI <c>Confirm</c> element. The confirmed action runs when the
/// user accepts; CushtyUI has no imperative modal await, so flows split at the confirmation point.</summary>
public sealed class ConfirmState(
    string title,
    string message,
    string confirmLabel,
    bool danger,
    Action? confirmed,
    Action? cancelled = null)
{
    public string Title { get; } = title;
    public string Message { get; } = message;
    public string ConfirmLabel { get; } = confirmLabel;
    public bool Danger { get; } = danger;
    public Action? Confirmed { get; } = confirmed;
    public Action? Cancelled { get; } = cancelled;
}
